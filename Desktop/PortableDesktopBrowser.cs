using ICeClass.Receiver;
using ICeClass.WebViews;
using Microsoft.Web.WebView2.Core;

namespace ICeClass.Desktop;

internal sealed class PortableDesktopBrowser : ReadingBrowser
{
    protected override async Task<CoreWebView2Controller> CreateControllerAsync(IntPtr handle, string profileDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var configuredFolder = Environment.GetEnvironmentVariable(ClassroomWebViewBrowser.FolderVariable);
        if (string.IsNullOrWhiteSpace(configuredFolder) || !Path.IsPathFullyQualified(configuredFolder))
            throw new InvalidOperationException("U 盘启动器未提供 WebView2 运行组件路径。");
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuredFolder));
        if (!File.Exists(Path.Combine(folder, ClassroomWebViewBrowser.Executable)))
            throw new InvalidOperationException("U 盘版 WebView2 运行组件缺失。");

        // The WebView2 loader can override the API arguments with process environment variables.
        Environment.SetEnvironmentVariable(ClassroomWebViewBrowser.ProfileVariable, profileDirectory);
        var environment = await CoreWebView2Environment.CreateAsync(folder, profileDirectory);
        token.ThrowIfCancellationRequested();
        var actualProfile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(environment.UserDataFolder));
        if (!string.Equals(actualProfile, profileDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("WebView2 未使用 U 盘版资料目录。");

        var controller = await environment.CreateCoreWebView2ControllerAsync(handle);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!ClassroomWebViewBrowser.IsBrowserProcess(controller.CoreWebView2.BrowserProcessId, folder))
                throw new InvalidOperationException("WebView2 未使用 U 盘启动器提供的运行组件。");
            return controller;
        }
        catch { controller.Close(); throw; }
    }
}
