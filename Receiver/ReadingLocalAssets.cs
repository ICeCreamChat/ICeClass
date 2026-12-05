using System.Text.RegularExpressions;

namespace ICeClass.Receiver;

internal static class ReadingLocalAssets
{
    internal const string Host = "reading.iceclass.local";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Regex CacheDirectoryName = new(
        @"\A[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?-[a-f0-9]{32}(?<staged>\.(?:extract|incomplete)-[a-f0-9]{32})?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static FileStream? _activeCache;
    private static string? _ready;

    // File/directory creation and cache publication are synchronous disk work.
    // Run the whole preparation away from the caller's UI synchronization context.
    public static Task<string> EnsureAsync(CancellationToken token) => EnsureAsync(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ICeClass", "ReadingAssets"), token);

    internal static Task<string> EnsureAsync(string cacheParent, CancellationToken token) =>
        Task.Run(() => PrepareAsync(Path.GetFullPath(cacheParent), token), token);

    private static async Task<string> PrepareAsync(string parent, CancellationToken token)
    {
        await Gate.WaitAsync(token);
        try
        {
            if (_ready is not null) return _ready;
            var root = Path.Combine(parent,
                ReceiverUpdateService.CurrentVersionText + "-" + typeof(ReadingLocalAssets).Module.ModuleVersionId.ToString("N"));
            RequireUnlinkedPath(parent);
            Directory.CreateDirectory(parent);
            RequireUnlinkedPath(parent);
            using (await LockPublicationAsync(parent, token))
            {
                var marker = Path.Combine(root, ".complete");
                RequireUnlinkedPath(marker);
                if (!File.Exists(marker)) await PopulateAsync(root, token);
                // WebView2 opens assets on demand. Keep a read lease for the process lifetime.
                _activeCache = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            _ready = root;
            _ = Task.Run(() => Prune(parent, root));
            return root;
        }
        finally { Gate.Release(); }
    }

    private static async Task PopulateAsync(string root, CancellationToken token)
    {
        // Promote only after every resource is written, so readers never navigate a partial cache.
        var stage = root + ".extract-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(stage);
        var stagePrefix = stage + Path.DirectorySeparatorChar;
        var assembly = typeof(ReadingLocalAssets).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n =>
            n.StartsWith("ICeClass.Local/", StringComparison.Ordinal) || n == "ICeClass.Island.banban.portrait.webp"))
        {
            token.ThrowIfCancellationRequested();
            var relative = name == "ICeClass.Island.banban.portrait.webp" ? "assets/banban/portrait.webp"
                : name["ICeClass.Local/".Length..].Replace('\\', '/');
            var path = Path.GetFullPath(Path.Combine(stage, relative));
            if (!path.StartsWith(stagePrefix, StringComparison.OrdinalIgnoreCase))
                throw new IOException("活动资源路径无效。");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var input = assembly.GetManifestResourceStream(name)!;
            await using var output = File.Create(path);
            await input.CopyToAsync(output, token);
        }
        if (!File.Exists(Path.Combine(stage, "reading", "index.html"))) throw new IOException("客户端缺少本地活动资源。");
        await File.WriteAllTextAsync(Path.Combine(stage, ".complete"), ReceiverUpdateService.CurrentVersionText, token);
        if (Directory.Exists(root)) MoveAside(root);
        Directory.Move(stage, root);
    }

    internal static void Prune(string parent, string current)
    {
        try
        {
            RequireUnlinkedPath(parent);
            var cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (var directory in Directory.EnumerateDirectories(parent))
            {
                if (string.Equals(directory, current, StringComparison.OrdinalIgnoreCase)) continue;
                var name = CacheDirectoryName.Match(Path.GetFileName(directory));
                if (!name.Success) continue;
                try
                {
                    // Hold the publication lock while checking leases and retiring a generation.
                    // A different process can then safely publish the same generation again.
                    string retired;
                    using (OpenPublicationLock(parent))
                    {
                        RequireUnlinkedPath(directory);
                        var staged = name.Groups["staged"].Success;
                        if (staged ? Directory.GetLastWriteTimeUtc(directory) > cutoff
                            : !File.Exists(Path.Combine(directory, ".complete"))) continue;
                        if (!CanRetire(directory)) continue;
                        retired = staged ? directory : MoveAside(directory);
                    }
                    Directory.Delete(retired, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool CanRetire(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if (!CanRetire(entry)) return false;
            }
            else
            {
                using var unused = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.None);
            }
        }
        return true;
    }

    private static string MoveAside(string directory)
    {
        var retired = directory + ".incomplete-" + Guid.NewGuid().ToString("N");
        Directory.Move(directory, retired);
        Directory.SetLastWriteTimeUtc(retired, DateTime.UtcNow);
        return retired;
    }

    private static async Task<FileStream> LockPublicationAsync(string parent, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return OpenPublicationLock(parent); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            {
                await Task.Delay(60, token);
            }
        }
    }

    private static FileStream OpenPublicationLock(string parent)
    {
        var path = Path.Combine(parent, ".publication.lock");
        RequireUnlinkedPath(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static void RequireUnlinkedPath(string path)
    {
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(part); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("活动缓存路径不能使用链接。");
        }
    }
}
