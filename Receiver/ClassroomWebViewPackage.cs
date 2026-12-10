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

    private static Cabinet ReadManifest()
    {
        using var manifest = typeof(ClassroomWebViewPackage).Assembly.GetManifestResourceStream("ICeClass.Classroom.WebView2.json");
        return JsonSerializer.Deserialize<Cabinet>(manifest!, IncrementalUpdates.Json)!;
    }

    internal static async Task<string> EnsureAsync(string installDirectory, string? installerCab, CancellationToken token,
        ClassroomPluginLaunchFiles? pluginFiles = null, Architecture pluginArchitecture = Architecture.X64, string? bundledCab = null)
    {
        var target = IncrementalUpdates.SafePath(installDirectory, "WebView2/" + Package.Version);
        bool TryUsePreparedRuntime()
        {
            if (!HasPreparedRuntime(target)) return false;
            if (pluginFiles is null) VerifyTree(target, token);
            else LockForPlugin(target, pluginArchitecture, pluginFiles, token);
            return true;
        }

        if (installerCab is null && TryUsePreparedRuntime()) return target;

        await Installation.WaitAsync(token);
        try
        {
            if (installerCab is null && TryUsePreparedRuntime()) return target;
            var cab = installerCab ?? bundledCab ?? IncrementalUpdates.SafePath(installDirectory, UpdatePath);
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
                await using var cabinet = ClassroomPluginLaunchFiles.OpenSingleFile(cab, useAsync: true);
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
                VerifyTree(expanded, token);
                // Allow the WebView2 sandbox identities to read and execute the private runtime.
                await RunAsync("icacls.exe", incoming, expandedName, "/grant",
                    "*S-1-15-2-2:(OI)(CI)(RX)", "*S-1-15-2-1:(OI)(CI)(RX)");

                File.WriteAllText(Path.Combine(expanded, Marker), Package.Sha256);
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

    private static bool Complete(string directory) => RequiredFiles.All(file =>
        File.Exists(IncrementalUpdates.SafePath(directory, file))) &&
        ClassroomWebViewBrowser.IsCompatible(directory, Architecture.X64) &&
        FileVersionInfo.GetVersionInfo(IncrementalUpdates.SafePath(directory, ClassroomWebViewBrowser.Executable)).ProductVersion == Package.Version;

    private static bool HasPreparedRuntime(string directory)
    {
        var marker = IncrementalUpdates.SafePath(directory, Marker);
        if (!File.Exists(marker)) return false;
        using var file = ClassroomPluginLaunchFiles.OpenSingleFile(marker);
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
                try { ClassroomPluginLaunchFiles.AssertSingleLink(stream.SafeFileHandle); return stream; }
                catch { stream.Dispose(); throw; }
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            { await Task.Delay(100, token); }
        }
    }

    private static void LockForPlugin(string directory, Architecture architecture, ClassroomPluginLaunchFiles files, CancellationToken token)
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

    private static void VerifyTree(string directory, CancellationToken token, ClassroomPluginLaunchFiles? files = null)
    {
        Action<string>? lockDirectory = files is null ? null : files.LockDirectory;
        foreach (var file in ClassroomPluginPackage.EnumerateFiles(directory, lockDirectory))
        {
            token.ThrowIfCancellationRequested();
            if (files is null) ClassroomPluginLaunchFiles.AssertSingleLink(file);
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
        { AppLog.Error("Classroom WebView2 temporary directory cleanup failed", error); }
    }
}
