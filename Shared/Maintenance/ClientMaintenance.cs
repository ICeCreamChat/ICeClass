using System.Diagnostics;
using System.IO.Pipes;
using Microsoft.Win32;

namespace ICeClass.Maintenance;

internal static class ClientMaintenance
{
#if ICECLASS_RECEIVER
    internal const bool Teacher = false;
#else
    internal const bool Teacher = true;
#endif
    private static string EnsureTool(bool register)
    {
        var exe = Environment.ProcessPath ?? throw new IOException("无法确认程序位置。");
        var name = WindowsInstall.ProgramName(Teacher);
        if (!WindowsInstall.Same(Path.GetFileName(exe), name))
            throw new IOException("请从完整的班伴客户端打开。");
        var path = InstallTool(AppContext.BaseDirectory);
        if (register)
        {
            var version = typeof(ClientMaintenance).Assembly.GetName().Version!.ToString(3);
            WindowsInstall.Register(Registry.CurrentUser, Teacher, exe, path, version);
        }
        return path;
    }

    internal static string InstallTool(string installation)
    {
        // Creating Resources in a legacy installation would change its runtime and model paths.
        var folder = Updates.IncrementalUpdates.ResourceRoot(installation);
        var path = Path.Combine(folder, WindowsInstall.ToolName);
        WindowsInstall.CheckPath(path);
        using var source = typeof(ClientMaintenance).Assembly.GetManifestResourceStream("ICeClass.Maintenance.exe")
            ?? throw new IOException("缺少重置与卸载工具，请重新解压完整包。");
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (WindowsInstall.Inspect(path) is null || new FileInfo(path).Length != bytes.Length ||
            !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            if (File.Exists(path) && FileVersionInfo.GetVersionInfo(path).ProductName != WindowsInstall.Product)
                throw new IOException("工具位置已有其他文件，请先检查 " + path);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(bytes);
            File.Move(temporary, path, overwrite: true);
        }
        return path;
    }

    internal static int Register(Action<Exception> report)
    {
        try { EnsureTool(true); return 0; }
        catch (Exception error) { report(error); return 1; }
    }

    internal static Discovery Detect() => Discovery.Current(Path.Combine(
        Updates.IncrementalUpdates.ResourceRoot(AppContext.BaseDirectory), WindowsInstall.ToolName));

    // Only invoked by the final confirmation, after the application's normal exit checks.
    // The helper cannot accept a target directory. It validates a new scan against the
    // reviewed selection, then waits for this process to release its executable and data.
    internal static async Task HandOffAsync(MaintenanceRequest request)
    {
        if (Environment.GetEnvironmentVariable("ICECLASS_ACCEPTANCE_PROFILE") == "1" ||
            !request.Clients.Any(c => c.IsTeacher == Teacher && c.Preferred))
            throw new IOException("请从已安装的班伴客户端重新检测。");
        var tool = await Task.Run(() => EnsureTool(false));
        var id = Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(MaintenanceRequest.PipePrefix + id, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() };
        start.ArgumentList.Add(MaintenanceRequest.FinishArgument);
        start.ArgumentList.Add(id);
        using var process = Process.Start(start) ?? throw new IOException("无法启动本机清理。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try { await request.SendAsync(pipe, process.Id, timeout.Token); }
        catch (OperationCanceledException) { throw new IOException("本机清理未就绪，请重新检测。"); }
    }
}
