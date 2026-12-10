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
        try
        {
            if (args is ["--portable", var directory, ..])
            {
                ReceiverPaths.InitializePortable(directory);
                args = args[2..];
            }
            else if (worker && Environment.GetEnvironmentVariable(ReceiverPaths.PortableEnvironmentVariable) is { Length: > 0 } inherited)
                ReceiverPaths.InitializePortable(inherited);
            else if (args.Contains("--portable") || File.Exists(Path.Combine(AppContext.BaseDirectory, ReceiverPaths.PortableOnlyMarker)))
                throw new ArgumentException("请双击 U 盘根目录的“启动公开课教室端.cmd”。");
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            if (args.FirstOrDefault() == "--portable") Console.Error.WriteLine(error.Message);
            else MessageBoxW(IntPtr.Zero, error.Message, "ICeClass 便携教室端", 0x10);
            Environment.ExitCode = 2;
            return;
        }

        ProcessFailures.Register(AppLog.ProcessFailure);
        if (worker) { ClassroomAgentWorker.Run(); return; }
        if (ReceiverPaths.PortableRoot is { } portable)
        {
            InstanceActivation.Scope = InstanceActivation.PortableScope(portable);
            if (args is ["--portable-exit"])
            {
                Environment.ExitCode = InstanceActivation.RequestPortableExit() ? 0 : 3;
                return;
            }
            if (args is ["--portable-prepare" or "--portable-cleanup"])
            {
                RunPortableMaintenance(args[0] == "--portable-prepare");
                return;
            }
            if (args.Length > 0 && args is not [PaperClassroom or "--background"])
            {
                Environment.ExitCode = 2;
                return;
            }
        }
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
                // Only startup skips the helper's own confirmation launch. Later manual updates remain available.
                if (PaperBinding is null && ReceiverConfig.AllowsInstallIntegration && !confirmingUpdate && UpdateInstaller.TryLaunchPending(AppContext.BaseDirectory,
                    "ICeClass.exe", ReceiverUpdateService.RestartArguments(), ReceiverUpdateService.CurrentVersionText)) return;
            }
            catch (Exception error) { AppLog.Error("Could not apply prepared update at startup", error); }
            if (!ReceiverConfig.UsesPortableMode && UpdateInstaller.IsUpdateLaunch) ClassroomWebViewRuntime.PrepareAfterUpdate();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally { instance.ReleaseMutex(); }
    }

    private static void RunPortableMaintenance(bool prepare)
    {
        try
        {
            using var instance = new Mutex(false, MutexName);
            try
            {
                if (!instance.WaitOne(0))
                {
                    Environment.ExitCode = 4;
                    return;
                }
            }
            catch (AbandonedMutexException) { }
            try
            {
                if (prepare) PreparePortableAssetsAsync().GetAwaiter().GetResult();
                else ClassroomPluginProcess.RemovePortableProfile();
            }
            finally { instance.ReleaseMutex(); }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.Error.WriteLine(error.Message);
            AppLog.Error("Portable classroom maintenance failed", error);
            Environment.ExitCode = 1;
        }
    }

    private static async Task PreparePortableAssetsAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        if (!await VoiceResourceFiles.Resources.IsReadyAsync(token))
            throw new InvalidDataException("U 盘语音资源不完整，请重新复制便携包。");

        var browser = await ClassroomWebViewRuntime.EnsureBundledAsync(token);
        var archive = Path.Combine(AppContext.BaseDirectory, ClassroomPluginPackage.BundledArchivePath);
        var package = new ClassroomPluginPackage(ReceiverPaths.PluginDirectory(AppContext.BaseDirectory), "win-x64",
            ClassroomPluginTrust.ReadEmbedded(), archive);
        await package.ProvisionBundledAsync(token);
        if (package.Read() is not null)
        {
            using var verified = await package.VerifyLaunchAsync(requireEnabled: false, token);
        }
        else
        {
            // A teacher may have uninstalled the plugin during this session. Preserve that choice.
            using var bundled = ClassroomPluginPackage.Open(archive);
            await package.InspectApprovedAsync(bundled, token);
        }
        File.WriteAllText(Path.Combine(ReceiverPaths.PortableRoot!, "webview2-path.txt"), browser);
        AppLog.Info("Portable offline voice, WebView2 and signed VideoBooth assets verified");
    }

    private static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
    }
}
