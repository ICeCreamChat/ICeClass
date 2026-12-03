using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace ICeClass.Desktop;

internal sealed partial class DesktopWindow
{
    private async Task<string> ReadEmbeddedScriptAsync(string name)
    {
        using var source = typeof(DesktopWindow).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"教师端缺少内置脚本 {name}。");
        using var reader = new StreamReader(source);
        var script = await reader.ReadToEndAsync(_lifetime.Token);
        return !string.IsNullOrWhiteSpace(script) ? script : throw new InvalidDataException($"教师端内置脚本 {name} 为空。");
    }

    private static Task<string> RegisterSchoolScriptAsync(CoreWebView2 core, string script, string origin) =>
        core.AddScriptToExecuteOnDocumentCreatedAsync(script.Replace("__SCHOOL_ORIGIN__", JsonSerializer.Serialize(origin)));

    private static async Task VerifyUpdateBridgeAsync(CoreWebView2 core, string script, CancellationToken token)
    {
        // Exercise the installed browser, profile and bridge without contacting the school or using its session.
        const string origin = "https://desktop-startup.invalid";
        var address = $"{origin}/{Guid.NewGuid():N}";
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var page = new MemoryStream("""
            <!doctype html><meta charset="utf-8"><title>ICeClass</title>
            <script>
              document.addEventListener('DOMContentLoaded', () => {
                const host = window.ICeClassTeacherHost;
                if (host?.workbenchHeader === true && typeof host.catalog === 'function' && typeof host.execute === 'function' &&
                    typeof host.setWorkbenchHeader === 'function') host.setWorkbenchHeader(true);
                else window.chrome.webview.postMessage({type: 'iceclass-teacher-shell', ready: false});
              }, {once: true});
            </script>
            """u8.ToArray(), writable: false);
        void ServePage(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            if (args.Request.Uri == address)
                args.Response = core.Environment.CreateWebResourceResponse(page, 200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
        }
        void OnReply(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (args.Source == address && TryReadWorkbenchHeader(args.WebMessageAsJson, out var value) && value is { } result)
                ready.TrySetResult(result);
        }
        void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args) =>
            ready.TrySetException(new InvalidOperationException($"教师端就绪检查期间 WebView2 进程中断：{args.ProcessFailedKind}"));

        var scriptId = await RegisterSchoolScriptAsync(core, script, origin);
        try
        {
            core.AddWebResourceRequestedFilter(address, CoreWebView2WebResourceContext.Document);
            core.WebResourceRequested += ServePage;
            core.WebMessageReceived += OnReply;
            core.ProcessFailed += OnProcessFailed;
            try
            {
                token.ThrowIfCancellationRequested();
                core.Navigate(address);
                if (!await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), token))
                    throw new InvalidDataException("教师端内置操作桥未能完成本机就绪检查。");
            }
            finally
            {
                core.WebResourceRequested -= ServePage;
                core.WebMessageReceived -= OnReply;
                core.ProcessFailed -= OnProcessFailed;
                core.RemoveWebResourceRequestedFilter(address, CoreWebView2WebResourceContext.Document);
            }
        }
        finally { core.RemoveScriptToExecuteOnDocumentCreated(scriptId); }
    }
}
