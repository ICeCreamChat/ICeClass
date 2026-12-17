using Avalonia;
using ICeClass.Diagnostics;
using ICeClass.Updates;
using System.Runtime.InteropServices;

namespace ICeClass.Receiver;

internal static class Program
{
    internal const string PaperClassroom = "--paper-classroom";
    internal static ReceiverConfig? PaperBinding { get; private set; }
    internal static string? PaperPreferencePath { get; private set; }
    private static string MutexName => "ICeClass.Receiver.SingleInstance" + InstanceActivation.Scope;
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string title, uint type);

    internal static bool IsUpdateArgument(string value) =>
        value == "--incremental-update-started" || value.StartsWith("--update-marker=", StringComparison.Ordinal);

    [STAThread]
    public static void Main(string[] args)
    {
        var worker = args is ["--banban-computer-worker"];
        // Never let an obsolete launcher open the installed school profile.
        if (args.Any(arg => arg.StartsWith("--portable", StringComparison.Ordinal)) ||
            File.Exists(Path.Combine(AppContext.BaseDirectory, "portable-only.txt")))
        {
            Environment.ExitCode = 2;
            return;
        }

        if (ReceiverConfig.FieldTrial || ClassroomWebViewPackage.DirectLaunch)
            ClassroomWebViewPackage.UsePrivateFolders();
        ProcessFailures.Register(AppLog.ProcessFailure);
        if (worker) { ClassroomAgentWorker.Run(); return; }
        if (VoiceResourcePackage.TryRun(args)) return;
        if (ClassroomBoothInstall.TryRun(args)) return;
        if (args is ["--install-classroom-webview2", var destination, var cabinet])
        {
            try { ClassroomWebViewPackage.EnsureAsync(destination, cabinet, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Console.Error.WriteLine(error.Message);
                AppLog.Error("Classroom WebView2 installation failed", error);
                Environment.ExitCode = 1;
            }
            return;
        }
        var launchArgs = args.Where(value => !IsUpdateArgument(value)).ToArray();
        var confirmingUpdate = launchArgs.Length != args.Length;
        if (ReceiverConfig.UsesAcceptanceProfile)
            InstanceActivation.Scope = ".acceptance." + ClassroomAgentPolicy.Identity(AppContext.BaseDirectory);
        var openPaper = launchArgs.Contains(PaperClassroom);
        if (openPaper && launchArgs is not [PaperClassroom])
        {
            if (launchArgs is not [PaperClassroom, var bindingFile] || bindingFile.StartsWith("--", StringComparison.Ordinal) ||
                !ReceiverConfig.TryRead(bindingFile, out var binding) ||
                string.IsNullOrWhiteSpace(binding.ClassId))
            {
                MessageBoxW(IntPtr.Zero, "无法读取这台白板的班级绑定。请检查纸卡课堂快捷方式。", "班班 · 纸卡课堂", 0x10);
                Environment.ExitCode = 2;
                return;
            }
            if (!ReceiverConfig.CanUseDefaultBinding(binding))
            {
                var key = CardQuizService.BindingKey(binding);
                PaperBinding = binding;
                PaperPreferencePath = Path.Combine(ReceiverPaths.DataRoot, "CardQuiz", key, "banban-pet.json");
                InstanceActivation.Scope = "." + key;
            }
        }
        using var instance = new Mutex(false, MutexName);
        if (!InstanceActivation.AcquireOrNotify(instance, launchArgs.Contains("--island-demo"), launchArgs.Contains("--island-shout-preview"), openPaper))
            return;
        try
        {
            try
            {
                if (ReceiverConfig.FieldTrial && !ReceiverConfig.UsesAcceptanceProfile && !ReceiverConfig.TryLoad(out _))
                {
                    MessageBoxW(IntPtr.Zero, "当前 Windows 用户没有可用的教室绑定。请用已绑定班伴的账号打开，不要重新绑定。", "班伴 · 现场验收", 0x30);
                    Environment.ExitCode = 2;
                    return;
                }
                // Only startup skips the helper's own confirmation launch. Later manual updates remain available.
                if (PaperBinding is null && ReceiverConfig.AllowsInstallIntegration && !confirmingUpdate && UpdateInstaller.TryLaunchPending(AppContext.BaseDirectory,
                    "ICeClass.exe", ReceiverUpdateService.RestartArguments(), ReceiverUpdateService.CurrentVersionText)) return;
            }
            catch (Exception error) { AppLog.Error("Could not apply prepared update at startup", error); }
            if (UpdateInstaller.IsUpdateLaunch) ClassroomWebViewRuntime.PrepareAfterUpdate();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally { instance.ReleaseMutex(); }
    }

    private static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
    }
}
