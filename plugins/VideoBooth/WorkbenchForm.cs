using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;
using ICeClass.VideoBooth.Transport;
using ICeClass.WebViews;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ICeClass.VideoBooth;

internal sealed class BoothBrowserRecovery
{
    private readonly Queue<long> _attempts = new();
    internal enum Decision { Ignore, Reload, Exit }
    internal Decision OnFailure(CoreWebView2ProcessFailedKind kind, long now)
    {
        if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited) return Decision.Exit;
        if (kind is not (CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive))
            return Decision.Ignore;
        while (_attempts.TryPeek(out var time) && now - time >= 60_000) _attempts.Dequeue();
        if (_attempts.Count >= 2) return Decision.Exit;
        _attempts.Enqueue(now);
        return Decision.Reload;
    }
}

internal sealed class WorkbenchForm : Form, IMessageFilter
{
    private const int WmNcCalcSize = 0x83, WmNcHitTest = 0x84, WmNcLeftButtonDown = 0xa1, WmLeftButtonDown = 0x201,
        WmParentNotify = 0x210, WmSizing = 0x214, WmCaptureChanged = 0x215, WmEnterSizeMove = 0x231, WmExitSizeMove = 0x232;
    private const int HtClient = 1, HtCaption = 2, HtLeft = 10, HtBottomRight = 17;
    private const int LeftMouseButton = 1, RightMouseButton = 2;
    private const int WsThickFrame = 0x00040000, ResizeBottomRight = 8, InputMouse = 2, InputTouch = 4, InputPen = 8;
    private const int WmPointerUpdate = 0x245, WmPointerDown = 0x246, WmPointerUp = 0x247, WmPointerCaptureChanged = 0x24c;
    private const long PointerMessagePrimary = 0x20000000;
    private const int DwmWindowCornerPreference = 33, DwmBorderColor = 34;
    private const int DwmDoNotRound = 1, DwmColorNone = unchecked((int)0xfffffffe);
    private readonly string dataDirectory;
    private readonly string? browserFolder;
    private readonly Task<BoothServer> serverStartup;
    private readonly IceClassPipeClient? client;
    private readonly bool hostCamera;
    private readonly bool prepareFloat;
    private readonly BoothHostSettings? host;
    private readonly CancellationTokenSource lifetime = new();
    private readonly HashSet<string> requests = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly OpeningView? loading;
    private FloatingGesture? floatingGesture;
    private PointerContact? pointerContact;
    private bool pointerUpdateQueued;
    private Rectangle? nativeOrigin;
    private Rectangle? resizeArea;
    private MouseGesture? queuedMouseGesture, captureRetry, sizingGesture;
    private PicturePlacement? referencePicture;
    private SavedPlacement? preReviewRestore, normalFloatBounds;
    private PendingActivation? pendingActivation;
    private double pictureAspect, nativeAspect;
    private int placementEpoch, nativeGestureEpoch;
    private bool refitAfterResize, nativeGestureFromStage;
    private bool nativeGestureRunning, sourcePanelOpen, reviewStageOpen;
    private bool pageLoaded;
    private bool? pendingReviewStageSync;
    private bool closing, closingAllowed, preparingPhone, initializing;
    private Task phoneSummaryWrite = Task.CompletedTask;
    private BoothServer Server => serverStartup.Result; // Used only after startup completes.
    private string DesktopUrl => Server.DesktopUrl + (client is not null ? "&managed=1" : "");
    internal WebView2 Browser { get; } = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(231, 244, 252) };
    internal Task Initialized => initialized.Task;

    internal WorkbenchForm(BoothServer server, IceClassPipeClient? client = null, Rectangle? floatingBounds = null, bool hostCamera = false)
        : this(server.DataDirectory, Task.FromResult(server), client, floatingBounds, hostCamera) { }

    internal WorkbenchForm(string dataDirectory, Task<BoothServer> serverStartup, IceClassPipeClient? client,
        Rectangle? floatingBounds, bool hostCamera, bool prepareFloat = false, string? browserFolder = null, BoothHostSettings? host = null)
    {
        this.dataDirectory = dataDirectory;
        this.browserFolder = browserFolder;
        this.serverStartup = serverStartup;
        this.client = client;
        this.hostCamera = hostCamera;
        this.prepareFloat = prepareFloat;
        this.host = host;
        Text = "视频展台";
        using var iconStream = typeof(WorkbenchForm).Assembly.GetManifestResourceStream("ICeClass.VideoBooth.Assets.app.ico");
        if (iconStream is not null) Icon = new Icon(iconStream);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(580, 440);
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        Controls.Add(Browser);
        if (floatingBounds is { } target)
        {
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
        FormClosed += (_, _) =>
        {
            Application.RemoveMessageFilter(this);
            lifetime.Cancel();
        };
        _ = Handle;
        PositionBooth(floatingBounds);
        if (client is not null && floatingBounds.HasValue) TopMost = false;
        if (client is not null)
            _ = client.Run(DispatchCommand, RequestClose);
    }

    internal void RequestClose()
    {
        try { if (IsHandleCreated && !IsDisposed) BeginInvoke(Close); }
        catch (InvalidOperationException) { /* The window already finished closing. */ }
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
    protected override bool ShowWithoutActivation => client is not null && !initialized.Task.IsCompletedSuccessfully;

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
            if (browserFolder is not null && host is null)
            {
                // WebView2's loader applies these overrides even when CreateAsync specifies a folder.
                Environment.SetEnvironmentVariable(ClassroomWebViewBrowser.FolderVariable, browserFolder);
                Environment.SetEnvironmentVariable(ClassroomWebViewBrowser.ProfileVariable, profile);
            }
            var options = host is null ? CreateBrowserOptions(AppContext.BaseDirectory, HttpClient.DefaultProxy)
                : CreateBrowserOptions(host.OnlineService is { } online && ConnectionChoice.UsesLoopbackProxy(new Uri(online.Url), HttpClient.DefaultProxy));
            var environment = await CoreWebView2Environment.CreateAsync(runtime, profile, options).WaitAsync(lifetime.Token);
            if (!ClassroomWebViewBrowser.IsSuitableVersion(environment.BrowserVersionString) || (browserFolder is not null || host is not null) &&
                !string.Equals(environment.UserDataFolder, profile, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("无法使用展台所需的 WebView2 运行组件或资料目录。");
            var controllerOptions = environment.CreateCoreWebView2ControllerOptions();
            try
            {
                controllerOptions.AllowHostInputProcessing = true;
                Application.AddMessageFilter(this);
            }
            catch (Exception error) when (error is NotImplementedException or InvalidCastException ||
                error is COMException { HResult: unchecked((int)0x80004002) })
            {
                // Older Evergreen runtimes can still use the DOM pointer deltas.
            }
            await Browser.EnsureCoreWebView2Async(environment, controllerOptions).WaitAsync(lifetime.Token);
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
            core.NavigationStarting += (_, e) =>
            {
                if (!IsTrustedDesktop(e.Uri)) { e.Cancel = true; return; }
                if (pageLoaded) ResetPagePlacement();
                pageLoaded = false;
            };
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            var recovery = new BoothBrowserRecovery();
            core.ProcessFailed += (_, e) =>
            {
                if (closing) return;
                var decision = recovery.OnFailure(e.ProcessFailedKind, Environment.TickCount64);
                System.Diagnostics.Trace.TraceWarning("VideoBooth: {0} {1}", e.ProcessFailedKind, decision);
                if (decision == BoothBrowserRecovery.Decision.Exit) Close();
                else if (decision == BoothBrowserRecovery.Decision.Reload)
                {
                    try
                    {
                        pageLoaded = false;
                        ResetPagePlacement();
                        if (client is not null) _ = client.Send("page_reset", new { });
                        core.Reload();
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { Close(); }
                }
            };
            core.WebMessageReceived += OnWebMessage;
            // Older builds persisted an incorrect camera denial. Reset only this booth's
            // camera origin so the request reaches the application policy again.
            await core.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Camera,
                new Uri(DesktopUrl).GetLeftPart(UriPartial.Authority), CoreWebView2PermissionState.Default);
            if (closing) return;
            var managed = client is not null ? "true" : "false";
            await core.AddScriptToExecuteOnDocumentCreatedAsync("window.nativeBooth = Object.freeze({managed:" + managed
                + ",cameraHandoff:" + managed + ",hostCamera:" + (hostCamera ? "true" : "false")
                + "});");
            var navigation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.NavigationCompleted += (_, e) => navigation.TrySetResult(e.IsSuccess);
            core.Navigate(DesktopUrl);
            if (!await navigation.Task.WaitAsync(TimeSpan.FromSeconds(20), lifetime.Token)) throw new InvalidOperationException("展台页面未能加载。");
            await pageReady.Task.WaitAsync(TimeSpan.FromSeconds(10), lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            if (await core.ExecuteScriptAsync("window.booth?.ready === true && ['freezeFrame','resumeReview','setReviewState','setReviewStage','stop','setNativeStatus','releaseLocalCamera','cameraAccess','cameraDevices','restoreCameraPreference','focusStart'].every(name=>typeof window.booth[name]==='function') && Array.from(document.styleSheets).some(sheet=>sheet.href?.endsWith('/assets/styles.css') && sheet.cssRules.length>0)") != "true")
                throw new InvalidOperationException("展台页面尚未准备完成。");
            lifetime.Token.ThrowIfCancellationRequested();
            loading?.Hide();
            CancelButton = null;
            Browser.Show();
            TopMost = true;
            initialized.TrySetResult();
            if (!prepareFloat && client is not null) Activate();
            if (ContainsFocus)
            {
                Browser.Focus();
                await InvokePage("focusStart");
            }
            if (client is not null)
            {
                await client.Send("ready", new { });
                if (hostCamera && !prepareFloat && !closing) await InvokePage("restoreCameraPreference");
            }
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
            Program.WriteStartupError(dataDirectory, error, host is not null);
            await ReportStatus(Program.StartupFailure(error, host is not null));
            Close();
        }
    }

    internal bool IsTrustedDesktop(string url) => serverStartup.IsCompletedSuccessfully && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.GetLeftPart(UriPartial.Path) == new Uri(DesktopUrl).GetLeftPart(UriPartial.Path)
        && uri.Query == new Uri(DesktopUrl).Query && uri.UserInfo.Length == 0;

    internal static CoreWebView2EnvironmentOptions CreateBrowserOptions(string directory, IWebProxy proxy) =>
        CreateBrowserOptions(ConnectionChoice.OnlineServiceUsesLoopbackProxy(directory, proxy));

    private static CoreWebView2EnvironmentOptions CreateBrowserOptions(bool useDirectConnection)
    {
        // Both the local host offer and a phone on the same network need numeric ICE candidates.
        var arguments = "--disable-features=WebRtcHideLocalIpsWithMdns --autoplay-policy=no-user-gesture-required";
        if (useDirectConnection) arguments += " --no-proxy-server";
        return new CoreWebView2EnvironmentOptions(arguments);
    }

    internal bool IsCameraPermissionAllowed(string origin, CoreWebView2PermissionKind kind) => !closing && !hostCamera
        && kind == CoreWebView2PermissionKind.Camera
        && Browser.Source is { } source && IsTrustedDesktop(source.AbsoluteUri)
        // PermissionRequested.Uri contains an origin, not the full desktop path/query.
        && Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0
        && uri.GetLeftPart(UriPartial.Authority) == new Uri(DesktopUrl).GetLeftPart(UriPartial.Authority);

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsTrustedDesktop(e.Source)) return;
        try
        {
            var raw = e.WebMessageAsJson;
            if (raw.Length > 32 * 1024) return;
            using var json = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 16 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeValue) || typeValue.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return;
            var type = typeValue.GetString();
            if (type == "report_status") { await ReportStatus(payload); return; }
            if (closing) return;
            switch (type)
            {
                case "ready":
                    pageLoaded = true;
                    pageReady.TrySetResult();
                    if (pendingReviewStageSync is { } pendingStage) _ = SyncReviewStage(pendingStage);
                    else if (reviewStageOpen)
                    {
                        InvalidateActiveGestures();
                        reviewStageOpen = false;
                        RefitWindow();
                    }
                    break;
                case "lesson_audio_state":
                    if (client is not null)
                    {
                        _ = LessonAudioState.Parse(payload);
                        await client.Send(type, payload);
                    }
                    break;
                case "lesson_audio_pcm":
                    if (client is not null)
                    {
                        _ = LessonAudioPcm.Parse(payload);
                        if (sendingLessonAudio >= 12)
                        {
                            await InvokePage("audioStatus", new { epoch = payload.GetProperty("epoch"), state = "partial", message = "收音繁忙，部分讲解未送达" });
                            break;
                        }
                        sendingLessonAudio++;
                        try { await client.Send(type, payload); }
                        finally { sendingLessonAudio--; }
                    }
                    break;
                case "frame_held": case "frame_released": case "remote_selection": case "phone_question_share": case "ppt_authorize":
                case "review_requested": case "resume_requested": case "review_invalidated": case "question_requested": case "compare_review_requested":
                    var values = ProtocolValidation.EventPayload(type, payload);
                    if (client is not null)
                    {
                        if (type is "review_requested" or "question_requested" or "compare_review_requested" or "ppt_authorize") client.AllowHostForeground();
                        await client.Send(type, values);
                    }
                    break;
                case "open_workshop":
                    var workshop = ProtocolValidation.EventPayload(type, payload);
                    if (client is not null)
                    {
                        client.AllowHostForeground();
                        WindowState = FormWindowState.Minimized;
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
                case "camera_stats":
                    var captureId = payload.GetProperty("id").GetString();
                    var sampleId = payload.GetProperty("sampleId").GetString();
                    if (hostCamera && client is not null && Guid.TryParseExact(captureId, "N", out _) && Guid.TryParseExact(sampleId, "N", out _))
                        await client.Send(type, new { id = captureId, sampleId });
                    break;
                case "window":
                    if (!payload.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String) return;
                    switch (action.GetString())
                    {
                        case "minimize": WindowState = FormWindowState.Minimized; break;
                        case "close": Close(); break;
                        case "source_panel":
                            if (payload.TryGetProperty("open", out var open) &&
                                open.ValueKind is JsonValueKind.True or JsonValueKind.False && sourcePanelOpen != open.GetBoolean())
                            {
                                InvalidateActiveGestures();
                                sourcePanelOpen = open.GetBoolean();
                                RefitWindow();
                            }
                            break;
                        case "review_stage":
                            if (payload.TryGetProperty("open", out var stageOpen) &&
                                stageOpen.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            {
                                var next = stageOpen.GetBoolean();
                                pendingReviewStageSync = null;
                                if (reviewStageOpen != next)
                                {
                                    if (next && pendingActivation is null) preReviewRestore ??= CapturePreReviewPlacement();
                                    InvalidateActiveGestures();
                                    reviewStageOpen = next;
                                    RefitWindow();
                                }
                            }
                            break;
                        case "picture_aspect":
                            if (payload.TryGetProperty("ratio", out var ratio) && ratio.ValueKind == JsonValueKind.Number &&
                                ratio.TryGetDouble(out var value) && (value == 0 || value is >= 1d / 16 and <= 16) &&
                                pictureAspect != value)
                            {
                                pictureAspect = value;
                                if (value == 0) referencePicture = null;
                                if (!sourcePanelOpen && !reviewStageOpen) RefitWindow();
                            }
                            break;
                        case "drag": QueueNativeGesture(new MouseGesture(HtCaption, Cursor.Position)); break;
                        case "resize_mouse":
                            if (payload.TryGetProperty("hit", out var edge) && edge.ValueKind == JsonValueKind.Number &&
                                edge.TryGetInt32(out var hit) && hit is >= HtLeft and <= HtBottomRight)
                                QueueNativeGesture(new MouseGesture(hit, Cursor.Position));
                            break;
                        case "resize": ResizeFloating(payload); break;
                        case "move": MoveFloating(payload); break;
                    }
                    break;
                case "prepare_phone": await PreparePhone(); break;
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or InvalidDataException or KeyNotFoundException or IOException or OperationCanceledException or ArgumentException or CryptographicException)
        { if (!closing) await ReportStatus(error.Message); }
    }

    private int sendingLessonAudio;

    private async Task PreparePhone()
    {
        if (preparingPhone) return;
        preparingPhone = true;
        var onlineOnly = Server.OnlineServiceConfigured;
        const string onlineError = "手机连接准备失败：当前电脑无法连接在线展台服务。请检查网络后点重试。本地 USB 摄像头仍可使用。";
        try
        {
            await ReportStatus("正在准备手机连接…");
            if (onlineOnly)
            {
                var online = Server.ReadOnlineService();
                if (online is null || !await Server.ProbeOnline(online.Url, lifetime.Token))
                {
                    await ReportStatus(onlineError);
                    return;
                }
                await Server.Configure(new ConnectionSettings(RelayUrl: online.Url), newPair: Server.RelayUrl is not null,
                    persist: false, cancellation: lifetime.Token);
                await ReportStatus("手机连接已准备，请扫码。", phoneConfiguration: true);
                return;
            }
            lifetime.Token.ThrowIfCancellationRequested();
            await Server.RefreshNetworks(lifetime.Token);
            await Server.Configure(new ConnectionSettings(Server.Address, IceServers: Server.Registration.IceServers),
                newPair: true, persist: false, cancellation: lifetime.Token);
            if (host is null && !Server.UsesPublicPhone && Server.PhonePreparation is null &&
                ManagedPreparation.ReadSettings(AppContext.BaseDirectory) is { CameraDomain: not null } settings)
                await Server.EnablePhonePreparation(settings, cancellation: lifetime.Token);
            if (Server.Address == "127.0.0.1")
                throw new InvalidOperationException("请检查电脑网络连接后重试，或让手机与电脑连接同一 Wi-Fi。");
            await ReportStatus("手机连接已准备，请让手机与电脑连接同一 Wi-Fi 后扫码。", phoneConfiguration: true);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (InvalidOperationException error) when (error.Message.StartsWith("请先更新学校服务", StringComparison.Ordinal))
        { await ReportStatus("手机连接准备失败：" + error.Message); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        { await ReportStatus(onlineOnly ? onlineError : "手机连接准备失败：请检查电脑网络连接后重试，或让手机与电脑连接同一 Wi-Fi。"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or ArgumentException or CryptographicException)
        { await ReportStatus(onlineOnly ? onlineError : "手机连接准备失败：" + error.Message); }
        finally { preparingPhone = false; }
    }

    private async Task ReportStatus(string message, bool phoneConfiguration = false)
    {
        if (client is not null && !client.Disconnected.IsCancellationRequested)
            try { await client.Send("state", Program.StatusPayload(message)); } catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { Close(); }
        if (Browser.CoreWebView2 is not null && !closing)
            try
            {
                var configuration = phoneConfiguration ? "," + JsonSerializer.Serialize(Server.Configuration(), new JsonSerializerOptions(JsonSerializerDefaults.Web)) : "";
                await Browser.CoreWebView2.ExecuteScriptAsync("window.booth?.setNativeStatus(" + JsonSerializer.Serialize(message) + configuration + ")");
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or COMException) { }
    }

    private Task ReportStatus(JsonElement payload)
    {
        if (client is not null && ProtocolValidation.PhoneSummary(payload) is { } phoneSummary)
            phoneSummaryWrite = SendPhoneSummary(phoneSummaryWrite, client, phoneSummary);
        return phoneSummaryWrite;
    }

    private static async Task SendPhoneSummary(Task previous, IceClassPipeClient client, string phoneSummary)
    {
        await previous;
        if (client.Disconnected.IsCancellationRequested) return;
        try { await client.Send("state", new { phoneSummary }); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    internal readonly record struct MonitorArea(string DeviceName, Rectangle Bounds, Rectangle WorkingArea);
    internal readonly record struct SavedPlacement(Rectangle Bounds, string DeviceName, int Dpi);
    private readonly record struct PendingActivation(Rectangle? Selection);

    private void ResetPagePlacement()
    {
        InvalidateActiveGestures();
        pendingReviewStageSync = null;
        sourcePanelOpen = reviewStageOpen = false;
        pictureAspect = 0;
        referencePicture = null;
        RefitWindow();
    }

    private void InvalidateActiveGestures()
    {
        placementEpoch++;
        queuedMouseGesture = null;
        captureRetry = null;
        floatingGesture = null;
    }

    private SavedPlacement CaptureNormalPlacement(Rectangle bounds) =>
        new(bounds, Screen.FromRectangle(bounds).DeviceName, DeviceDpi);

    private SavedPlacement CapturePreReviewPlacement()
    {
        if (referencePicture is { } reference)
        {
            var screen = Screen.FromPoint(new Point((int)Math.Round(reference.Center.X), (int)Math.Round(reference.Center.Y)));
            return new(reference.Fit(screen.Bounds, LiveMinimum, reference.Aspect, DeviceDpi), screen.DeviceName, DeviceDpi);
        }
        if (normalFloatBounds is { } saved) return saved;
        return CaptureNormalPlacement(Bounds);
    }

    internal static MonitorArea ResolveMonitor(SavedPlacement saved, IReadOnlyList<MonitorArea> monitors, MonitorArea fallback)
    {
        foreach (var monitor in monitors)
            if (string.Equals(monitor.DeviceName, saved.DeviceName, StringComparison.OrdinalIgnoreCase))
                return monitor;
        MonitorArea? best = null;
        long bestArea = 0;
        foreach (var monitor in monitors)
        {
            var overlap = Rectangle.Intersect(monitor.Bounds, saved.Bounds);
            var area = overlap.IsEmpty ? 0L : (long)overlap.Width * overlap.Height;
            if (area > bestArea) { bestArea = area; best = monitor; }
        }
        return best ?? fallback;
    }

    internal static Rectangle RestorePlacementBounds(SavedPlacement saved, PicturePlacement? reference, double activeAspect,
        MonitorArea target, Size liveMinimum, Size idleMinimum, int targetDpi)
    {
        if (activeAspect > 0)
        {
            if (reference is { } pic) return pic.Fit(target.Bounds, liveMinimum, activeAspect, targetDpi);
            var scale = saved.Dpi > 0 && saved.Dpi != targetDpi ? targetDpi / (double)saved.Dpi : 1d;
            var size = AspectSize(saved.Bounds.Width * scale, target.Bounds, liveMinimum, activeAspect);
            var anchor = CenterOf(saved.Bounds);
            return FitToArea(new Rectangle((int)Math.Round(anchor.X - size.Width / 2d),
                (int)Math.Round(anchor.Y - size.Height / 2d), size.Width, size.Height), target.Bounds);
        }
        var ratio = saved.Dpi > 0 && saved.Dpi != targetDpi ? targetDpi / (double)saved.Dpi : 1d;
        var width = Math.Max(idleMinimum.Width, (int)Math.Round(saved.Bounds.Width * ratio));
        var height = Math.Max(idleMinimum.Height, (int)Math.Round(saved.Bounds.Height * ratio));
        var center = CenterOf(saved.Bounds);
        var bounds = new Rectangle((int)Math.Round(center.X - width / 2d), (int)Math.Round(center.Y - height / 2d), width, height);
        return FitToArea(bounds, target.WorkingArea);
    }

    private bool PositionBooth(Rectangle? selection)
    {
        var wasReviewStage = reviewStageOpen;
        InvalidateActiveGestures();
        referencePicture = null;
        preReviewRestore = null;
        normalFloatBounds = null;
        reviewStageOpen = false;
        pendingReviewStageSync = null;
        // Windows may still apply the old move/size rectangle after an activation.
        // Apply only the last selection once the native loop has actually returned.
        pendingActivation = new(selection);
        refitAfterResize = false;
        WindowState = FormWindowState.Normal;
        RefitWindow();
        TopMost = true;
        return wasReviewStage;
    }

    private void ApplyActivation(Rectangle? selection)
    {
        var screen = selection is { } target ? Screen.FromRectangle(target) : Screen.FromHandle(Handle);
        var area = selection.HasValue ? screen.Bounds : screen.WorkingArea;
        MinimumSize = Size.Empty;
        if (screen.DeviceName != Screen.FromHandle(Handle).DeviceName)
            Bounds = new Rectangle(screen.Bounds.Location, new Size(1, 1));
        var size = SizeWithin(LogicalSize(580, 440), area);
        var bounds = selection ?? new Rectangle(area.Left + (area.Width - size.Width) / 2,
            area.Top + (area.Height - size.Height) / 2, size.Width, size.Height);
        // A new review/source panel may have opened while the last selection was queued.
        if (reviewStageOpen || sourcePanelOpen) preReviewRestore = new(bounds, screen.DeviceName, DeviceDpi);
        ApplyPictureBounds(bounds, area);
    }

    private async Task SyncReviewStage(bool open)
    {
        pendingReviewStageSync = open;
        if (Browser.CoreWebView2 is null || closing || !pageLoaded ||
            Browser.Source is not { } source || !IsTrustedDesktop(source.AbsoluteUri)) return;
        try
        {
            var result = await Browser.CoreWebView2.ExecuteScriptAsync(
                "(typeof window.booth?.setReviewStage==='function'?(window.booth.setReviewStage(" + (open ? "true" : "false") + "),'ok'):'missing')");
            if (result == "\"ok\"" && pendingReviewStageSync == open)
                pendingReviewStageSync = null;
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or COMException) { }
    }

    private double ActiveAspect => sourcePanelOpen || reviewStageOpen ? 0 : pictureAspect;

    private void RefitWindow()
    {
        if (WindowState != FormWindowState.Normal || nativeGestureRunning || nativeOrigin.HasValue || floatingGesture.HasValue)
        {
            refitAfterResize = true;
            return;
        }

        refitAfterResize = false;
        if (pendingActivation is { } activation)
        {
            pendingActivation = null;
            ApplyActivation(activation.Selection);
            return;
        }
        ApplyPictureBounds(Bounds, Screen.FromHandle(Handle).Bounds);
    }

    internal static Rectangle ReviewStageBounds(Rectangle area, int dpi)
    {
        var scale = dpi / 96d;
        var margin = (int)Math.Round(24 * scale);
        var maxWidth = Math.Max(1, area.Width - margin * 2);
        var maxHeight = Math.Max(1, area.Height - margin * 2);
        var minWidth = Math.Min(maxWidth, (int)Math.Round(960 * scale));
        var minHeight = Math.Min(maxHeight, (int)Math.Round(580 * scale));
        var width = Math.Clamp((int)Math.Round(area.Width * 0.86), minWidth, Math.Max(minWidth, maxWidth));
        var height = Math.Clamp((int)Math.Round(area.Height * 0.84), minHeight, Math.Max(minHeight, maxHeight));
        return FitToArea(new Rectangle(area.Left + (area.Width - width) / 2, area.Top + (area.Height - height) / 2, width, height), area);
    }

    private void ApplyPictureBounds(Rectangle bounds, Rectangle area)
    {
        if (reviewStageOpen)
        {
            var work = Screen.FromHandle(Handle).WorkingArea;
            MinimumSize = MinimumFor(work);
            Bounds = ReviewStageBounds(work, DeviceDpi);
            return;
        }
        var restored = preReviewRestore;
        if (!sourcePanelOpen) preReviewRestore = null;
        var picture = ActiveAspect;
        if (restored is { } saved)
        {
            var currentScreen = Screen.FromHandle(Handle);
            var monitors = Screen.AllScreens.Select(s => new MonitorArea(s.DeviceName, s.Bounds, s.WorkingArea)).ToArray();
            var target = ResolveMonitor(saved, monitors, new MonitorArea(currentScreen.DeviceName, currentScreen.Bounds, currentScreen.WorkingArea));
            if (!string.Equals(target.DeviceName, currentScreen.DeviceName, StringComparison.OrdinalIgnoreCase))
                Bounds = new Rectangle(target.Bounds.Location, new Size(1, 1));
            var targetMin = MinimumFor(target.WorkingArea);
            MinimumSize = picture > 0 ? Size.Empty : targetMin;
            Bounds = RestorePlacementBounds(saved, referencePicture, picture, target, LiveMinimum, targetMin, DeviceDpi);
            if (picture > 0 && referencePicture is null) referencePicture = new PicturePlacement(Bounds, picture, DeviceDpi);
            if (!sourcePanelOpen) normalFloatBounds = CaptureNormalPlacement(Bounds);
            return;
        }
        var minimum = MinimumFor(area);
        if (picture > 0)
        {
            MinimumSize = Size.Empty;
            if (referencePicture is { } reference)
            {
                Bounds = reference.Fit(area, LiveMinimum, picture, DeviceDpi);
            }
            else
            {
                bounds = FitToArea(bounds, area);
                var size = AspectSize(bounds.Width, bounds, LiveMinimum, picture);
                Bounds = new Rectangle(bounds.X + (bounds.Width - size.Width) / 2,
                    bounds.Y + (bounds.Height - size.Height) / 2, size.Width, size.Height);
                referencePicture = new PicturePlacement(Bounds, picture, DeviceDpi);
            }
            normalFloatBounds = CaptureNormalPlacement(Bounds);
        }
        else
        {
            var normal = new Size(Math.Max(bounds.Width, minimum.Width), Math.Max(bounds.Height, minimum.Height));
            Bounds = FitToArea(new Rectangle(bounds.X + (bounds.Width - normal.Width) / 2,
                bounds.Y + (bounds.Height - normal.Height) / 2, normal.Width, normal.Height), area);
            MinimumSize = minimum;
            if (!sourcePanelOpen) normalFloatBounds = CaptureNormalPlacement(Bounds);
        }
    }

    internal readonly record struct PicturePlacement(Size Size, PointF Center, double Aspect, int Dpi)
    {
        internal PicturePlacement(Rectangle bounds, double aspect, int dpi)
            : this(bounds.Size, CenterOf(bounds), aspect, dpi) { }

        internal Rectangle Fit(Rectangle area, Size minimum, double aspect, int dpi)
        {
            var dpiScale = Dpi > 0 && dpi != Dpi ? dpi / (double)Dpi : 1d;
            var referenceArea = (double)Size.Width * Size.Height * dpiScale * dpiScale;
            // Keep both rounded dimensions when returning to the original aspect and DPI.
            var size = aspect == Aspect && dpi == Dpi && Size.Width <= area.Width && Size.Height <= area.Height
                ? Size : AspectSize(Math.Sqrt(referenceArea * aspect), area, minimum, aspect);
            return FitToArea(new Rectangle((int)Math.Round(Center.X - size.Width / 2d),
                (int)Math.Round(Center.Y - size.Height / 2d), size.Width, size.Height), area);
        }
    }

    private static PointF CenterOf(Rectangle bounds) => new(bounds.X + bounds.Width / 2f, bounds.Y + bounds.Height / 2f);

    private void CommitPlacement(Rectangle origin, bool resize, double aspect)
    {
        if (reviewStageOpen || sourcePanelOpen) return;
        if (aspect > 0 && referencePicture is { } reference)
        {
            if (resize && Bounds.Size != origin.Size)
                referencePicture = new PicturePlacement(Bounds, aspect, DeviceDpi);
            else if (Bounds.Location != origin.Location)
                referencePicture = reference with { Center = CenterOf(Bounds) };
        }
        normalFloatBounds = CaptureNormalPlacement(Bounds);
    }

    private readonly record struct FloatingGesture(bool Resize, Rectangle Origin, Rectangle Area, double Scale,
        double Aspect, int? PointerId, int Epoch, bool FromReviewStage);
    private readonly record struct PointerContact(int Id, Point Origin, Point Position, bool Released);
    private readonly record struct MouseGesture(int Hit, Point Press, bool CanRetry = true, Rectangle? StartBounds = null, int Epoch = 0);

    private void QueueNativeGesture(MouseGesture gesture)
    {
        if (queuedMouseGesture.HasValue || floatingGesture.HasValue || closing || !IsHandleCreated || !PrimaryMouseDown()) return;
        if (nativeGestureRunning && gesture.CanRetry) return; // An edge press may also arrive from the page.
        queuedMouseGesture = gesture with { Epoch = placementEpoch };
        // Leave the child input dispatch before entering the modal move/size loop.
        if (!nativeGestureRunning) BeginInvoke(RunNativeGesture);
    }

    private void RunNativeGesture()
    {
        if (queuedMouseGesture is not { } gesture) return;
        queuedMouseGesture = null;
        if (gesture.Epoch != placementEpoch) return;
        nativeGestureRunning = true;
        try { BeginNativeGesture(gesture); }
        finally
        {
            nativeGestureRunning = false;
            if (refitAfterResize) RefitWindow();
            if (queuedMouseGesture.HasValue) BeginInvoke(RunNativeGesture);
        }
    }

    private void BeginNativeGesture(MouseGesture gesture)
    {
        if (closing || gesture.Epoch != placementEpoch || !IsHandleCreated || !Visible || WindowState != FormWindowState.Normal || !PrimaryMouseDown()) return;
        if (GetForegroundWindow() != Handle) Activate();
        if (GetForegroundWindow() != Handle || !PrimaryMouseDown() || gesture.Epoch != placementEpoch) return;
        ReleaseCapture();
        gesture = gesture with { StartBounds = gesture.StartBounds ?? Bounds };
        captureRetry = gesture.CanRetry ? gesture with { CanRetry = false } : null;
        if (gesture.Hit >= HtLeft) sizingGesture = gesture;
        var screenPoint = unchecked((gesture.Press.Y << 16) | (gesture.Press.X & 0xffff));
        try { SendMessage(Handle, WmNcLeftButtonDown, gesture.Hit, screenPoint); }
        finally { sizingGesture = null; }
        if (!PrimaryMouseDown()) captureRetry = null;
    }

    private void ResizeFloating(JsonElement payload) => ApplyFloatingGesture(payload, resize: true);
    private void MoveFloating(JsonElement payload) => ApplyFloatingGesture(payload, resize: false);

    private void ApplyFloatingGesture(JsonElement payload, bool resize)
    {
        if (!payload.TryGetProperty("phase", out var phase) || phase.ValueKind != JsonValueKind.String) return;
        var action = phase.GetString();
        var step = resize && action == "step";
        var validX = ReadResizeDelta(payload, "dx", out var dx);
        var valid = ReadResizeDelta(payload, "dy", out var dy) && validX;
        var normal = WindowState == FormWindowState.Normal;
        if (action == "start" || step)
        {
            if (!normal || !valid || nativeGestureRunning || nativeOrigin.HasValue ||
                queuedMouseGesture.HasValue || floatingGesture.HasValue) return;
            var direct = !step && payload.TryGetProperty("direct", out var input) && input.ValueKind == JsonValueKind.True;
            var physical = direct ? pointerContact : null;
            floatingGesture = new FloatingGesture(resize, Bounds, Screen.FromHandle(Handle).Bounds,
                DeviceDpi / 96d, ActiveAspect, physical?.Id, placementEpoch, reviewStageOpen || sourcePanelOpen);
            if (!step)
            {
                if (physical.HasValue) QueuePointerUpdate();
                return;
            }
        }
        if (floatingGesture is not { } gesture || gesture.Resize != resize || (!step && action is not ("move" or "end"))) return;
        if (normal && valid && gesture.Epoch == placementEpoch)
        {
            if (!gesture.PointerId.HasValue)
                ApplyGestureDelta(gesture, (int)Math.Round(dx * gesture.Scale), (int)Math.Round(dy * gesture.Scale), step);
            else if (action == "end" && pointerContact is { } contact && contact.Id == gesture.PointerId)
                ApplyContactDelta(gesture, contact);
        }
        if (step || action == "end") FinishFloatingGesture(gesture);
    }

    private void ApplyGestureDelta(FloatingGesture gesture, int x, int y, bool step = false)
    {
        var proposed = gesture.Origin;
        if (gesture.Resize)
        {
            proposed.Size += new Size(x, y);
            if (step && gesture.Aspect > 0)
            {
                if (x != 0) proposed.Height = (int)Math.Round(proposed.Width / gesture.Aspect);
                else proposed.Width = (int)Math.Round(proposed.Height * gesture.Aspect);
            }
            Bounds = ConstrainWindowResize(proposed, gesture.Area, ResizeBottomRight, gesture.Aspect);
        }
        else
        {
            proposed.Offset(x, y);
            Bounds = FitToArea(proposed, gesture.Area);
        }
    }

    private void FinishFloatingGesture(FloatingGesture gesture)
    {
        if (!gesture.FromReviewStage && gesture.Epoch == placementEpoch &&
            !reviewStageOpen && !sourcePanelOpen && WindowState == FormWindowState.Normal)
            CommitPlacement(gesture.Origin, gesture.Resize, gesture.Aspect);
        floatingGesture = null;
        if (refitAfterResize) RefitWindow();
    }

    bool IMessageFilter.PreFilterMessage(ref Message message)
    {
        if (closing || message.Msg is not (WmPointerDown or WmPointerUpdate or WmPointerUp or WmPointerCaptureChanged) ||
            !Browser.IsHandleCreated || (message.HWnd != Browser.Handle && !IsChild(Browser.Handle, message.HWnd))) return false;
        var pointer = (int)(message.WParam.ToInt64() & 0xffff);
        if (message.Msg == WmPointerDown && (message.WParam.ToInt64() & PointerMessagePrimary) != 0)
        {
            var position = UnpackPoint(message.LParam);
            pointerContact = new PointerContact(pointer, position, position, false);
        }
        else if (pointerContact is { Released: false } contact && contact.Id == pointer)
        {
            pointerContact = message.Msg == WmPointerCaptureChanged
                ? contact with { Released = true }
                : contact with { Position = UnpackPoint(message.LParam), Released = message.Msg == WmPointerUp };
            if (floatingGesture?.PointerId == pointer) QueuePointerUpdate();
        }
        // WebView still receives the pointer stream for capture, pinch and taps.
        return false;
    }

    private void QueuePointerUpdate()
    {
        if (pointerUpdateQueued) return;
        pointerUpdateQueued = true;
        // Finish dispatching the input before moving the HWND. Native coordinates stay
        // stable even when Chromium reports touch coordinates relative to the old client.
        BeginInvoke(() =>
        {
            pointerUpdateQueued = false;
            if (floatingGesture is not { PointerId: { } id } gesture || pointerContact is not { } contact || contact.Id != id) return;
            if (WindowState == FormWindowState.Normal && gesture.Epoch == placementEpoch)
                ApplyContactDelta(gesture, contact);
            if (contact.Released) FinishFloatingGesture(gesture);
        });
    }

    private void ApplyContactDelta(FloatingGesture gesture, PointerContact contact) =>
        ApplyGestureDelta(gesture, contact.Position.X - contact.Origin.X, contact.Position.Y - contact.Origin.Y);

    private Size MinimumFor(Rectangle area) => SizeWithin(LogicalSize(360, 280), area);
    private Size LiveMinimum => LogicalSize(360, 200);

    private Rectangle ConstrainWindowResize(Rectangle proposed, Rectangle area, int edge, double picture) =>
        picture > 0
            ? ConstrainPictureResize(proposed, area, LiveMinimum, edge, picture)
            : ConstrainResize(proposed, area, MinimumFor(area), edge);

    private static Size AspectSize(double proposedWidth, Rectangle area, Size minimum, double aspect, double anchorWidth = double.PositiveInfinity)
    {
        var screenWidth = Math.Min(area.Width, area.Height * aspect);
        var minWidth = Math.Min(screenWidth, Math.Max(minimum.Width, minimum.Height * aspect));
        var width = Math.Clamp(proposedWidth, minWidth, Math.Clamp(anchorWidth, minWidth, screenWidth));
        return new Size(Math.Max(1, (int)Math.Round(width)), Math.Max(1, (int)Math.Round(width / aspect)));
    }

    internal static Rectangle ConstrainPictureResize(Rectangle proposed, Rectangle area, Size minimum, int edge, double aspect)
    {
        var fromLeft = edge is 1 or 4 or 7;
        var fromTop = edge is 3 or 4 or 5;
        var horizontal = edge is 1 or 2;
        var vertical = edge is 3 or 6;
        var anchorX = fromLeft ? proposed.Right : proposed.Left;
        var anchorY = fromTop ? proposed.Bottom : proposed.Top;
        var availableWidth = vertical ? area.Width : fromLeft ? anchorX - area.Left : area.Right - anchorX;
        var availableHeight = horizontal ? area.Height : fromTop ? anchorY - area.Top : area.Bottom - anchorY;
        // Corner drags use both axes. Edge drags follow the moving edge and center the other axis.
        var width = horizontal ? proposed.Width : vertical ? proposed.Height * aspect :
            (proposed.Width * aspect + proposed.Height) * aspect / (aspect * aspect + 1);
        var size = AspectSize(width, area, minimum, aspect, Math.Min(availableWidth, availableHeight * aspect));
        var x = vertical ? proposed.X + (proposed.Width - size.Width) / 2 : fromLeft ? anchorX - size.Width : anchorX;
        var y = horizontal ? proposed.Y + (proposed.Height - size.Height) / 2 : fromTop ? anchorY - size.Height : anchorY;
        return FitToArea(new Rectangle(x, y, size.Width, size.Height), area);
    }

    internal static Rectangle ConstrainResize(Rectangle proposed, Rectangle area, Size minimum, int edge)
    {
        // WMSZ_LEFT/TOPLEFT/BOTTOMLEFT and WMSZ_TOP/TOPLEFT/TOPRIGHT.
        var fromLeft = edge is 1 or 4 or 7;
        var fromTop = edge is 3 or 4 or 5;
        var left = Math.Clamp(proposed.Left, area.Left, area.Right - minimum.Width);
        var top = Math.Clamp(proposed.Top, area.Top, area.Bottom - minimum.Height);
        var right = Math.Clamp(proposed.Right, area.Left + minimum.Width, area.Right);
        var bottom = Math.Clamp(proposed.Bottom, area.Top + minimum.Height, area.Bottom);
        if (fromLeft) left = Math.Min(left, right - minimum.Width);
        else right = Math.Max(right, left + minimum.Width);
        if (fromTop) top = Math.Min(top, bottom - minimum.Height);
        else bottom = Math.Max(bottom, top + minimum.Height);
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private static bool ReadResizeDelta(JsonElement payload, string name, out double delta)
    {
        delta = 0;
        return payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out delta) && double.IsFinite(delta) && Math.Abs(delta) <= 16384;
    }

    private static string CameraLabel(JsonElement payload) => payload.GetProperty("label").GetString() is { Length: <= 256 } label
        ? label.Trim() : throw new InvalidDataException("摄像头名称无效。");

    internal async Task ActivateWindow(JsonElement placement)
    {
        Rectangle? bounds = placement.EnumerateObject().MoveNext()
            ? StartupOptions.ValidateBounds(placement.GetProperty("x").GetInt32(), placement.GetProperty("y").GetInt32(),
                placement.GetProperty("width").GetInt32(), placement.GetProperty("height").GetInt32()) : null;
        var wasReviewStage = PositionBooth(bounds);
        Show(); Activate();
        // The first show can reset the hidden WinForms window's native Z order.
        TopMost = true;
        if (wasReviewStage) await SyncReviewStage(false);
        Browser.Focus();
        await InvokePage("focusStart");
        if (hostCamera) await InvokePage("restoreCameraPreference");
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
        if (method is not ("audioStatus" or "freezeFrame" or "resumeReview" or "setReviewState" or "stop" or "releaseLocalCamera" or "cameraAccess" or "cameraDevices" or "cameraStats" or "restoreCameraPreference" or "focusStart"))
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
                case "audio_status": await InvokePage("audioStatus", payload); break;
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
                case "camera_stats":
                    if (!hostCamera || !Guid.TryParseExact(payload.GetProperty("id").GetString(), "N", out _) ||
                        !Guid.TryParseExact(payload.GetProperty("sampleId").GetString(), "N", out _))
                        throw new InvalidDataException("展台相机诊断响应无效。");
                    await InvokePage("cameraStats", payload);
                    break;
                case "stop": await StopPageAsync("stop"); break;
                case "exit":
                    if (Browser.CoreWebView2 is not null)
                        try { await StopPageAsync("close"); } catch (InvalidOperationException) { }
                    await client.Send("ack", new { }, id); BeginInvoke(Close); return;
                default: throw new InvalidOperationException("不支持的展台命令。");
            }
            await client.Send("ack", new { }, id);
        }
        catch (Exception error)
        {
            if (client.Disconnected.IsCancellationRequested) { Close(); return; }
            try { await client.Send("error", Program.StatusPayload(error.Message), id); }
            catch (Exception failure) when (failure is IOException or OperationCanceledException or ObjectDisposedException) { Close(); }
        }
    }

    private async Task StopPageAsync(string reason)
    {
        try
        {
            // A synchronous result survives WebView disposal and reaches the host before the exit acknowledgement.
            var result = await InvokePage("stop", new { reason, returnPhoneSummary = true });
            if (result.TryGetProperty("phoneSummary", out var summary)) await ReportStatus(summary);
        }
        finally { await phoneSummaryWrite; }
    }

    private async void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (closingAllowed) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        try
        {
            lifetime.Cancel();
            if (Browser.CoreWebView2 is not null) await StopPageAsync("close").WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception) { /* Disposing WebView also releases every capture track on engine failure. */ }
        finally
        {
            closingAllowed = true;
            try { Browser.Dispose(); }
            catch (Exception error) when (error is InvalidOperationException or COMException) { }
            finally { Close(); }
        }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.Style |= WsThickFrame;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        var cornerPreference = DwmDoNotRound;
        var borderColor = DwmColorNone;
        _ = DwmSetWindowAttribute(Handle, DwmWindowCornerPreference, ref cornerPreference, sizeof(int));
        _ = DwmSetWindowAttribute(Handle, DwmBorderColor, ref borderColor, sizeof(int));
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (IsHandleCreated && !closing) BeginInvoke(RefitWindow);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (refitAfterResize && WindowState == FormWindowState.Normal && IsHandleCreated && !closing)
            RefitWindow();
    }

    protected override void WndProc(ref Message message)
    {
        // Keep the sizing style for Windows, but give its entire frame to the WebView client.
        if (message.Msg == WmNcCalcSize) { message.Result = 0; return; }
        if (message.Msg == WmParentNotify && (message.WParam.ToInt64() & 0xffff) == WmLeftButtonDown &&
            initialized.Task.IsCompletedSuccessfully && WindowState == FormWindowState.Normal && IsMouseInput())
        {
            // Windows notifies the host even when Chromium is still laying out the resized page.
            var point = UnpackPoint(message.LParam);
            var hit = ResizeHit(point);
            // An open source panel can cover the grip. In that state the page hit-tests the grip.
            if (hit == HtClient && !sourcePanelOpen && ClientRectangle.Contains(point))
            {
                var grip = LogicalSize(48, 48);
                if (point.X >= ClientSize.Width - grip.Width && point.Y >= ClientSize.Height - grip.Height)
                    hit = HtBottomRight;
            }
            if (hit != HtClient) QueueNativeGesture(new MouseGesture(hit, PointToScreen(point)));
        }
        if (message.Msg == WmCaptureChanged && captureRetry is { } gesture)
        {
            // This can arrive after the native loop has exited. The browser has now
            // processed the press, so queue one handoff outside this notification.
            if (gesture.Epoch != placementEpoch)
                captureRetry = null;
            else if (message.LParam != 0 && Browser.IsHandleCreated && IsChild(Browser.Handle, message.LParam))
            {
                captureRetry = null;
                QueueNativeGesture(gesture);
            }
            else if (!PrimaryMouseDown() || message.LParam != 0)
                captureRetry = null;
        }
        if (message.Msg == WmEnterSizeMove)
        {
            nativeOrigin = Bounds;
            nativeAspect = ActiveAspect;
            nativeGestureEpoch = placementEpoch;
            nativeGestureFromStage = reviewStageOpen || sourcePanelOpen;
        }
        if (message.Msg == WmSizing && message.LParam != 0)
        {
            if (nativeOrigin.HasValue && nativeGestureEpoch != placementEpoch)
            {
                Marshal.StructureToPtr(new NativeRect { Left = Left, Top = Top, Right = Right, Bottom = Bottom },
                    message.LParam, false);
                message.Result = 1;
                return;
            }
            var area = resizeArea ??= Screen.FromRectangle(Bounds).Bounds;
            var proposed = Marshal.PtrToStructure<NativeRect>(message.LParam);
            var edge = (int)message.WParam;
            var bounds = Rectangle.FromLTRB(proposed.Left, proposed.Top, proposed.Right, proposed.Bottom);
            var aspect = nativeOrigin.HasValue ? nativeAspect : ActiveAspect;
            if (aspect > 0 && sizingGesture is { StartBounds: { } start } sizing)
            {
                // WebView grip presses start inside the client, so keep their original cursor offset.
                var cursor = Cursor.Position;
                var dx = cursor.X - sizing.Press.X;
                var dy = cursor.Y - sizing.Press.Y;
                bounds = Rectangle.FromLTRB(
                    start.Left + (edge is 1 or 4 or 7 ? dx : 0), start.Top + (edge is 3 or 4 or 5 ? dy : 0),
                    start.Right + (edge is 2 or 5 or 8 ? dx : 0), start.Bottom + (edge is 6 or 7 or 8 ? dy : 0));
            }
            var clamped = ConstrainWindowResize(bounds, area, edge, aspect);
            Marshal.StructureToPtr(new NativeRect { Left = clamped.Left, Top = clamped.Top, Right = clamped.Right, Bottom = clamped.Bottom },
                message.LParam, false);
            message.Result = 1;
            return;
        }
        if (message.Msg == WmExitSizeMove)
        {
            if (nativeOrigin is { } origin && WindowState == FormWindowState.Normal)
            {
                var resized = resizeArea.HasValue;
                var validNormal = !nativeGestureFromStage && nativeGestureEpoch == placementEpoch && !reviewStageOpen && !sourcePanelOpen;
                if (!resized && Bounds.Location != origin.Location && validNormal)
                    Bounds = FitToArea(Bounds, Screen.FromHandle(Handle).Bounds);
                if (validNormal) CommitPlacement(origin, resized, nativeAspect);
            }
            nativeOrigin = null;
            resizeArea = null;
            nativeGestureFromStage = false;
            if (refitAfterResize && !nativeGestureRunning) RefitWindow();
        }

        base.WndProc(ref message);
        if (message.Msg != WmNcHitTest || message.Result != HtClient || WindowState != FormWindowState.Normal) return;
        message.Result = ResizeHit(PointToClient(UnpackPoint(message.LParam)));
    }

    private static Point UnpackPoint(IntPtr coordinates) => new((short)(coordinates.ToInt64() & 0xffff), (short)(coordinates.ToInt64() >> 16));

    private int ResizeHit(Point point)
    {
        if (!ClientRectangle.Contains(point)) return HtClient;
        var edge = LogicalSize(6, 6).Width;
        var left = point.X < edge; var right = point.X >= ClientSize.Width - edge;
        var top = point.Y < edge; var bottom = point.Y >= ClientSize.Height - edge;
        return top ? left ? 13 : right ? 14 : 12 : bottom ? left ? 16 : right ? HtBottomRight : 15 : left ? HtLeft : right ? 11 : HtClient;
    }

    private static bool IsMouseInput()
    {
        if (GetCurrentInputMessageSource(out var source))
        {
            if (source.DeviceType is InputTouch or InputPen) return false;
            if (source.DeviceType == InputMouse) return true;
        }
        // Promoted pen and touch mouse messages carry the same Windows signature.
        return (GetMessageExtraInfo().ToInt64() & 0xffffff00) != 0xff515700;
    }

    private static bool PrimaryMouseDown() =>
        GetAsyncKeyState(SystemInformation.MouseButtonsSwapped ? RightMouseButton : LeftMouseButton) < 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct InputMessageSource { internal int DeviceType, Origin; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }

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
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetCurrentInputMessageSource(out InputMessageSource source);
    [DllImport("user32.dll")] private static extern IntPtr GetMessageExtraInfo();
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
