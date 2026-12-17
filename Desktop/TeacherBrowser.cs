using ICeClass.Receiver;
using ICeClass.WebViews;
using Microsoft.Web.WebView2.Core;

namespace ICeClass.Desktop;

internal sealed class TeacherBrowser(IProgress<string> progress) : ReadingBrowser
{
    protected override async Task<CoreWebView2Controller> CreateControllerAsync(IntPtr handle, string profileDirectory, CancellationToken token)
    {
        if (!ClassroomWebViewPackage.DirectLaunch)
            return await base.CreateControllerAsync(handle, profileDirectory, token);

        // Both runtimes use the existing per-school profile. Never move login data into the kit.
        async Task<CoreWebView2Controller> OpenAsync(string folder)
        {
            var environment = await CoreWebView2Environment.CreateAsync(folder, profileDirectory);
            token.ThrowIfCancellationRequested();
            if (!ClassroomWebViewBrowser.IsSuitableVersion(environment.BrowserVersionString))
                throw new NotSupportedException("教师端网页组件版本过低。");
            var controller = await environment.CreateCoreWebView2ControllerAsync(handle);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!ClassroomWebViewBrowser.IsBrowserProcess(controller.CoreWebView2.BrowserProcessId, folder))
                    throw new InvalidOperationException("教师端网页组件路径与所选版本不符。");
                return controller;
            }
            catch { controller.Close(); throw; }
        }

        string? system = null;
        try
        {
            system = ClassroomWebViewBrowser.FindEvergreen(System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
            if (system is not null && ClassroomWebViewPackage.CanStartImmediately(system))
            {
                var first = await OpenAsync(system);
                ClassroomWebViewPackage.PrepareInBackground();
                return first;
            }
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            system = null;
            DesktopLog.Write(error);
        }

        try
        {
            var folder = await Task.Run(() => ClassroomWebViewPackage.PrepareAsync(token, progress: progress), token);
            token.ThrowIfCancellationRequested();
            return await OpenAsync(folder);
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            DesktopLog.Write(error);
            token.ThrowIfCancellationRequested();
            if (system is null) throw;
            return await OpenAsync(system);
        }
    }
}
