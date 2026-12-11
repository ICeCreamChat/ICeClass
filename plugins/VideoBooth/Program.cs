using System.Globalization;
using System.Drawing;
using System.Windows.Forms;
using ICeClass.VideoBooth.Transport;

namespace ICeClass.VideoBooth;

internal static class Program
{
    private static bool formsInitialized;

#if !ICECLASS_RECEIVER
    [STAThread]
    private static int Main(string[] args)
    {
        try { return Run(StartupOptions.Parse(args)); }
        catch (Exception error)
        {
            if (!args.Contains("--iceclass-pipe", StringComparer.Ordinal))
                MessageBox.Show(error.Message, "视频展台", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
#endif

    internal static int Run(StartupOptions options, BoothHostSettings? host = null, CancellationToken stopping = default)
    {
        Task<BoothServer>? server = null;
        IceClassPipeClient? client = null;
        DataDirectoryLease? lease = null;
        var managed = options.PipeName is not null;
        var exitCode = 0;
        try
        {
            // The receiver's manifest already selects PerMonitorV2. Do not set it
            // again after Avalonia has created windows.
            if (!formsInitialized)
            {
                if (host is null) Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                formsInitialized = true;
            }
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException, threadScope: true);
            stopping.ThrowIfCancellationRequested();
            if (options.PipeName is { } pipe)
            {
                client = IceClassPipeClient.Connect(pipe).GetAwaiter().GetResult();
                client.Send("state", StatusPayload("正在打开展台…")).GetAwaiter().GetResult();
            }
            stopping.ThrowIfCancellationRequested();
            if (client?.Disconnected.IsCancellationRequested == true) return 0;
            lease = DataDirectoryLease.Acquire(options.DataDirectory);
            server = Task.Run(() => BoothServer.Start(options.DataDirectory, managed, host));
            using var workbench = new WorkbenchForm(options.DataDirectory, server, client, options.FloatingBounds,
                hostCamera: client is not null, prepareFloat: options.Prepare, browserFolder: options.BrowserFolder, host: host);
            using var cancel = stopping.Register(workbench.RequestClose);
            if (options.Prepare)
            {
                workbench.FormClosed += (_, _) => Application.ExitThread();
                workbench.BeginInvoke((Action)(async () => await workbench.InitializeBrowser()));
                Application.Run();
            }
            else Application.Run(workbench);
            if (workbench.Initialized.Exception is not null) exitCode = 1;
        }
        catch (Exception error)
        {
            if (stopping.IsCancellationRequested || client?.Disconnected.IsCancellationRequested == true) return 0;
            exitCode = 1;
            if (lease is not null) WriteStartupError(options.DataDirectory, error, host is not null);
            if (client is not null)
                try { client.Send("state", StatusPayload(StartupFailure(error, host is not null))).GetAwaiter().GetResult(); } catch (Exception) { }
            if (!managed) MessageBox.Show(error.Message, "视频展台", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            try { if (server is not null) Task.Run(() => ReleaseServerAsync(server)).GetAwaiter().GetResult(); }
            catch (Exception error) { WriteStartupError(options.DataDirectory, error, host is not null); exitCode = 1; }
            finally
            {
                try { client?.Dispose(); }
                finally { lease?.Dispose(); }
            }
        }
        return exitCode;
    }

    internal static string StartupFailure(Exception error, bool builtIn) => builtIn
        ? "展台启动失败：请重新打开视频展台。若仍无法打开，请使用教室端安装包修复 WebView2。"
        : "展台启动失败：" + error.Message;

    internal static void WriteStartupError(string data, Exception error, bool builtIn)
    {
        try
        {
            File.WriteAllText(Path.Combine(data, "last-error.txt"),
                builtIn ? $"{error.GetType().Name} (0x{error.HResult:X8})" : error.ToString());
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }

    internal static object StatusPayload(string message)
    {
        const int maximum = 200;
        if (message.Length > maximum)
        {
            var length = char.IsSurrogatePair(message, maximum - 1) ? maximum - 1 : maximum;
            message = message[..length];
        }
        return new { message };
    }

    private static async Task ReleaseServerAsync(Task<BoothServer> startup)
    {
        BoothServer server;
        try { server = await startup; }
        catch when (startup.IsFaulted || startup.IsCanceled) { return; }
        await server.DisposeAsync();
    }
}

internal sealed record StartupOptions(string DataDirectory, string? PipeName, Rectangle? FloatingBounds, bool Prepare, string? BrowserFolder)
{
    internal static Rectangle ValidateBounds(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0 || x > int.MaxValue - width || y > int.MaxValue - height)
            throw new ArgumentException("展台浮窗范围无效。");
        return new Rectangle(x, y, width, height);
    }

    internal static StartupOptions Parse(string[] args)
    {
        string? directory = null, pipe = null, browserFolder = null;
        Rectangle? bounds = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var preview = false;
        var prepare = false;
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (name == "--preview" && seen.Add(name)) { preview = true; continue; }
            if (name == "--prepare" && seen.Add(name)) { prepare = true; continue; }
            if (name is not ("--data" or "--iceclass-pipe" or "--float-bounds" or "--browser-folder") || !seen.Add(name) || i + 1 == args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("展台启动参数无效。");
            var value = args[++i];
            if (name == "--data") directory = value;
            else if (name == "--iceclass-pipe") pipe = value;
            else if (name == "--browser-folder")
            {
                if (!Path.IsPathFullyQualified(value)) throw new ArgumentException("展台浏览器需要绝对路径。");
                browserFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            }
            else
            {
                var coordinates = value.Split(',');
                if (coordinates.Length != 4 || !int.TryParse(coordinates[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)
                    || !int.TryParse(coordinates[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y)
                    || !int.TryParse(coordinates[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
                    || !int.TryParse(coordinates[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height))
                    throw new ArgumentException("展台浮窗范围无效。");
                bounds = ValidateBounds(x, y, width, height);
            }
        }
        if (preview && pipe is not null) throw new ArgumentException("独立预览不能同时连接宿主。");
        if (pipe is not null && browserFolder is null) throw new ArgumentException("教室端未指定展台 WebView2 运行组件，请使用配套教室端。");
        if (pipe is null && browserFolder is not null) throw new ArgumentException("仅教室端可指定受管展台浏览器路径。");
        if (prepare && (pipe is null || bounds.HasValue)) throw new ArgumentException("仅受管展台可在确定位置前准备窗口。");
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ICeClass", "Receiver", "VideoBooth", "data");
        return new(Path.GetFullPath(directory), pipe, bounds, prepare, browserFolder);
    }
}
