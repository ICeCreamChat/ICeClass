using System.Buffers;
using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace ICeClass.Receiver;

internal sealed record ClassroomPluginManifest(int SchemaVersion, string Id, string Name, string Version,
    int HostApiVersion, string Runtime, string EntryPoint, string? WebView2 = null);
internal sealed record ClassroomPluginInstallation(ClassroomPluginManifest Manifest, bool Enabled, string? ArchiveSha256 = null);

// The app obtains its ZIP pin from the signed build resources. Local tests can supply a fixture pin.
internal sealed record ClassroomPluginTrust(string Version, long Size, string Sha256)
{
    internal string? Runtime { get; private init; }

#if ICECLASS_RECEIVER
    internal static ClassroomPluginTrust? ReadEmbedded()
    {
        var assembly = typeof(ClassroomPluginTrust).Assembly;
        using var receipt = assembly.GetManifestResourceStream("ICeClass.Classroom.VideoBooth.json");
        using var signature = assembly.GetManifestResourceStream("ICeClass.Classroom.VideoBooth.sig");
        using var keyResource = assembly.GetManifestResourceStream("ICeClass.Update.ReleasePublicKey.pem");
        if (receipt is null || signature is null || keyResource is null) return null;
        try
        {
            using var reader = new StreamReader(keyResource);
            using var key = ICeClass.Updates.ReleaseSignatures.OpenPublicKey(reader.ReadToEnd());
            var verified = ICeClass.Updates.VideoBoothReceipt.Verify(receipt, signature, key);
            return new(verified.Version, verified.Size, verified.Sha256) { Runtime = verified.Runtime };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or FormatException or CryptographicException or JsonException)
        {
            return null;
        }
    }
#endif
}

internal sealed class ClassroomPluginLaunchFiles(string entryPoint, bool usesHostWebView2 = false) : IDisposable
{
    private const uint ReadAttributes = 0x80, ListDirectory = 0x01, GenericRead = 0x80000000;
    private readonly List<IDisposable> _handles = [];
    internal string EntryPoint { get; } = entryPoint;
    internal bool UsesHostWebView2 { get; } = usesHostWebView2;
    internal bool HasApprovedOnlineSettings { get; set; }
    internal string? BrowserFolder { get; set; }
    internal string? FixedRuntimeFolder { get; set; }

    internal void LockDirectory(string path) => _handles.Add(Open(path, ListDirectory | ReadAttributes, FileShare.ReadWrite, directory: true));

    internal void AllowAppContainer(SecurityIdentifier sid)
    {
        ClassroomPluginPackage.GrantAppContainerAccess(new DirectoryInfo(Path.GetDirectoryName(EntryPoint)!), sid, writable: false);
        if (FixedRuntimeFolder is { } runtime)
            ClassroomPluginPackage.GrantAppContainerAccess(new DirectoryInfo(runtime), sid, writable: false);
    }

    internal void LockFile(string path) => _handles.Add(OpenSingleFileHandle(path));

    internal FileStream OpenFile(string path)
    {
        var file = OpenSingleFile(path);
        _handles.Add(file);
        return file;
    }

    internal static FileStream OpenSingleFile(string path, bool useAsync = false)
    {
        var handle = OpenSingleFileHandle(path, useAsync);
        try
        {
            return new FileStream(handle, FileAccess.Read, 81920, useAsync);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static void AssertSingleLink(string path)
    {
        using var handle = Open(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, directory: false);
        AssertSingleLink(handle);
    }

    private static SafeFileHandle OpenSingleFileHandle(string path, bool useAsync = false)
    {
        var handle = Open(path, GenericRead, FileShare.Read, directory: false, useAsync);
        try { AssertSingleLink(handle); return handle; }
        catch { handle.Dispose(); throw; }
    }

    internal static void AssertSingleLink(SafeFileHandle handle)
    {
        if (!GetFileStandardInformation(handle, 1, out var info, (uint)Marshal.SizeOf<FileStandardInfo>()) || info.NumberOfLinks != 1)
            throw new InvalidDataException("展台安装文件、运行组件或资料包含硬链接，无法安全授予访问权限。");
    }

    private static SafeFileHandle Open(string path, uint access, FileShare share, bool directory, bool useAsync = false)
    {
        const uint openExisting = 3, noTraverse = 0x00200000, openDirectory = 0x02000000, sequentialScan = 0x08000000, overlapped = 0x40000000;
        path = Path.GetFullPath(path);
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        var handle = CreateFile(path, access, share, IntPtr.Zero,
            openExisting, noTraverse | (directory ? openDirectory : access == GenericRead ? sequentialScan : 0) | (useAsync ? overlapped : 0), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            handle.Dispose();
            throw new IOException("无法安全打开视频展台文件。", error);
        }
        if (!GetFileInformationByHandleEx(handle, 9, out var attributes, 8) ||
            (attributes.Attributes & FileAttributes.ReparsePoint) != 0 ||
            ((attributes.Attributes & FileAttributes.Directory) != 0) != directory)
        {
            handle.Dispose();
            throw new InvalidDataException("视频展台的运行目录或文件无效。");
        }
        return handle;
    }

    public void Dispose()
    {
        for (var i = _handles.Count - 1; i >= 0; i--) _handles[i].Dispose();
        _handles.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTag
    {
        public FileAttributes Attributes;
        public uint Tag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr securityAttributes,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileAttributeTag data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileStandardInformation(SafeFileHandle file, int informationClass, out FileStandardInfo data, uint size);
}

/// <summary>Only the local VideoBooth package is supported. Personal booth data lives outside this tree.</summary>
internal sealed class ClassroomPluginPackage(string root, string runtime, ClassroomPluginTrust? trust = null, string? bundledArchive = null)
{
    internal const string PluginId = "iceclass.video-booth";
    internal const string BundledArchivePath = "VoiceResources/VideoBooth.zip";
    internal const string Unapproved = "本版教室端只能运行已校验的官方视频展台。请使用带官方展台的教室端安装包。";
    private const string ExecutableName = "ICeClass.VideoBooth.exe";
    private const string ArchiveCopyName = ".iceclass-approved.zip";
    private const string FileHashIndexName = ".iceclass-file-hashes.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 8 };
    private readonly string _root = Path.GetFullPath(root);
    private string InstalledDirectory => Path.Combine(_root, PluginId);
    private string StatePath => Path.Combine(_root, "video-booth-state.json");
    private const long MaximumArchiveBytes = 2L * 1024 * 1024 * 1024;
    private const long MaximumExpandedBytes = 3L * 1024 * 1024 * 1024;
    private Dictionary<string, (long Length, byte[] Sha256)>? _approvedFiles;

    internal bool HasApprovedBuild => trust is { Size: > 0 and <= MaximumArchiveBytes, Sha256.Length: 64 }
        && (trust.Runtime is null || trust.Runtime == runtime)
        && trust.Sha256.All(char.IsAsciiHexDigit) && Version.TryParse(trust.Version, out _);

    internal bool NeedsBundledProvision(ClassroomPluginInstallation? installation) => HasApprovedBuild &&
        bundledArchive is not null && File.Exists(bundledArchive) &&
        (installation is null || installation.Manifest.Version != trust!.Version || installation.Manifest.WebView2 is null ||
         !string.Equals(installation.ArchiveSha256, trust.Sha256, StringComparison.OrdinalIgnoreCase));

    internal ClassroomPluginInstallation? Read()
    {
        ReceiverPaths.AssertNoLinks(_root);
        if (!Directory.Exists(InstalledDirectory)) return null;
        var manifestPath = Path.Combine(InstalledDirectory, "plugin.json");
        ReceiverPaths.AssertNoLinks(manifestPath);
        using var manifestFile = File.OpenRead(manifestPath);
        var manifest = ParseManifest(ReadManifestBytes(manifestFile));
        using var state = ReadState() ?? throw new InvalidDataException("插件安装登记不完整。");
        if (state.RootElement.ValueKind != JsonValueKind.Object || !state.RootElement.TryGetProperty("enabled", out var enabled) ||
            enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("插件安装登记无效。");
        return new(manifest, enabled.GetBoolean(), state.RootElement.TryGetProperty("archiveSha256", out var hash) &&
            hash.ValueKind == JsonValueKind.String ? hash.GetString() : null);
    }

    internal async Task<ClassroomPluginLaunchFiles> VerifyLaunchAsync(bool requireEnabled, CancellationToken token, string? installedBrowserFolder = null)
    {
        if (!HasApprovedBuild) throw new InvalidDataException(Unapproved);
        var installation = Read() ?? throw new InvalidOperationException("请先安装视频展台插件。");
        if (requireEnabled && !installation.Enabled) throw new InvalidOperationException("请先启用视频展台插件。");
        if (installation.Manifest.Version != trust!.Version) throw new InvalidDataException(Unapproved);
        var files = await ReadApprovedFilesAsync(token);
        var lease = new ClassroomPluginLaunchFiles(Path.Combine(InstalledDirectory, ExecutableName), installation.Manifest.WebView2 == "host");
        try
        {
            // Keep verified loadable files open without write/delete sharing while the process runs.
            lease.HasApprovedOnlineSettings = files.ContainsKey("online-service.json");
            lease.LockDirectory(_root);
            var remaining = new HashSet<string>(files.Keys, StringComparer.Ordinal);
            var checks = new List<(FileStream File, byte[] Hash)>(files.Count);
            foreach (var path in EnumerateFiles(InstalledDirectory, lease.LockDirectory))
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(InstalledDirectory, path).Replace('\\', '/');
                if (relative == ArchiveCopyName) { lease.LockFile(path); continue; }
                if (!remaining.Remove(relative)) throw new InvalidDataException(Unapproved);
                var expected = files[relative];
                var handle = lease.OpenFile(path);
                if (handle.Length != expected.Length) throw new InvalidDataException(Unapproved);
                checks.Add((handle, expected.Sha256));
            }
            if (remaining.Count != 0) throw new InvalidDataException(Unapproved);
            // Read the largest files first so one WebView2 binary doesn't delay the final worker.
            await Parallel.ForEachAsync(checks.OrderByDescending(check => check.File.Length),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4), CancellationToken = token },
                static (check, cancellation) =>
                {
                    if (!MatchesHash(check.File, check.Hash, cancellation)) throw new InvalidDataException(Unapproved);
                    return ValueTask.CompletedTask;
                });
            if (files.ContainsKey("browser/msedgewebview2.exe"))
            {
                token.ThrowIfCancellationRequested();
                lease.BrowserFolder = Path.Combine(InstalledDirectory, "browser");
                AllowFixedBrowserRenderers(lease.BrowserFolder);
            }
#if ICECLASS_RECEIVER
            if (lease.UsesHostWebView2 && requireEnabled)
                lease.BrowserFolder = await ClassroomWebViewRuntime.SelectForPluginAsync(lease, runtime == "win-x64" ? Architecture.X64 : Architecture.X86,
                    installedBrowserFolder, token);
#endif
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private static bool MatchesHash(Stream file, byte[] expected, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = file.Read(buffer);
                if (read == 0) return hash.GetHashAndReset().AsSpan().SequenceEqual(expected);
                hash.AppendData(buffer, 0, read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void AllowFixedBrowserRenderers(string path)
    {
        // Fixed-version WebView2 renderers on Windows 10 and 11 need these identities on the browser tree.
        var directory = new DirectoryInfo(path);
        foreach (var sid in new[] { "S-1-15-2-1", "S-1-15-2-2" })
            GrantAppContainerAccess(directory, new SecurityIdentifier(sid), writable: false);
    }

    internal static void PrepareBoothData(string path, SecurityIdentifier? sid = null)
    {
        ReceiverPaths.AssertNoLinks(path);
        var directory = Directory.CreateDirectory(path);
        ReceiverPaths.AssertNoLinks(directory.FullName);
        if (sid is not null) GrantAppContainerAccess(directory, sid, writable: true);
    }

    internal static void GrantAppContainerAccess(DirectoryInfo directory, SecurityIdentifier sid, bool writable)
    {
        const InheritanceFlags children = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        FileSystemAccessRule Grant(FileSystemRights rights, InheritanceFlags inheritance, PropagationFlags propagation) =>
            new(sid, rights, inheritance, propagation, AccessControlType.Allow);
        FileSystemAccessRule[] required = writable
            ? [Grant(FileSystemRights.ReadAndExecute | FileSystemRights.Write, InheritanceFlags.None, PropagationFlags.None),
                Grant(FileSystemRights.Modify, children, PropagationFlags.InheritOnly)]
            : [Grant(FileSystemRights.ReadAndExecute, children, PropagationFlags.None)];
        var acl = directory.GetAccessControl(AccessControlSections.Access);
        var existing = acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference.Equals(sid)).ToArray();
        var missing = required.Where(rule => !existing.Any(entry => entry.InheritanceFlags == rule.InheritanceFlags &&
            entry.PropagationFlags == rule.PropagationFlags && (entry.FileSystemRights & rule.FileSystemRights) == rule.FileSystemRights)).ToArray();
        if (missing.Length == 0) return;

        if (writable)
        {
            // A first grant also propagates to existing data. Check for aliases before changing the ACL.
            var pending = new Stack<DirectoryInfo>();
            pending.Push(directory);
            while (pending.TryPop(out var current))
            {
                foreach (var item in current.EnumerateFileSystemInfos())
                {
                    if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("展台资料目录包含链接，无法安全授予 Windows AppContainer 访问权限。");
                    if (item is DirectoryInfo child) pending.Push(child);
                    else ClassroomPluginLaunchFiles.AssertSingleLink(item.FullName);
                }
            }
        }
        foreach (var rule in missing) acl.AddAccessRule(rule);
        directory.SetAccessControl(acl);
    }

    // Structural inspection for the packaging checks. Production import always uses InspectApprovedAsync.
    internal ClassroomPluginManifest Inspect(string archivePath)
    {
        using var file = Open(archivePath);
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        return Inspect(archive);
    }

    internal async Task<ClassroomPluginManifest> InspectApprovedAsync(FileStream file, CancellationToken token)
    {
        using var archive = await OpenApprovedAsync(file, token);
        return InspectApproved(archive);
    }

    internal Task InstallAsync(FileStream file, CancellationToken token) => InstallAsync(file, bundled: false, token);

    internal async Task<bool> ProvisionBundledAsync(CancellationToken token)
    {
        if (!NeedsBundledProvision(Read())) return false;
        var transaction = Guid.NewGuid();
        if (!await PrepareBundledInstallAsync(transaction, token)) return false;
        FinishBundledInstall(transaction, rollback: false);
        return true;
    }

    internal async Task<bool> PrepareBundledInstallAsync(Guid id, CancellationToken token)
    {
        if (!HasApprovedBuild || bundledArchive is null) throw new InvalidDataException(Unapproved);
        using var state = ReadState();
        if (state is not null && state.RootElement.TryGetProperty("uninstalled", out var removed) && removed.ValueKind == JsonValueKind.True)
            return false;
        if (Directory.Exists(InstalledDirectory))
        {
            try
            {
                using var existing = await VerifyLaunchAsync(requireEnabled: false, token);
                if (Read() is { } installed && NeedsBundledProvision(installed)) SaveState(installed.Enabled);
                return false;
            }
            catch (Exception error) when (error is InvalidDataException or IOException or JsonException or KeyNotFoundException)
            {
                AssertTree(InstalledDirectory);
            }
        }

        var transaction = BundledInstallPath(id);
        if (Path.Exists(transaction)) throw new IOException("视频展台安装事务已存在。");
        var staged = new ClassroomPluginPackage(Path.Combine(transaction, "incoming"), runtime, trust, bundledArchive);
        try
        {
            await using var archive = Open(bundledArchive);
            await staged.InstallAsync(archive, bundled: true, token);
            using (await staged.VerifyLaunchAsync(requireEnabled: false, token)) { }

            // The launcher can confirm or restore this replacement after the app starts.
            File.WriteAllText(Path.Combine(transaction, "prepared"), "");
            if (Directory.Exists(InstalledDirectory)) Directory.Move(InstalledDirectory, Path.Combine(transaction, "previous"));
            Directory.Move(staged.InstalledDirectory, InstalledDirectory);
            if (state is not null)
            {
                staged.SaveState(state.RootElement.GetProperty("enabled").GetBoolean());
                File.Move(StatePath, Path.Combine(transaction, "previous-state"));
            }
            File.Move(staged.StatePath, StatePath);
            _approvedFiles = staged._approvedFiles;
            return true;
        }
        catch
        {
            FinishBundledInstall(id, rollback: true);
            throw;
        }
    }

    internal void FinishBundledInstall(Guid id, bool rollback)
    {
        var transaction = BundledInstallPath(id);
        if (!Directory.Exists(transaction)) return;
        AssertTree(transaction);
        if (rollback && File.Exists(Path.Combine(transaction, "prepared")))
        {
            _approvedFiles = null;
            var incoming = Path.Combine(transaction, "incoming", PluginId);
            var incomingState = Path.Combine(transaction, "incoming", Path.GetFileName(StatePath));
            var previous = Path.Combine(transaction, "previous");
            ReceiverPaths.AssertNoLinks(StatePath);
            if (!File.Exists(incomingState) && File.Exists(StatePath)) File.Move(StatePath, incomingState);
            var previousState = Path.Combine(transaction, "previous-state");
            if (File.Exists(previousState)) File.Move(previousState, StatePath);
            if (!Directory.Exists(incoming) && Directory.Exists(InstalledDirectory))
            {
                AssertTree(InstalledDirectory);
                Directory.Move(InstalledDirectory, incoming);
            }
            if (Directory.Exists(previous)) Directory.Move(previous, InstalledDirectory);
        }
        Directory.Delete(transaction, recursive: true);
    }

    private string BundledInstallPath(Guid id)
    {
        var path = Path.Combine(_root, ".package-" + id.ToString("N"));
        ReceiverPaths.AssertNoLinks(path);
        return path;
    }

    private async Task InstallAsync(FileStream file, bool bundled, CancellationToken token)
    {
        ReceiverPaths.AssertNoLinks(_root);
        if (Directory.Exists(InstalledDirectory)) throw new InvalidOperationException("此插件已安装，请先卸载再安装新包。展台资料会保留。");
        using var archive = await OpenApprovedAsync(file, token);
        InspectApproved(archive);
        var hashes = archive.GetEntry(FileHashIndexName) is { } index
            ? await GetApprovedFilesAsync(archive, index, token) : null;
        Directory.CreateDirectory(_root);
        var staging = Path.Combine(_root, ".install-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            foreach (var item in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                var destination = SafePath(staging, item.FullName);
                if (item.FullName.EndsWith('/') || item.FullName.EndsWith('\\')) { Directory.CreateDirectory(destination); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await using var source = item.Open();
                await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                await source.CopyToAsync(output, token);
                if (output.Length != item.Length) throw new InvalidDataException("插件包文件长度不符。");
            }
            if (!bundled)
            {
                // Keep the exact authorized ZIP for future launches of a manually installed build.
                archive.Dispose();
                file.Position = 0;
                await using var copy = new FileStream(Path.Combine(staging, ArchiveCopyName), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await file.CopyToAsync(copy, token);
            }
            token.ThrowIfCancellationRequested();
            AssertTree(staging);
            Directory.Move(staging, InstalledDirectory);
            try { SaveState(bundled); _approvedFiles = hashes; }
            catch { AssertTree(InstalledDirectory); Directory.Delete(InstalledDirectory, true); throw; }
        }
        finally
        {
            if (Directory.Exists(staging)) { AssertTree(staging); Directory.Delete(staging, true); }
        }
    }

    internal void SetEnabled(bool enabled)
    {
        var installed = Read() ?? throw new InvalidOperationException("视频展台尚未安装。");
        SaveState(enabled, archive: installed.ArchiveSha256 ?? "");
    }

    internal void Uninstall()
    {
        ReceiverPaths.AssertNoLinks(_root);
        if (Directory.Exists(InstalledDirectory)) AssertTree(InstalledDirectory);
        Directory.CreateDirectory(_root);
        SaveState(false, uninstalled: true);
        if (Directory.Exists(InstalledDirectory)) Directory.Delete(InstalledDirectory, true);
        _approvedFiles = null;
    }

    private JsonDocument? ReadState()
    {
        ReceiverPaths.AssertNoLinks(StatePath);
        if (!File.Exists(StatePath)) return null;
        using var file = File.OpenRead(StatePath);
        return JsonDocument.Parse(ReadManifestBytes(file));
    }

    private void SaveState(bool enabled, bool uninstalled = false, string? archive = null)
    {
        ReceiverPaths.AssertNoLinks(StatePath);
        var temporary = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(new { enabled, uninstalled, archiveSha256 = uninstalled ? null : archive ?? trust?.Sha256 }, Json)); File.Move(temporary, StatePath, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // Keep this read-only handle open from confirmation through installation.
    internal static FileStream Open(string path)
    {
        ReceiverPaths.AssertNoLinks(path);
        var file = ClassroomPluginLaunchFiles.OpenSingleFile(path, useAsync: true);
        if (file.Length is > 0 and <= MaximumArchiveBytes) return file;
        file.Dispose();
        throw new InvalidDataException("请选择有效的视频展台 ZIP 插件包。");
    }

    private async Task<ZipArchive> OpenApprovedAsync(FileStream file, CancellationToken token)
    {
        if (!HasApprovedBuild || file.Length != trust!.Size) throw new InvalidDataException(Unapproved);
        file.Position = 0;
        if (!Convert.ToHexString(await SHA256.HashDataAsync(file, token)).Equals(trust.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Unapproved);
        file.Position = 0;
        return new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
    }

    private ClassroomPluginManifest InspectApproved(ZipArchive archive)
    {
        var manifest = Inspect(archive);
        if (manifest.Version != trust!.Version) throw new InvalidDataException(Unapproved);
        return manifest;
    }

    private async Task<Dictionary<string, (long Length, byte[] Sha256)>> ReadApprovedFilesAsync(CancellationToken token)
    {
        if (_approvedFiles is not null) return _approvedFiles;
        var cached = Path.Combine(InstalledDirectory, ArchiveCopyName);
        var path = File.Exists(cached) ? cached : bundledArchive;
        if (path is null || !File.Exists(path)) throw new InvalidDataException(Unapproved);
        await using var file = Open(path);
        using var archive = await OpenApprovedAsync(file, token);
        InspectApproved(archive);
        return _approvedFiles = await GetApprovedFilesAsync(archive, archive.GetEntry(FileHashIndexName), token);
    }

    private static async Task<Dictionary<string, (long Length, byte[] Sha256)>> GetApprovedFilesAsync(
        ZipArchive archive, ZipArchiveEntry? index, CancellationToken token)
    {
        // The ZIP pin authenticates the index. Older approved builds have no index.
        var hashes = index is null ? null : ReadFileHashIndex(index);
        var files = new Dictionary<string, (long Length, byte[] Sha256)>(StringComparer.Ordinal);
        foreach (var item in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (IsDirectory(item)) continue;
            var name = item.FullName.Replace('\\', '/');
            if (hashes is not null && name != FileHashIndexName)
            {
                if (!hashes.Remove(name, out var hash)) throw new InvalidDataException(Unapproved);
                files.Add(name, (item.Length, hash));
            }
            else
            {
                using var source = item.Open();
                files.Add(name, (item.Length, await SHA256.HashDataAsync(source, token)));
            }
        }
        if (hashes is { Count: > 0 }) throw new InvalidDataException(Unapproved);
        return files;
    }

    private static Dictionary<string, byte[]> ReadFileHashIndex(ZipArchiveEntry index)
    {
        if (index.Length is <= 0 or > 1_048_576) throw new InvalidDataException(Unapproved);
        using var source = index.Open();
        using var document = JsonDocument.Parse(source, new JsonDocumentOptions { MaxDepth = 2 });
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException(Unapproved);
        var hashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in document.RootElement.EnumerateObject())
            if (entry.Value.ValueKind != JsonValueKind.String || entry.Value.GetString() is not { Length: 64 } hash ||
                !hash.All(char.IsAsciiHexDigit) || !hashes.TryAdd(entry.Name, Convert.FromHexString(hash)))
                throw new InvalidDataException(Unapproved);
        return hashes;
    }

    private static byte[] ReadManifestBytes(Stream source)
    {
        var bytes = new byte[16385];
        var read = source.ReadAtLeast(bytes, bytes.Length, false);
        if (read is 0 or > 16384) throw new InvalidDataException("插件清单大小无效。");
        return bytes[..read];
    }

    private ClassroomPluginManifest ParseManifest(byte[] bytes)
    {
        if (bytes.Length is <= 0 or > 16384) throw new InvalidDataException("插件清单大小无效。");
        ClassroomPluginManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<ClassroomPluginManifest>(bytes, Json); }
        catch (JsonException) { throw new InvalidDataException("插件清单格式无效。"); }
        if (manifest is null || manifest.SchemaVersion != 1 || manifest.HostApiVersion != 1 || manifest.Id != PluginId ||
            manifest.Name != "视频展台" || manifest.Runtime is not ("win-x64" or "win-x86") || manifest.Runtime != runtime ||
            manifest.Version is null || !System.Text.RegularExpressions.Regex.IsMatch(manifest.Version, @"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant) ||
            manifest.EntryPoint != ExecutableName || manifest.WebView2 is not (null or "host"))
            throw new InvalidDataException("插件清单或架构不适用于本机，请选择 " + runtime + " 视频展台包。");
        SafePath(_root, manifest.EntryPoint);
        return manifest;
    }

    internal ClassroomPluginManifest Inspect(ZipArchive archive)
    {
        if (archive.Entries.Count is 0 or > 12000) throw new InvalidDataException("插件包文件数量无效。");
        var entries = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        foreach (var item in archive.Entries)
        {
            var path = SafePath(_root, item.FullName);
            var relative = Path.GetRelativePath(_root, path);
            var directory = IsDirectory(item);
            if (!entries.TryAdd(relative, directory)) throw new InvalidDataException("插件包包含重复文件名。");
            var kind = (item.ExternalAttributes >> 16) & 0xF000;
            if (kind is not (0 or 0x8000 or 0x4000) || (item.ExternalAttributes & 0x400) != 0)
                throw new InvalidDataException("插件包不能包含链接或特殊文件。");
            if (item.Length < 0 || (expanded = checked(expanded + item.Length)) > MaximumExpandedBytes)
                throw new InvalidDataException("插件包解压大小超出限制。");
            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts.Any(p => p.Equals(ArchiveCopyName, StringComparison.OrdinalIgnoreCase) || p.Equals("data", StringComparison.OrdinalIgnoreCase) || p.Equals("preserved-data", StringComparison.OrdinalIgnoreCase) || p.Equals("User Data", StringComparison.OrdinalIgnoreCase)) ||
                Path.GetExtension(relative).ToLowerInvariant() is ".pfx" or ".p12" or ".pem" or ".key" or ".dpapi" or ".db" ||
                Path.GetFileName(relative).ToLowerInvariant() is "config.json" or "state.json" or "settings.json" or "video-booth-state.json")
                throw new InvalidDataException("插件包含个人资料、缓存或密钥，请使用干净的插件分发包。");
        }
        foreach (var entry in entries.Keys)
        {
            var parent = Path.GetDirectoryName(entry);
            while (!string.IsNullOrEmpty(parent))
            {
                if (entries.TryGetValue(parent, out var directory) && !directory) throw new InvalidDataException("插件包文件与目录冲突。");
                parent = Path.GetDirectoryName(parent);
            }
        }
        var manifestEntry = archive.GetEntry("plugin.json") ?? throw new InvalidDataException("插件包根目录缺少 plugin.json。");
        if (manifestEntry.Length > 16384) throw new InvalidDataException("插件清单过大。");
        using var source = manifestEntry.Open();
        var manifest = ParseManifest(ReadManifestBytes(source));
        if (manifest.WebView2 == "host" && entries.Keys.Any(path => path.Equals("browser", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("browser\\", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("使用教室端运行组件的展台包不能包含私有浏览器目录。");
        var executable = archive.Entries.SingleOrDefault(e => string.Equals(e.FullName.Replace('/', '\\'), manifest.EntryPoint.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase));
        if (executable is null || executable.Length < 64) throw new InvalidDataException("插件入口不存在或不是有效的程序。");
        using var stream = executable.Open(); using var reader = new BinaryReader(stream);
        var header = reader.ReadBytes(64);
        if (header.Length != 64 || header[0] != 'M' || header[1] != 'Z') throw new InvalidDataException("插件入口不是 Windows 程序。");
        var offset = BitConverter.ToInt32(header, 60);
        if (offset < 64 || offset > Math.Min(executable.Length - 6, 1024 * 1024)) throw new InvalidDataException("插件程序头无效。");
        reader.ReadBytes(offset - 64);
        if (reader.ReadUInt32() != 0x4550 || reader.ReadUInt16() != (runtime == "win-x64" ? 0x8664 : 0x14C))
            throw new InvalidDataException("插件运行程序的架构与清单不符。");
        return manifest;
    }

    private static bool IsDirectory(ZipArchiveEntry item) => item.FullName.EndsWith('/') || item.FullName.EndsWith('\\');

    private static string SafePath(string directory, string value)
    {
        if (string.IsNullOrEmpty(value) || Path.IsPathRooted(value) || value.Contains(':')) throw new InvalidDataException("插件包含绝对路径。");
        var normalized = value.Replace('/', '\\').TrimEnd('\\');
        var parts = normalized.Split('\\');
        foreach (var part in parts)
        {
            var stem = part.Split('.')[0];
            if (part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                System.Text.RegularExpressions.Regex.IsMatch(stem, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                throw new InvalidDataException("插件包含不安全或重复解释的路径。");
        }
        var resolved = Path.GetFullPath(Path.Combine(directory, normalized));
        if (!resolved.StartsWith(Path.GetFullPath(directory).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("插件路径越过安装目录。");
        return resolved;
    }

    internal static IEnumerable<string> EnumerateFiles(string path, Action<string>? lockDirectory = null)
    {
        ReceiverPaths.AssertNoLinks(path);
        var directories = new Stack<string>();
        directories.Push(path);
        var count = 0;
        while (directories.TryPop(out var directory))
        {
            lockDirectory?.Invoke(directory);
            foreach (var child in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++count > 24000) throw new InvalidDataException("插件目录的文件数量无效。");
                var attributes = File.GetAttributes(child);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("插件文件包含链接，请先恢复原安装文件。");
                if ((attributes & FileAttributes.Directory) != 0) directories.Push(child);
                else yield return child;
            }
        }
    }

    private static void AssertTree(string path)
    {
        foreach (var file in EnumerateFiles(path)) ClassroomPluginLaunchFiles.AssertSingleLink(file);
    }
}
