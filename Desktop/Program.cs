using Avalonia;
using System.IO.Pipes;
using ICeClass.Diagnostics;
using ICeClass.Updates;

namespace ICeClass.Desktop;

internal static class Program
{
    internal static LaunchOptions Options { get; private set; } = null!;
    internal static string InstanceName => Options.InstanceName;
    internal const byte ShowInstance = 1;
    internal const byte ExitPortableInstance = 2;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--portable-exit", StringComparer.Ordinal))
        {
            try
            {
                var options = LaunchOptions.Parse(args);
                return options.Portable && SendInstanceRequest(options.InstanceName, ExitPortableInstance) ? 0 : 3;
            }
            catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
            {
                return 3;
            }
        }

        var launch = LaunchOptions.Parse(args);
        if (!launch.Portable && File.Exists(Path.Combine(AppContext.BaseDirectory, "portable-only.txt")))
        {
            Console.Error.WriteLine("请使用 U 盘启动器打开教师端。");
            return 2;
        }

        Options = launch;
        ProcessFailures.Register(DesktopLog.WriteLocal);
        using var instance = new Mutex(true, @"Local\" + InstanceName, out var first);
        if (!first)
        {
            SendInstanceRequest(InstanceName, ShowInstance);
            return 0;
        }
        try
        {
            try
            {
                if (!Options.Portable && !DesktopUpdates.IsConfirmationLaunch && UpdateInstaller.TryLaunchPending(AppContext.BaseDirectory,
                    "ICeClass.Desktop.exe", Options.RestartArguments(), DesktopUpdates.CurrentVersion)) return 0;
            }
            catch (Exception error) { DesktopLog.Write(error); }
            AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
            return 0;
        }
        finally { instance.ReleaseMutex(); }
    }

    private static bool SendInstanceRequest(string instanceName, byte command)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(2500));
            using var pipe = new NamedPipeClientStream(".", instanceName, PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            pipe.ConnectAsync(timeout.Token).GetAwaiter().GetResult();
            pipe.WriteAsync([command], 0, 1, timeout.Token).GetAwaiter().GetResult();
            return true;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
