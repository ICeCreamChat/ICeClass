using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ICeClass.Updates;

internal sealed record UpdateDelta
{
    public string SourceSha256 { get; init; } = "";
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
}
internal sealed record UpdateFile
{
    public string Path { get; init; } = "";
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public List<UpdateDelta> Deltas { get; init; } = [];
}
internal sealed record UpdatePlan
{
    public bool Available { get; init; }
    public string Version { get; init; } = "";
    public List<UpdateFile> Files { get; init; } = [];
    public string? SignedManifest { get; init; }
    public string? Signature { get; init; }
}
internal sealed record PreparedFile(string Path, string? StagedPath, long Size, string Sha256);
internal sealed record PreparedUpdate(string Version, string ExecutableName, List<PreparedFile> Files,
    string? SignedManifest = null, string? Signature = null);

internal static class IncrementalUpdates
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const long MaxFileBytes = 1024L * 1024 * 1024;

    internal static async Task<UpdatePlan?> FetchPlanAsync(Uri origin, string url, string executableName, string currentVersion,
        HttpClient client, string? bearer, CancellationToken token, UpdateTrust? trust = null)
    {
        var plan = await ReadOfferAsync(origin, url, client, bearer, token);
        if (plan is null || !plan.Available) return null;
        var version = ValidateOffer(plan, origin, executableName, trust ?? UpdateTrust.Pinned);
        return version > ParseVersion(currentVersion) ? plan : null;
    }

    internal static async Task CheckLegacyOfferAsync(Uri origin, string url, string currentVersion,
        HttpClient client, string? bearer, CancellationToken token)
    {
        var release = await ReadOfferAsync(origin, url, client, bearer, token);
        if (release?.Available == true && ParseVersion(release.Version) > ParseVersion(currentVersion))
            throw new UpdateTrustException(UpdateTrust.Unsigned);
    }

    private static async Task<UpdatePlan?> ReadOfferAsync(Uri origin, string url, HttpClient client, string? bearer, CancellationToken token)
    {
        using var request = Request(origin, url, bearer);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri is { } final) ValidateUrl(origin, final.AbsoluteUri);
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var body = new MemoryStream(); var buffer = new byte[8192];
        while (true)
        {
            var count = await source.ReadAsync(buffer, timeout.Token); if (count == 0) break;
            if (body.Length + count > 512 * 1024) throw new InvalidDataException("更新计划过大。");
            body.Write(buffer, 0, count);
        }
        return JsonSerializer.Deserialize<UpdatePlan>(body.ToArray(), Json) ?? throw new InvalidDataException("更新计划为空。");
    }

    internal static async Task<PreparedUpdate> PrepareAsync(Uri origin, UpdatePlan plan, string installDirectory, string executableName,
        string currentVersion, HttpClient client, string? bearer, Func<string, Stream?>? bundledFile, IProgress<UpdateProgress>? progress,
        CancellationToken token, UpdateTrust? trust = null)
    {
        trust ??= UpdateTrust.Pinned;
        if (ValidateOffer(plan, origin, executableName, trust) <= ParseVersion(currentVersion))
            throw new UpdateTrustException("更新版本必须高于当前运行版本。");
        installDirectory = Path.GetFullPath(installDirectory);
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan.SignedManifest!))).ToLowerInvariant()[..16];
        var stage = SafePath(installDirectory, ".updates/" + plan.Version + "-" + identity);
        Directory.CreateDirectory(stage);
        var files = new List<PreparedFile>();
        var downloads = new List<(UpdateFile File, string CurrentPath, string StagedPath, UpdateDelta? Delta)>();
        progress?.Report(new(UpdateStage.Preparing));
        foreach (var file in plan.Files)
        {
            token.ThrowIfCancellationRequested();
            var currentPath = TargetPath(installDirectory, file.Path);
            var stagedPath = SafePath(stage, "files/" + file.Path);
            if (await MatchesAsync(currentPath, file.Size, file.Sha256, token))
            {
                files.Add(new(file.Path, null, file.Size, file.Sha256));
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);
            if (!await MatchesAsync(stagedPath, file.Size, file.Sha256, token))
            {
                TryDelete(stagedPath);
                // Reuse embedded resources only when they match the signed target.
                using var bundled = bundledFile?.Invoke(file.Path);
                var reusedBundled = false;
                if (bundled is not null)
                {
                    var temporary = stagedPath + ".bundled";
                    try
                    {
                        // Older embedded resources are reusable only when they are the target version.
                        // A changed model must still come from the current release payload.
                        if (bundled.CanSeek && bundled.Length == file.Size)
                        {
                            await using (var output = File.Create(temporary)) await CopyBoundedAsync(bundled, output, file.Size, token);
                            if (await MatchesAsync(temporary, file.Size, file.Sha256, token))
                            { File.Move(temporary, stagedPath, true); reusedBundled = true; }
                        }
                    }
                    finally { TryDelete(temporary); }
                }
                if (!reusedBundled)
                {
                    UpdateDelta? delta = null;
                    if (File.Exists(currentPath) && file.Deltas.Count > 0)
                    {
                        var sourceHash = await HashAsync(currentPath, token);
                        delta = file.Deltas.FirstOrDefault(d => d.SourceSha256.Equals(sourceHash, StringComparison.OrdinalIgnoreCase));
                    }
                    downloads.Add((file, currentPath, stagedPath, delta));
                }
            }
            files.Add(new(file.Path, stagedPath, file.Size, file.Sha256));
        }
        // Resolve reused resources first so the displayed total is the actual update payload,
        // rather than counting unchanged voice models as bytes that need downloading.
        var totalBytes = downloads.Sum(item => item.Delta?.Size ?? item.File.Size);
        using var transfer = new UpdateTransferProgress(progress, totalBytes);
        long completedBytes = 0;
        foreach (var (file, currentPath, stagedPath, delta) in downloads)
        {
            token.ThrowIfCancellationRequested();
            var size = delta?.Size ?? file.Size;
            var transferStage = file.Path.StartsWith("VoiceResources/", StringComparison.Ordinal) && delta is null
                ? SafePath(installDirectory, ".updates/voice-resources") : stage;
            Directory.CreateDirectory(transferStage);
            var downloaded = await DownloadAsync(origin, delta?.DownloadUrl ?? file.DownloadUrl,
                size, delta?.Sha256 ?? file.Sha256, transferStage, client, bearer,
                received => transfer.Report(completedBytes + received),
                () => progress?.Report(new(UpdateStage.Verifying, completedBytes + size, totalBytes)), token);
            completedBytes += size;
            progress?.Report(new(UpdateStage.Verifying, completedBytes, totalBytes));
            token.ThrowIfCancellationRequested();
            if (delta is not null)
            {
                // The source is checked again to avoid applying a patch while another updater changed it.
                if (!(await HashAsync(currentPath, token)).Equals(delta.SourceSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("原程序已变化，请重新检查更新。");
                WindowsDelta.Apply(currentPath, downloaded, stagedPath);
            }
            else File.Copy(downloaded, stagedPath, true);
            if (!await MatchesAsync(stagedPath, file.Size, file.Sha256, token)) { TryDelete(stagedPath); throw new InvalidDataException("更新回建结果未通过完整性检查。"); }
        }
        var prepared = new PreparedUpdate(plan.Version, executableName, files, plan.SignedManifest, plan.Signature);
        progress?.Report(new(UpdateStage.Verifying, completedBytes, totalBytes));
        token.ThrowIfCancellationRequested();
        UpdateInstaller.SavePending(installDirectory, prepared, currentVersion, trust);
        return prepared;
    }

    private static Version ValidateOffer(UpdatePlan plan, Uri origin, string executableName, UpdateTrust trust)
    {
        var manifest = trust.Verify(plan.SignedManifest, plan.Signature, executableName);
        if (!plan.Available || plan.Version != manifest.Version || plan.Files is null || plan.Files.Count != manifest.Files.Count)
            throw new UpdateTrustException("服务器提供的更新计划与发布签名不一致。");
        foreach (var (file, signed) in plan.Files.Zip(manifest.Files))
        {
            if (file is null || file.Path != signed.Path || !MatchesReleaseFile(file.Size, file.Sha256, signed.Size, signed.Sha256) ||
                file.Deltas is null || file.Deltas.Count != signed.Deltas.Count)
                throw new UpdateTrustException("服务器提供的更新文件与发布签名不一致。");
            ValidateUrl(origin, file.DownloadUrl);
            foreach (var (delta, signedDelta) in file.Deltas.Zip(signed.Deltas))
            {
                if (delta is null || !string.Equals(delta.SourceSha256, signedDelta.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                    !MatchesReleaseFile(delta.Size, delta.Sha256, signedDelta.Size, signedDelta.Sha256))
                    throw new UpdateTrustException("服务器提供的更新补丁与发布签名不一致。");
                ValidateUrl(origin, delta.DownloadUrl);
            }
        }
        return ParseVersion(manifest.Version);
    }

    internal static bool MatchesReleaseFile(long size, string? hash, long signedSize, string signedHash) =>
        size == signedSize && string.Equals(hash, signedHash, StringComparison.OrdinalIgnoreCase);

    internal static bool TryVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (text is null || text.Length > 43 || text.Any(c => !char.IsAsciiDigit(c) && c != '.') || !Version.TryParse(text, out var parsed)) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
        return true;
    }

    internal static Version ParseVersion(string text) => TryVersion(text, out var version) ? version : throw new InvalidDataException("更新版本无效。");

    internal static void ValidateFiles(List<UpdateFile>? files, string executableName)
    {
        if (files is null || files.Count is < 1 or > 128 || files.Any(f => f is null) ||
            files.Count(f => f.Path == executableName) != 1 || files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new InvalidDataException("更新计划无效。");
        long total = 0;
        foreach (var file in files)
        {
            if (!ValidTarget(file.Path, executableName) || file.Size is < 1 or > MaxFileBytes || !ValidHash(file.Sha256) || file.Deltas is null || file.Deltas.Count > 8)
                throw new InvalidDataException("更新文件信息无效。");
            if (files.Any(other => other.Path?.StartsWith(file.Path + "/", StringComparison.OrdinalIgnoreCase) == true))
                throw new InvalidDataException("更新文件路径冲突。");
            total += file.Size;
            foreach (var delta in file.Deltas)
            {
                if (delta is null || !ValidHash(delta.SourceSha256) || !ValidHash(delta.Sha256) || delta.Size <= 0 || delta.Size >= file.Size) throw new InvalidDataException("更新补丁信息无效。");
            }
        }
        if (total > 2 * MaxFileBytes) throw new InvalidDataException("更新计划超过大小限制。");
    }
    internal static bool ValidHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    internal static bool ValidTarget(string? path, string executableName)
    {
        if (path == executableName) return true;
        if (executableName != "ICeClass.exe" || path is null || !path.StartsWith("VoiceResources/", StringComparison.Ordinal) || path.Length > 240) return false;
        return path.Split('/').All(part => part.Length > 0 && part is not "." and not ".." && !part.EndsWith('.') &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
            !new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(part.Split('.')[0], StringComparer.OrdinalIgnoreCase));
    }
    // Keep signed plan names stable for existing installations. Only physical paths change.
    internal static bool DirectLaunch(string root) => Directory.Exists(Path.Combine(root, "Resources"));
    internal static string ResourceRoot(string root) => DirectLaunch(root) ? SafePath(root, "Resources") : root;
    internal static string TargetPath(string root, string relative) =>
        SafePath(relative.StartsWith("VoiceResources/", StringComparison.Ordinal) ? ResourceRoot(root) : root, relative);

    internal static string SafePath(string root, string relative)
    {
        var absoluteRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(absoluteRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新文件越出安装目录。");
        SafeDirectory(path); return path;
    }
    private static void SafeDirectory(string path)
    {
        for (var item = new FileInfo(Path.GetFullPath(path)); item is not null; item = item.Directory is { } parent ? new FileInfo(parent.FullName) : null)
            if ((File.Exists(item.FullName) || Directory.Exists(item.FullName)) && (File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("更新位置不能使用链接目录。");
    }
    private static Uri ValidateUrl(Uri origin, string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(origin, url, out var target) || target.UserInfo.Length > 0 || target.Fragment.Length > 0 ||
            target.Scheme != origin.Scheme || target.Host != origin.Host || target.Port != origin.Port ||
            !(target.Scheme == "https" || target.Scheme == "http" && target.IsLoopback)) throw new InvalidDataException("更新地址必须来自当前学校平台。");
        return target;
    }
    private static HttpRequestMessage Request(Uri origin, string url, string? bearer)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, ValidateUrl(origin, url));
        if (!string.IsNullOrEmpty(bearer)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }
    internal static async Task<bool> MatchesAsync(string path, long size, string hash, CancellationToken token)
        => File.Exists(path) && new FileInfo(path).Length == size && (await HashAsync(path, token)).Equals(hash, StringComparison.OrdinalIgnoreCase);
    internal static async Task<string> HashAsync(string path, CancellationToken token)
    { await using var source = File.OpenRead(path); return Convert.ToHexString(await SHA256.HashDataAsync(source, token)).ToLowerInvariant(); }

    internal static async Task<string> DownloadAsync(Uri origin, string url, long size, string hash, string stage, HttpClient client, string? bearer,
        Action<long> progress, Action verifying, CancellationToken token)
    {
        var path = SafePath(stage, hash.ToLowerInvariant() + ".download");
        if (await MatchesAsync(path, size, hash, token)) { progress(size); return path; }
        var offset = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (offset >= size) { TryDelete(path); offset = 0; }
        progress(offset);
        using var request = Request(origin, url, bearer);
        if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(token); connection.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connection.Token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri is { } final) ValidateUrl(origin, final.AbsoluteUri);
        if (response.StatusCode == HttpStatusCode.OK) offset = 0;
        else if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not { } range ||
            range.From != offset || range.Length != size || range.To != size - 1) throw new InvalidDataException("更新续传范围不正确。");
        if (response.Content.Headers.ContentLength is long length && length != size - offset) throw new InvalidDataException("更新文件长度不正确。");
        progress(offset);
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using (var output = new FileStream(path, offset > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 131072, true))
            await CopyBoundedAsync(input, output, size - offset, token, received => progress(offset + received));
        verifying();
        if (!await MatchesAsync(path, size, hash, token)) { TryDelete(path); throw new InvalidDataException("更新文件未通过完整性检查。"); }
        return path;
    }
    private static async Task CopyBoundedAsync(Stream input, Stream output, long expected, CancellationToken token, Action<long>? progress = null)
    {
        var buffer = new byte[131072]; long received = 0;
        while (true)
        {
            using var stalled = CancellationTokenSource.CreateLinkedTokenSource(token); stalled.CancelAfter(TimeSpan.FromSeconds(30));
            var count = await input.ReadAsync(buffer, stalled.Token); if (count == 0) break;
            received += count; if (received > expected) throw new InvalidDataException("更新文件超过声明长度。");
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            progress?.Invoke(received);
        }
        await output.FlushAsync(token);
        if (received != expected) throw new IOException("更新下载中断，下次继续。");
    }
    private static void TryDelete(string path) { if (File.Exists(path)) File.Delete(path); }
}
