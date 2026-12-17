using System.Runtime.InteropServices;
using Avalonia.Threading;
using ICeClass.Updates;
using ICeClass.WebViews;
using Microsoft.Web.WebView2.Core;

namespace ICeClass.Receiver;

internal sealed class ClassroomBrowser : ReadingBrowser
{
    internal string? InstalledBrowserFolder { private get; set; }
    internal CoreWebView2EnvironmentOptions? EnvironmentOptions { private get; set; }
    internal bool AllowReadingFrames { private get; init; }
    internal IProgress<string>? Preparation { private get; init; }

    protected override Task<CoreWebView2Controller> CreateControllerAsync(IntPtr handle, string profileDirectory, CancellationToken token) =>
        ClassroomWebViewRuntime.CreateControllerAsync(handle, profileDirectory, token, InstalledBrowserFolder, AllowReadingFrames, EnvironmentOptions, Preparation);
}

internal static class ClassroomWebViewRuntime
{
    internal static string BundledVersion => ClassroomWebViewPackage.Version;
    private const string Repair = "请从托盘退出班伴，将教室端完整包解压到本机新文件夹，保留 Resources，直接打开 ICeClass.exe。无需重新绑定。";
    private const string CheckPolicy = "若仍无法打开，请让学校管理员检查 WebView2 运行路径策略和组件的读取、执行权限。";

    private sealed class RuntimeException(string message, Exception? cause = null) : Exception(message, cause) { }

    internal static bool IsUnavailable(Exception error) => error is RuntimeException;

    private static bool MissingInterface(Exception error) => error is NotImplementedException or InvalidCastException ||
        error.HResult is unchecked((int)0x80004002) or unchecked((int)0x80004001); // E_NOINTERFACE / E_NOTIMPL

    internal static string? Recovery(Exception error) => error is RuntimeException ? error.Message :
        error is WebView2RuntimeNotFoundException || MissingInterface(error) ? Repair : null;

    internal static void PrepareAfterUpdate()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var root = AppContext.BaseDirectory;
                if (!File.Exists(IncrementalUpdates.TargetPath(root, ClassroomWebViewPackage.UpdatePath))) return;
                if (!ClassroomWebViewPackage.DirectLaunch && InstalledCandidate(RuntimeInformation.ProcessArchitecture, null) is not null) return;
                await ClassroomWebViewPackage.PrepareAsync(CancellationToken.None);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { AppLog.Error("Could not prepare the updated classroom WebView2 runtime", error); }
        });
    }

    private static string? InstalledCandidate(Architecture architecture, string? installedBrowserFolder)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(installedBrowserFolder)) return ClassroomWebViewBrowser.FindEvergreen(architecture);
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installedBrowserFolder));
            return ClassroomWebViewBrowser.IsCompatible(folder, architecture) ? folder : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            AppLog.Error("Could not inspect installed WebView2", error);
            return null;
        }
    }

    internal static Task<string> EnsureBundledAsync(CancellationToken token, ClassroomPluginLaunchFiles? files = null,
        Architecture architecture = Architecture.X64)
    {
        return ClassroomWebViewPackage.PrepareAsync(token, files, architecture);
    }

    private static volatile bool _installedFailed;
    private static volatile bool _fixedFailed;
    private static bool PreferFixed => ReceiverConfig.FieldTrial || ClassroomWebViewPackage.DirectLaunch;

    internal static async Task<string> SelectForPluginAsync(ClassroomPluginLaunchFiles files, Architecture architecture,
        string? installedBrowserFolder, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (PreferFixed && !_fixedFailed)
            {
                try { return await EnsureBundledAsync(token, files, architecture); }
                catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
                {
                    AppLog.Error("Bundled booth WebView2 unavailable", error);
                    if (InstalledCandidate(architecture, installedBrowserFolder) is { } fallback) return fallback;
                    throw;
                }
            }
            if ((!_installedFailed || installedBrowserFolder is not null) &&
                InstalledCandidate(architecture, installedBrowserFolder) is { } system) return system;
            return await EnsureBundledAsync(token, files, architecture);
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        { throw new RuntimeException("视频展台无法使用所需的 WebView2 运行组件。" + Repair + CheckPolicy, error); }
    }

    internal static async Task<CoreWebView2Controller> CreateControllerAsync(IntPtr parent, string profile,
        CancellationToken token, string? installedBrowserFolder = null, bool allowReadingFrames = false,
        CoreWebView2EnvironmentOptions? environmentOptions = null, IProgress<string>? progress = null)
    {
        async Task<CoreWebView2Controller> OpenAsync(string folder, string userData)
        {
            var environment = await CoreWebView2Environment.CreateAsync(folder, userData, environmentOptions);
            token.ThrowIfCancellationRequested();
            // The loader can replace even an explicit folder through machine policy.
            if (!ClassroomWebViewBrowser.IsSuitableVersion(environment.BrowserVersionString))
                throw new NotSupportedException("WebView2 " + environment.BrowserVersionString);
            var controller = await environment.CreateCoreWebView2ControllerAsync(parent);
            try
            {
                token.ThrowIfCancellationRequested();
                var core = controller.CoreWebView2;
                if (!ClassroomWebViewBrowser.IsBrowserProcess(core.BrowserProcessId, folder))
                    throw new InvalidOperationException("WebView2 selected an unexpected browser path.");
                // Exercise the same overload used for credentials, before any page or bridge is loaded.
                const string probe = "https://webview-check.invalid/";
                core.AddWebResourceRequestedFilter(probe, CoreWebView2WebResourceContext.Document, CoreWebView2WebResourceRequestSourceKinds.Document);
                core.RemoveWebResourceRequestedFilter(probe, CoreWebView2WebResourceContext.Document, CoreWebView2WebResourceRequestSourceKinds.Document);
                core.NewWindowRequested += (_, e) => e.Handled = true;
                core.DownloadStarting += (_, e) => e.Cancel = true;
                core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
                core.FrameNavigationStarting += (_, e) =>
                {
                    if (!allowReadingFrames || e.Uri is not ("about:srcdoc" or "about:blank")) e.Cancel = true;
                };
                return controller;
            }
            catch { controller.Close(); throw; }
        }

        try
        {
            token.ThrowIfCancellationRequested();
            async Task<CoreWebView2Controller> OpenBundledAsync(string userData)
            {
                var bundled = await Task.Run(() => ClassroomWebViewPackage.PrepareAsync(token, progress: progress), token);
                token.ThrowIfCancellationRequested();
                return await OpenAsync(bundled, userData);
            }

            var requested = installedBrowserFolder ?? Environment.GetEnvironmentVariable(ClassroomWebViewBrowser.FolderVariable);
            if (ClassroomWebViewPackage.DirectLaunch && !_installedFailed && requested is null &&
                InstalledCandidate(RuntimeInformation.ProcessArchitecture, null) is { } fast &&
                ClassroomWebViewPackage.CanStartImmediately(fast))
            {
                try
                {
                    var controller = await OpenAsync(fast, profile);
                    ClassroomWebViewPackage.PrepareInBackground();
                    return controller;
                }
                catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
                {
                    _installedFailed = true;
                    AppLog.Error("First launch system browser unavailable", error);
                }
            }
            if (PreferFixed)
            {
                // Use fresh, separate browser caches without moving classroom data or changing system policy.
                try
                {
                    var controller = await OpenBundledAsync(profile + (ReceiverConfig.FieldTrial ? ".trial-fixed" : ".fixed"));
                    _fixedFailed = false;
                    return controller;
                }
                catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
                {
                    AppLog.Error("Fixed WebView2 initialization failed", error);
                    token.ThrowIfCancellationRequested();
                    if (_installedFailed || InstalledCandidate(RuntimeInformation.ProcessArchitecture, requested) is not { } fallback) throw;
                    var recovered = await OpenAsync(fallback, ReceiverConfig.FieldTrial ? profile + ".trial-system" : profile);
                    _fixedFailed = true;
                    return recovered;
                }
            }

            if (InstalledCandidate(RuntimeInformation.ProcessArchitecture, requested) is { } installed)
            {
                try { return await OpenAsync(installed, profile); }
                catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
                {
                    AppLog.Error("Installed WebView2 initialization failed", error);
                    var recovered = await OpenBundledAsync(profile + ".fixed");
                    if (installedBrowserFolder is null) _installedFailed = true;
                    return recovered;
                }
            }
            return await OpenBundledAsync(profile);
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException or RuntimeException))
        { throw new RuntimeException("教室端无法使用所需的 WebView2 运行组件。" + Repair + CheckPolicy, error); }
    }

    internal static bool PermissionForThisRequest(CoreWebView2PermissionRequestedEventArgs args, Action<string> unavailable)
    {
        args.State = CoreWebView2PermissionState.Deny;
        try { args.SavesInProfile = false; return true; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            AppLog.Error("WebView2 per-request permission unavailable", error);
            Dispatcher.UIThread.Post(() => unavailable(Repair + CheckPolicy));
            return false;
        }
    }
}
