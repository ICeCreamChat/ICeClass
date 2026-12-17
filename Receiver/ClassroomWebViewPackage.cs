using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using ICeClass.Updates;
using ICeClass.WebViews;

namespace ICeClass.Receiver;

internal static class ClassroomWebViewPackage
{
    private sealed record Cabinet(string Version, long Size, string Sha256);

    internal const string UpdatePath = "VoiceResources/WebView2-x64.cab";
    private static readonly Cabinet Package = ReadManifest();
    private static readonly SemaphoreSlim Installation = new(1);
    private static readonly string[] RequiredFiles =
        ["msedge.dll", "icudtl.dat", "resources.pak", "locales/zh-CN.pak"];
    private const string Marker = ".iceclass-cab-sha256";

    internal static string Version => Package.Version;
    internal static bool DirectLaunch => IncrementalUpdates.DirectLaunch(AppContext.BaseDirectory);
    internal static string CacheRoot => !DirectLaunch ? AppContext.BaseDirectory :
#if ICECLASS_RECEIVER
        Path.Combine(ReceiverPaths.DataRoot, "Receiver", "Runtime");
#else
        Path.Combine(ICeClass.Desktop.App.DataDirectory, "Runtime");
#endif

    internal static Task<string> PrepareAsync(CancellationToken token, RuntimeFileLease? pluginFiles = null,
        Architecture architecture = Architecture.X64, IProgress<string>? progress = null) =>
        EnsureAsync(CacheRoot, null, token, pluginFiles, architecture, DirectLaunch ? AppContext.BaseDirectory : null, progress);

    // Do not let a parent process redirect the private runtime or the school profile.
    internal static void UsePrivateFolders()
    {
        Environment.SetEnvironmentVariable(ClassroomWebViewBrowser.FolderVariable, null);
        Environment.SetEnvironmentVariable(ClassroomWebViewBrowser.ProfileVariable, null);
    }

    // A current system runtime can show the first page while the private copy is being prepared.
    // Never delay a lesson to expand the CAB when a known-good browser is already available.
    internal static bool CanStartImmediately(string? folder) =>
        DirectLaunch && folder is not null && !File.Exists(Path.Combine(CacheRoot, "WebView2", Version, Inventory))
        && System.Version.TryParse(Path.GetFileName(folder), out var installed) && installed >= System.Version.Parse(Version);

    private static int _preparing;
    internal static void PrepareInBackground()
    {
        if (Interlocked.Exchange(ref _preparing, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await PrepareAsync(CancellationToken.None); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
#if ICECLASS_RECEIVER
                AppLog.Error("Could not prepare private WebView2", error);
#else
                ICeClass.Desktop.DesktopLog.Write(error);
#endif
            }
            finally { Volatile.Write(ref _preparing, 0); }
        });
    }

    private static Cabinet ReadManifest()
    {
        using var manifest = typeof(ClassroomWebViewPackage).Assembly.GetManifestResourceStream("ICeClass.Classroom.WebView2.json");
        return JsonSerializer.Deserialize<Cabinet>(manifest!, IncrementalUpdates.Json)!;
    }

    internal static async Task<string> EnsureAsync(string installDirectory, string? installerCab, CancellationToken token,
        RuntimeFileLease? pluginFiles = null, Architecture pluginArchitecture = Architecture.X64, string? packageDirectory = null,
        IProgress<string>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var target = IncrementalUpdates.SafePath(installDirectory, "WebView2/" + Package.Version);
        bool TryUsePreparedRuntime()
        {
            if (!HasPreparedRuntime(target)) return false;
            if (packageDirectory is not null && !MatchesInventory(target, token)) return false;
            if (pluginFiles is null) VerifyTree(target, token);
            else LockForPlugin(target, pluginArchitecture, pluginFiles, token);
            return true;
        }

        if (installerCab is null && TryUsePreparedRuntime()) return target;

        progress?.Report("1/3  正在核对随包网页组件…");
        await Installation.WaitAsync(token);
        try
        {
            if (installerCab is null && TryUsePreparedRuntime()) return target;
            var cab = installerCab ?? IncrementalUpdates.TargetPath(packageDirectory ?? installDirectory, UpdatePath);
            // Older full distributions kept the cabinet beside the EXE.
            // Never substitute a different file for an explicit installer input or a corrupt update.
            if (installerCab is null && packageDirectory is null && !File.Exists(cab))
            {
                var bundled = IncrementalUpdates.SafePath(installDirectory, Path.GetFileName(UpdatePath));
                if (File.Exists(bundled)) cab = bundled;
            }
            cab = Path.GetFullPath(cab);
            if (!File.Exists(cab))
                throw new FileNotFoundException("找不到白板网页组件。", cab);
            ReceiverPaths.AssertNoLinks(cab);
            var root = Path.GetDirectoryName(target)!;

            // Publish a complete runtime by renaming a directory on the installation volume.
            var incoming = Path.Combine(root, "stage-" + Guid.NewGuid().ToString("N"));
            var previous = Path.Combine(root, "previous-" + Guid.NewGuid().ToString("N"));
            try
            {
                const string localCab = "WebView2-x64.cab";
                const string output = "expanded";
                // Keep out writers while expand.exe reads the verified cabinet.
                await using var cabinet = RuntimeFileLease.OpenSingleFile(cab, useAsync: true);
                if (cabinet.Length != Package.Size ||
                    !Convert.ToHexString(await SHA256.HashDataAsync(cabinet, token)).Equals(Package.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("白板网页组件缺失或未通过完整性检查。");
                if (TryUsePreparedRuntime()) return target;

                Directory.CreateDirectory(root);
                var lockFile = IncrementalUpdates.SafePath(root, ".install.lock");
                using var installLock = await WaitForInstallLockAsync(lockFile, token);
                if (TryUsePreparedRuntime()) return target;
                token.ThrowIfCancellationRequested();
                if (Directory.Exists(target)) VerifyTree(target, token);

                progress?.Report("2/3  正在展开网页组件，准备好后会自动打开…");
                Directory.CreateDirectory(Path.Combine(incoming, output));
                var cabArgument = cab;
                // expand.exe takes ANSI arguments. Use an ASCII staging name for Unicode source paths.
                if (!cab.All(char.IsAscii))
                {
                    cabArgument = localCab;
                    cabinet.Position = 0;
                    await using var copy = new FileStream(Path.Combine(incoming, localCab), FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 1024 * 1024, FileOptions.Asynchronous);
                    await cabinet.CopyToAsync(copy, token);
                }
                await RunAsync("expand.exe", incoming, cabArgument, "-F:*", output);
                var expandedName = Path.Combine(output, $"Microsoft.WebView2.FixedVersionRuntime.{Package.Version}.x64");
                var expanded = Path.Combine(incoming, expandedName);
                if (!Complete(expanded))
                    throw new InvalidDataException("白板网页组件内容与锁定版本不符。");
                progress?.Report("3/3  正在检查运行环境…");
                VerifyTree(expanded, token);
                // Allow the WebView2 sandbox identities to read and execute the private runtime.
                await RunAsync("icacls.exe", incoming, expandedName, "/grant",
                    "*S-1-15-2-2:(OI)(CI)(RX)", "*S-1-15-2-1:(OI)(CI)(RX)");

                File.WriteAllText(Path.Combine(expanded, Marker), Package.Sha256);
                if (packageDirectory is not null)
                    File.WriteAllText(Path.Combine(expanded, Inventory), InventoryStamp(expanded, token));
                if (Directory.Exists(target)) Directory.Move(target, previous);
                try { Directory.Move(expanded, target); }
                catch
                {
                    if (Directory.Exists(previous) && !Directory.Exists(target)) Directory.Move(previous, target);
                    throw;
                }
                DeleteStage(previous);
                if (pluginFiles is not null) LockForPlugin(target, pluginArchitecture, pluginFiles, token);
                return target;
            }
            finally { DeleteStage(incoming); }
        }
        finally { Installation.Release(); }
    }

    // An inexpensive cache freshness check, not a trust anchor. Only the pinned CAB may rebuild it.
    private const string Inventory = ".iceclass-tree";
    private static string InventoryStamp(string directory, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in RuntimeFileLease.EnumerateFiles(directory).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetRelativePath(directory, path);
            if (name == Inventory) continue;
            var file = new FileInfo(path);
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(name));
            hash.AppendData(BitConverter.GetBytes(file.Length));
            hash.AppendData(BitConverter.GetBytes(file.LastWriteTimeUtc.Ticks));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool MatchesInventory(string directory, CancellationToken token)
    {
        var path = IncrementalUpdates.SafePath(directory, Inventory);
        if (!File.Exists(path)) return false;
        using var file = RuntimeFileLease.OpenSingleFile(path);
        using var reader = new StreamReader(file);
        return file.Length == 64 && reader.ReadToEnd() == InventoryStamp(directory, token);
    }

    private static bool Complete(string directory) => RequiredFiles.All(file =>
        File.Exists(IncrementalUpdates.SafePath(directory, file))) &&
        ClassroomWebViewBrowser.IsCompatible(directory, Architecture.X64) &&
        FileVersionInfo.GetVersionInfo(IncrementalUpdates.SafePath(directory, ClassroomWebViewBrowser.Executable)).ProductVersion == Package.Version;

    private static bool HasPreparedRuntime(string directory)
    {
        var marker = IncrementalUpdates.SafePath(directory, Marker);
        if (!File.Exists(marker)) return false;
        using var file = RuntimeFileLease.OpenSingleFile(marker);
        using var reader = new StreamReader(file);
        return file.Length == Package.Sha256.Length && reader.ReadToEnd() == Package.Sha256 && Complete(directory);
    }

    private static async Task<FileStream> WaitForInstallLockAsync(string path, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                ReceiverPaths.AssertNoLinks(path);
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try { RuntimeFileLease.AssertSingleLink(stream.SafeFileHandle); return stream; }
                catch { stream.Dispose(); throw; }
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            { await Task.Delay(100, token); }
        }
    }

    private static void LockForPlugin(string directory, Architecture architecture, RuntimeFileLease files, CancellationToken token)
    {
        var root = Path.GetDirectoryName(directory)!;
        ReceiverPaths.AssertNoLinks(root);
        files.LockDirectory(Path.GetDirectoryName(root)!);
        files.LockDirectory(root);
        VerifyTree(directory, token, files);
        if (!HasPreparedRuntime(directory))
            throw new InvalidDataException("白板网页组件内容与锁定版本不符。");
        if (!ClassroomWebViewBrowser.IsCompatible(directory, architecture))
            throw new InvalidDataException("教室端 WebView2 运行组件与展台架构不兼容。");
        files.FixedRuntimeFolder = directory;
    }

    private static void VerifyTree(string directory, CancellationToken token, RuntimeFileLease? files = null)
    {
        Action<string>? lockDirectory = files is null ? null : files.LockDirectory;
        foreach (var file in RuntimeFileLease.EnumerateFiles(directory, lockDirectory))
        {
            token.ThrowIfCancellationRequested();
            if (files is null) RuntimeFileLease.AssertSingleLink(file);
            else files.LockFile(file);
        }
    }

    private static async Task RunAsync(string program, string workingDirectory, params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, program))
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Cannot start " + program);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var details = await output + await error;
        if (process.ExitCode != 0) throw new IOException($"{program} ({process.ExitCode}): {details.Trim()}");
    }

    private static void DeleteStage(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
#if ICECLASS_RECEIVER
            AppLog.Error("Classroom WebView2 temporary directory cleanup failed", error);
#else
            ICeClass.Desktop.DesktopLog.Write(error);
#endif
        }
    }
}
