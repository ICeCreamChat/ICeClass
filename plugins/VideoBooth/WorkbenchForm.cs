using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using ICeClass.VideoBooth.Transport;
using ICeClass.WebViews;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ICeClass.VideoBooth;

internal sealed class WorkbenchForm : Form
{
    private readonly string dataDirectory;
    private readonly string? browserFolder;
    private readonly Task<BoothServer> serverStartup;
    private readonly IceClassPipeClient? client;
    private readonly bool hostCamera;
    private readonly bool prepareFloat;
    private readonly CancellationTokenSource lifetime = new();
    private readonly HashSet<string> requests = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly OpeningView? loading;
    private Rectangle workbenchBounds;
    private Rectangle? resizeOrigin;
    private bool closing, closingAllowed, preparingPhone, initializing;
    private double videoAspect = 16d / 9;
    private BoothServer Server => serverStartup.Result; // Used only after startup completes.
    private string DesktopUrl => Server.DesktopUrl + (client is not null ? "&managed=1" : "");
    internal WebView2 Browser { get; } = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(231, 244, 252) };
    internal bool IsFloating { get; private set; }
    internal Task Initialized => initialized.Task;

    internal WorkbenchForm(BoothServer server, IceClassPipeClient? client = null, Rectangle? floatingBounds = null, bool hostCamera = false)
        : this(server.DataDirectory, Task.FromResult(server), client, floatingBounds, hostCamera) { }

    internal WorkbenchForm(string dataDirectory, Task<BoothServer> serverStartup, IceClassPipeClient? client,
        Rectangle? floatingBounds, bool hostCamera, bool prepareFloat = false, string? browserFolder = null)
    {
        this.dataDirectory = dataDirectory;
        this.browserFolder = browserFolder;
        this.serverStartup = serverStartup;
        this.client = client;
        this.hostCamera = hostCamera;
        this.prepareFloat = prepareFloat;
        Text = "视频展台";
        using var iconStream = typeof(WorkbenchForm).Assembly.GetManifestResourceStream("ICeClass.VideoBooth.Assets.app.ico");
        if (iconStream is not null) Icon = new Icon(iconStream);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1200, 780);
        MinimumSize = new Size(900, 620);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.None;
        Controls.Add(Browser);
        if (floatingBounds is { } target)
        {
            StartPosition = FormStartPosition.Manual;
            MinimumSize = Size.Empty;
            ClientSize = new Size(1, 1);
            Location = Screen.FromRectangle(target).Bounds.Location;
            Browser.Hide();
            loading = new OpeningView(client is null ? Close : null);
            Controls.Add(loading);
            CancelButton = loading.Cancel;
            UpdateLoadingPalette();
        }
        Shown += async (_, _) => await InitializeBrowser();
        FormClosing += OnClosing;
        FormClosed += (_, _) => lifetime.Cancel();
        _ = Handle;
        // The borderless WebView uses CSS pixels; size the client area after the
        // actual monitor DPI is known so 360px never becomes 240 CSS pixels.
        var work = Screen.FromHandle(Handle).WorkingArea;
        var standardSize = SizeWithin(LogicalSize(1200, 780), work);
        var standardBounds = new Rectangle(
            work.Left + (work.Width - standardSize.Width) / 2, work.Top + (work.Height - standardSize.Height) / 2,
            standardSize.Width, standardSize.Height);
        if (floatingBounds.HasValue)
        {
            PositionFloating(floatingBounds);
            if (client is not null) TopMost = false;
            workbenchBounds = standardBounds;
        }
        else
        {
            MinimumSize = SizeWithin(LogicalSize(900, 620), work);
            Bounds = standardBounds;
        }
        if (client is not null)
            _ = client.Run(DispatchCommand,
                () => { if (IsHandleCreated && !IsDisposed) BeginInvoke(Close); });
    }

    private Task DispatchCommand(JsonElement message)
    {
        var token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            BeginInvoke((Action)(async () =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    await HandleCommand(message);
                    completed.SetResult();
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { completed.SetCanceled(token); }
                catch (Exception error) { completed.SetException(error); }
            }));
        }
        catch (InvalidOperationException) when (token.IsCancellationRequested) { return Task.FromCanceled(token); }
        return completed.Task.WaitAsync(token);
    }

    // For a ring launch, leave the receiver's cancel control on top until the page can accept input.
    protected override bool ShowWithoutActivation => client is not null && IsFloating && !initialized.Task.IsCompletedSuccessfully;

    protected override void OnSystemColorsChanged(EventArgs e)
    {
        base.OnSystemColorsChanged(e);
        UpdateLoadingPalette();
    }

    private void UpdateLoadingPalette()
    {
        if (loading is null || !loading.Visible && Browser.Visible) return;
        var highContrast = SystemInformation.HighContrast;
        var background = highContrast ? SystemColors.Window : Color.FromArgb(223, 239, 251);
        BackColor = Browser.DefaultBackgroundColor = background;
        loading.ApplyPalette();
    }

    internal async Task InitializeBrowser()
    {
        if (initializing) return;
        initializing = true;
        try
        {
            var profile = Path.Combine(dataDirectory, "browser-profile");
            var local = Path.Combine(AppContext.BaseDirectory, "browser");
            var runtime = browserFolder ?? (ClassroomWebViewBrowser.IsCompatible(local, RuntimeInformation.ProcessArchitecture) ? local : null);
            if (browserFolder is not null)
            {
                // WebView2's loader applies these overrides even when CreateAsync specifies a folder.
                Environment.SetEnvironmentVariable(ClassroomWebViewBrowser.FolderVariable, browserFolder);
                Environment.SetEnvironmentVariable(ClassroomWebViewBrowser.ProfileVariable, profile);
            }
            // Local capture sends the host a numeric ICE offer. The host accepts only addresses on this PC.
            var options = hostCamera ? new CoreWebView2EnvironmentOptions("--disable-features=WebRtcHideLocalIpsWithMdns") : null;
            var environment = await CoreWebView2Environment.CreateAsync(runtime, profile, options).WaitAsync(lifetime.Token);
            if (!ClassroomWebViewBrowser.IsSuitableVersion(environment.BrowserVersionString) || browserFolder is not null &&
                !string.Equals(environment.UserDataFolder, profile, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("无法使用展台所需的 WebView2 运行组件或资料目录。");
            await Browser.EnsureCoreWebView2Async(environment).WaitAsync(lifetime.Token);
            var core = Browser.CoreWebView2;
            if (browserFolder is not null && !ClassroomWebViewBrowser.IsBrowserProcess(core.BrowserProcessId, browserFolder))
                throw new InvalidOperationException("展台未能启动教室端指定的 WebView2 运行组件。");
            await serverStartup.WaitAsync(lifetime.Token);
            if (closing) return;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.ServerCertificateErrorDetected += (_, e) =>
            {
                e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
                if (Uri.TryCreate(e.RequestUri, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host == "127.0.0.1" && uri.Port == Server.HttpsPort
                    && Server.Certificates.MatchesServerCertificatePem(e.ServerCertificate.ToPemEncoding()))
                    e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
            };
            core.PermissionRequested += (_, e) =>
            {
                e.SavesInProfile = false;
                e.State = IsCameraPermissionAllowed(e.Uri, e.PermissionKind)
                    ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            };
            core.NavigationStarting += (_, e) => { if (!IsTrustedDesktop(e.Uri)) e.Cancel = true; };
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.ProcessFailed += (_, _) => Close();
            core.WebMessageReceived += OnWebMessage;
            // Older builds persisted an incorrect camera denial. Reset only this booth's
            // camera origin so the request reaches the application policy again.
            await core.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Camera,
                new Uri(DesktopUrl).GetLeftPart(UriPartial.Authority), CoreWebView2PermissionState.Default);
            if (closing) return;
            var managed = client is not null ? "true" : "false";
            await core.AddScriptToExecuteOnDocumentCreatedAsync("window.nativeBooth = Object.freeze({managed:" + managed
                + ",cameraHandoff:" + managed + ",hostCamera:" + (hostCamera ? "true" : "false")
                + ",floating:" + (IsFloating || prepareFloat ? "true" : "false") + "});");
            var navigation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.NavigationCompleted += (_, e) => navigation.TrySetResult(e.IsSuccess);
            core.Navigate(DesktopUrl);
            if (!await navigation.Task.WaitAsync(TimeSpan.FromSeconds(20), lifetime.Token)) throw new InvalidOperationException("展台页面未能加载。");
            await pageReady.Task.WaitAsync(TimeSpan.FromSeconds(10), lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            if (await core.ExecuteScriptAsync("window.booth?.ready === true && ['freezeFrame','resumeReview','setReviewState','stop','setFloating','setNativeStatus','releaseLocalCamera','cameraAccess'].every(name=>typeof window.booth[name]==='function') && Array.from(document.styleSheets).some(sheet=>sheet.href?.endsWith('/assets/styles.css') && sheet.cssRules.length>0)") != "true")
                throw new InvalidOperationException("展台页面尚未准备完成。");
            lifetime.Token.ThrowIfCancellationRequested();
            if (IsFloating)
            {
                loading?.Hide();
                CancelButton = null;
                Browser.Show();
                TopMost = true;
            }
            initialized.TrySetResult();
            if (IsFloating && client is not null) Activate();
            if (IsFloating && ContainsFocus) Browser.Focus();
            if (client is not null) await client.Send("ready", new { });
        }
        catch (Exception error)
        {
            if (closing || lifetime.IsCancellationRequested || client?.Disconnected.IsCancellationRequested == true)
            {
                initialized.TrySetCanceled();
                Close();
                return;
            }
            initialized.TrySetException(error);
            Environment.ExitCode = 1;
            try { File.WriteAllText(Path.Combine(dataDirectory, "last-error.txt"), error.ToString()); } catch (IOException) { }
            await ReportStatus("展台启动失败：" + error.Message);
            Close();
        }
    }

    internal bool IsTrustedDesktop(string url) => serverStartup.IsCompletedSuccessfully && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.GetLeftPart(UriPartial.Path) == new Uri(DesktopUrl).GetLeftPart(UriPartial.Path)
        && uri.Query == new Uri(DesktopUrl).Query && uri.UserInfo.Length == 0;

    internal bool IsCameraPermissionAllowed(string origin, CoreWebView2PermissionKind kind) => !closing && !hostCamera
        && kind == CoreWebView2PermissionKind.Camera
        && Browser.Source is { } source && IsTrustedDesktop(source.AbsoluteUri)
        // PermissionRequested.Uri contains an origin, not the full desktop path/query.
        && Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0
        && uri.GetLeftPart(UriPartial.Authority) == new Uri(DesktopUrl).GetLeftPart(UriPartial.Authority);

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (closing || !IsTrustedDesktop(e.Source)) return;
        try
        {
            using var json = JsonDocument.Parse(e.WebMessageAsJson, new JsonDocumentOptions { MaxDepth = 16 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeValue) || typeValue.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return;
            var type = typeValue.GetString();
            switch (type)
            {
                case "ready": pageReady.TrySetResult(); break;
                case "review_requested": case "resume_requested": case "review_invalidated": case "question_requested":
                    var values = ProtocolValidation.EventPayload(type, payload);
                    if (client is not null) await client.Send(type, values);
                    break;
                case "open_workshop":
                    var workshop = ProtocolValidation.EventPayload(type, payload);
                    if (client is not null)
                    {
                        client.AllowHostForeground();
                        if (IsFloating) WindowState = FormWindowState.Minimized;
                        await client.Send(type, workshop);
                    }
                    break;
                case "list_cameras": case "camera_requested": case "camera_settled": case "camera_stopped":
                    var id = payload.GetProperty("id").GetString();
                    if (!Guid.TryParseExact(id, "N", out _)) return;
                    if (client is not null)
                    {
                        if (type == "list_cameras")
                        {
                            if (hostCamera) await client.Send(type, new { id });
                        }
                        else if (type != "camera_requested") await client.Send(type, new { id });
                        else if (hostCamera)
                        {
                            var offer = payload.GetProperty("offer").GetString();
                            var deviceId = payload.GetProperty("deviceId").GetString();
                            if (offer is not { Length: >= 32 and <= 16_384 } || deviceId is not { Length: <= 256 })
                                throw new InvalidDataException("展台摄像头连接参数无效。");
                            await client.Send(type, new { id, label = CameraLabel(payload), offer, deviceId });
                        }
                        else await client.Send(type, new { id, label = CameraLabel(payload) });
                    }
                    break;
                case "window":
                    if (!payload.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String) return;
                    switch (action.GetString())
                    {
                        case "float": await SetFloating(true); break;
                        case "restore": await SetFloating(false); break;
                        case "minimize": WindowState = FormWindowState.Minimized; break;
                        case "close": Close(); break;
                        case "drag": ReleaseCapture(); SendMessage(Handle, 0xA1, 2, 0); break;
                        case "resize": ResizeFloating(payload); break;
                    }
                    break;
                case "video_aspect":
                    if (payload.TryGetProperty("aspect", out var aspect) && aspect.TryGetDouble(out var number) && double.IsFinite(number) && number is >= 0.1 and <= 10) videoAspect = number;
                    break;
                case "prepare_phone": await PreparePhone(); break;
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or InvalidDataException or KeyNotFoundException or IOException or OperationCanceledException or ArgumentException or CryptographicException)
        { if (!closing) await ReportStatus(error.Message); }
    }

    private async Task PreparePhone()
    {
        if (preparingPhone) return;
        preparingPhone = true;
        try
        {
            await ReportStatus("正在准备手机连接…");
            await Server.RefreshNetworks(lifetime.Token);
            if (!Server.UsesPublicPhone && Server.PhonePreparation is null && ManagedPreparation.ReadSettings(AppContext.BaseDirectory) is { CameraDomain: not null } settings)
                await Server.EnablePhonePreparation(settings, cancellation: lifetime.Token);
            var status = Server.Address == "127.0.0.1" ? "请先让手机与电脑连接同一网络。"
                : Server.UsesPublicPhone || Server.TrustedEndpoint.IsReady || Server.PhonePreparation is not null ? "手机连接已准备，请扫码。"
                : "请扫码，按手机提示信任本机连接后打开摄像头。";
            await ReportStatus(status);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException or JsonException or ArgumentException or CryptographicException)
        { await ReportStatus("手机连接准备失败：" + error.Message); }
        finally { preparingPhone = false; }
    }

    private async Task ReportStatus(string message)
    {
        if (client is not null && !client.Disconnected.IsCancellationRequested)
            try { await client.Send("state", new { message }); } catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { Close(); }
        if (Browser.CoreWebView2 is not null && !closing)
            try { await Browser.CoreWebView2.ExecuteScriptAsync("window.booth?.setNativeStatus(" + JsonSerializer.Serialize(message) + ")"); }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or COMException) { }
    }

    internal async Task SetFloating(bool floating)
    {
        if (IsFloating != floating)
        {
            if (floating) PositionFloating(null);
            else
            {
                resizeOrigin = null;
                TopMost = false;
                WindowState = FormWindowState.Normal;
                var screen = Screen.FromRectangle(workbenchBounds);
                var work = screen.WorkingArea;
                MinimumSize = Size.Empty;
                MoveToMonitor(screen);
                Bounds = FitToArea(workbenchBounds, work);
                MinimumSize = SizeWithin(LogicalSize(900, 620), work);
                IsFloating = false;
            }
        }
        await InvokePage("setFloating", floating);
    }

    private void PositionFloating(Rectangle? selection)
    {
        if (!IsFloating) workbenchBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        resizeOrigin = null;
        WindowState = FormWindowState.Normal;
        var screen = selection is { } target ? Screen.FromRectangle(target) : Screen.FromHandle(Handle);
        var area = screen.Bounds;
        MinimumSize = Size.Empty;
        MoveToMonitor(screen);
        var minimum = SizeWithin(LogicalSize(360, 280), area);
        var bounds = selection ?? new Rectangle(Location, LogicalSize(580, Math.Clamp((int)(580 / videoAspect) + 112, 360, 620)));
        bounds.Width = Math.Max(bounds.Width, minimum.Width);
        bounds.Height = Math.Max(bounds.Height, minimum.Height);
        Bounds = FitToArea(bounds, area);
        MinimumSize = minimum;
        TopMost = true;
        IsFloating = true;
    }

    private void MoveToMonitor(Screen screen)
    {
        if (screen.DeviceName != Screen.FromHandle(Handle).DeviceName)
            Bounds = new Rectangle(screen.Bounds.Location, new Size(1, 1));
    }

    private void ResizeFloating(JsonElement payload)
    {
        if (!IsFloating || WindowState != FormWindowState.Normal ||
            !payload.TryGetProperty("phase", out var phase) || phase.ValueKind != JsonValueKind.String) return;
        var action = phase.GetString();
        if (action == "start") { resizeOrigin = Bounds; return; }
        var start = action == "step" ? Bounds : resizeOrigin;
        if (action == "end") resizeOrigin = null;
        if (start is not { } origin || action is not ("move" or "end" or "step") ||
            !ReadResizeDelta(payload, "dx", out var dx) || !ReadResizeDelta(payload, "dy", out var dy)) return;
        var area = Screen.FromRectangle(origin).Bounds;
        var scale = DeviceDpi / 96d;
        var minimum = SizeWithin(LogicalSize(360, 280), area);
        var width = Math.Clamp(origin.Width + (int)Math.Round(dx * scale), minimum.Width, Math.Max(minimum.Width, area.Right - origin.Left));
        var height = Math.Clamp(origin.Height + (int)Math.Round(dy * scale), minimum.Height, Math.Max(minimum.Height, area.Bottom - origin.Top));
        Bounds = FitToArea(new Rectangle(origin.Location, new Size(width, height)), area);
    }

    private static bool ReadResizeDelta(JsonElement payload, string name, out double delta)
    {
        delta = 0;
        return payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out delta) && double.IsFinite(delta) && Math.Abs(delta) <= 16384;
    }

    private static string CameraLabel(JsonElement payload) => payload.GetProperty("label").GetString() is { Length: <= 256 } label
        ? label.Trim() : throw new InvalidDataException("摄像头名称无效。");

    private async Task ActivateWindow(JsonElement placement)
    {
        var floatPlaced = placement.EnumerateObject().MoveNext();
        var changeMode = floatPlaced && !IsFloating;
        if (floatPlaced)
        {
            var bounds = StartupOptions.ValidateBounds(placement.GetProperty("x").GetInt32(), placement.GetProperty("y").GetInt32(),
                placement.GetProperty("width").GetInt32(), placement.GetProperty("height").GetInt32());
            PositionFloating(bounds);
        }
        else await SetFloating(false);
        WindowState = FormWindowState.Normal;
        Show(); Activate();
        if (floatPlaced)
        {
            // The first show can reset the hidden WinForms window's native Z order.
            TopMost = true;
            Browser.Focus();
        }
        if (changeMode) await InvokePage("setFloating", true);
    }

    private static Size SizeWithin(Size size, Rectangle area) => new(Math.Min(size.Width, area.Width), Math.Min(size.Height, area.Height));

    private static Rectangle FitToArea(Rectangle bounds, Rectangle area)
    {
        var size = SizeWithin(bounds.Size, area);
        return new Rectangle(Math.Clamp(bounds.X, area.Left, area.Right - size.Width),
            Math.Clamp(bounds.Y, area.Top, area.Bottom - size.Height), size.Width, size.Height);
    }

    private Size LogicalSize(int width, int height) => new((int)Math.Round(width * DeviceDpi / 96d), (int)Math.Round(height * DeviceDpi / 96d));

    internal async Task<JsonElement> InvokePage(string method, object? payload = null)
    {
        if (method is not ("freezeFrame" or "resumeReview" or "setReviewState" or "stop" or "setFloating" or "releaseLocalCamera" or "cameraAccess" or "cameraDevices"))
            throw new InvalidOperationException("不支持的页面操作。");
        if (Browser.CoreWebView2 is null || Browser.Source is not { } source || !IsTrustedDesktop(source.AbsoluteUri))
            throw new InvalidOperationException("展台页面尚未准备好。");
        var script = "(() => { try { if (!window.booth?.ready) throw new Error('展台页面尚未准备好。'); const value=window.booth."
            + method + "(" + JsonSerializer.Serialize(payload) + "); if(value && typeof value.then==='function') throw new Error('展台页面操作必须同步完成。'); return {ok:true,value:value??{}}; } catch(error) { return {ok:false,message:error.message}; } })()";
        using var document = JsonDocument.Parse(await Browser.CoreWebView2.ExecuteScriptAsync(script));
        var result = document.RootElement;
        if (!result.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException(result.TryGetProperty("message", out var error) ? error.GetString() : "展台页面未返回结果。");
        return result.GetProperty("value").Clone();
    }

    private async Task HandleCommand(JsonElement message)
    {
        if (client is null) return;
        var id = message.GetProperty("requestId").GetString()!;
        try
        {
            if (!requests.Add(id)) throw new InvalidOperationException("重复的展台请求。");
            if (closing) throw new InvalidOperationException("展台正在退出。");
            var payload = message.GetProperty("payload");
            switch (message.GetProperty("type").GetString())
            {
                case "activate":
                    await ActivateWindow(payload);
                    await client.Send("ack", new { }, id);
                    return;
                case "freeze_frame":
                    ProtocolValidation.Integer(payload.GetProperty("generation"));
                    var frame = await InvokePage("freezeFrame", payload);
                    await client.Send("frame", ProtocolValidation.Frame(frame), id);
                    return;
                case "resume": ProtocolValidation.Integer(payload.GetProperty("generation")); await InvokePage("resumeReview", payload); break;
                case "review_state": ProtocolValidation.Integer(payload.GetProperty("generation")); await InvokePage("setReviewState", payload); break;
                case "release_camera":
                    var release = await InvokePage("releaseLocalCamera", new { label = CameraLabel(payload) });
                    await client.Send("ack", new { released = release.GetProperty("released").GetBoolean() }, id);
                    return;
                case "camera_access":
                    if (!Guid.TryParseExact(payload.GetProperty("id").GetString(), "N", out _)) throw new InvalidDataException("展台相机操作无效。");
                    await InvokePage("cameraAccess", payload);
                    break;
                case "camera_devices":
                    if (!hostCamera || !Guid.TryParseExact(payload.GetProperty("id").GetString(), "N", out _))
                        throw new InvalidDataException("展台相机列表响应无效。");
                    await InvokePage("cameraDevices", payload);
                    break;
                case "stop": await InvokePage("stop"); break;
                case "exit":
                    if (Browser.CoreWebView2 is not null)
                        try { await InvokePage("stop"); } catch (InvalidOperationException) { }
                    await client.Send("ack", new { }, id); BeginInvoke(Close); return;
                default: throw new InvalidOperationException("不支持的展台命令。");
            }
            await client.Send("ack", new { }, id);
        }
        catch (Exception error)
        {
            if (client.Disconnected.IsCancellationRequested) { Close(); return; }
            try { await client.Send("error", new { message = error.Message }, id); }
            catch (Exception failure) when (failure is IOException or OperationCanceledException or ObjectDisposedException) { Close(); }
        }
    }

    private async void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (closingAllowed) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        lifetime.Cancel();
        try { if (Browser.CoreWebView2 is not null) await InvokePage("stop").WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception) { /* Disposing WebView also releases every capture track on engine failure. */ }
        finally { closingAllowed = true; Browser.Dispose(); Close(); }
    }

    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        if (message.Msg != 0x84 || (int)message.Result != 1 || IsFloating || WindowState != FormWindowState.Normal) return;
        var point = PointToClient(new Point((short)((long)message.LParam & 0xffff), (short)(((long)message.LParam >> 16) & 0xffff)));
        const int edge = 6;
        var left = point.X < edge; var right = point.X >= ClientSize.Width - edge;
        var top = point.Y < edge; var bottom = point.Y >= ClientSize.Height - edge;
        message.Result = (IntPtr)(top ? left ? 13 : right ? 14 : 12 : bottom ? left ? 16 : right ? 17 : 15 : left ? 10 : right ? 11 : 1);
    }

    private sealed class OpeningView : Panel
    {
        private const string LoadingName = "正在打开展台…";
        private readonly System.Windows.Forms.Timer pulse = new() { Interval = 60 };
        private static readonly Color IceTop = Color.FromArgb(238, 247, 253),
            IceBottom = Color.FromArgb(205, 228, 246), Blue = Color.FromArgb(0, 93, 191);
        internal Button? Cancel { get; }

        internal OpeningView(Action? close)
        {
            Dock = DockStyle.Fill;
            DoubleBuffered = true;
            AccessibleName = LoadingName;
            AccessibleRole = AccessibleRole.Grouping;
            pulse.Tick += (_, _) => Invalidate();
            if (close is null) return; // The receiver keeps its own Cancel button above a placed window.
            Cancel = new Button
            {
                Text = "取消", AccessibleName = "取消打开展台", AccessibleDescription = LoadingName,
                Font = new Font("Microsoft YaHei UI", 11), FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false,
            };
            Cancel.Click += (_, _) => close();
            Controls.Add(Cancel);
        }

        internal void ApplyPalette()
        {
            if (Disposing || IsDisposed) return;
            var contrast = SystemInformation.HighContrast;
            if (Cancel is { } button)
            {
                button.BackColor = contrast ? SystemColors.Window : Color.FromArgb(243, 250, 255);
                button.ForeColor = contrast ? SystemColors.WindowText : Color.FromArgb(25, 60, 89);
                button.FlatAppearance.BorderColor = contrast ? SystemColors.WindowText : Color.FromArgb(169, 203, 231);
                button.FlatAppearance.MouseOverBackColor = contrast ? SystemColors.Window : Color.FromArgb(227, 241, 252);
            }
            pulse.Enabled = IsHandleCreated && Visible && !contrast && SystemInformation.UIEffectsEnabled &&
                ReadAnimationPreference(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, out var enabled, 0) && enabled != 0;
            Invalidate();
        }

        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); ApplyPalette(); }
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); ApplyPalette(); }

        protected override void OnResize(EventArgs eventArgs)
        {
            base.OnResize(eventArgs);
            if (Cancel is { } button)
            {
                var width = LogicalToDeviceUnits(84);
                button.SetBounds((Width - width) / 2, Height / 2 + LogicalToDeviceUnits(22),
                    width, LogicalToDeviceUnits(44));
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width == 0 || Height == 0) return;
            var graphics = e.Graphics;
            var contrast = SystemInformation.HighContrast;
            using var backdrop = new LinearGradientBrush(ClientRectangle, IceTop, IceBottom, 45);
            graphics.FillRectangle(contrast ? SystemBrushes.Window : backdrop, ClientRectangle);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TranslateTransform(Width / 2f, Height / 2f - LogicalToDeviceUnits(32));
            graphics.ScaleTransform(DeviceDpi / 96f, DeviceDpi / 96f);

            using var badge = RoundedRectangle(new RectangleF(-26, -26, 52, 52), 17);
            using var fill = new LinearGradientBrush(new Rectangle(-26, -26, 52, 52), Color.White,
                Color.FromArgb(175, 215, 248), 48);
            using var edge = new Pen(contrast ? SystemColors.WindowText : Color.FromArgb(245, 252, 255));
            graphics.FillPath(contrast ? SystemBrushes.Window : fill, badge);
            graphics.DrawPath(edge, badge);

            using var ink = new Pen(contrast ? SystemColors.WindowText : Blue, 1.8f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            using var camera = RoundedRectangle(new RectangleF(-10, -6, 14, 12), 3);
            graphics.DrawPath(ink, camera);
            graphics.DrawLines(ink, [new PointF(4, -2), new PointF(10, -6), new PointF(10, 6), new PointF(4, 2)]);

            using var rail = new Pen(contrast ? SystemColors.WindowText : Color.FromArgb(188, 217, 240), 2)
            { StartCap = LineCap.Round, EndCap = LineCap.Round };
            graphics.DrawLine(rail, -22, 38, 22, 38);
            var position = pulse.Enabled ? -22f + 29f * (float)(.5 - .5 * Math.Cos(Environment.TickCount64 % 1500 * Math.Tau / 1500)) : -8f;
            graphics.DrawLine(ink, position, 38, position + 15, 38);
        }

        private static GraphicsPath RoundedRectangle(RectangleF bounds, float radius)
        {
            var diameter = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) pulse.Dispose();
            base.Dispose(disposing);
        }

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReadAnimationPreference(uint action, uint parameter, out int value, uint flags);
    }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
