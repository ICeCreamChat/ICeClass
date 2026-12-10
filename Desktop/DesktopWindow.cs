using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ICeClass.Receiver;
using ICeClass.Updates;
using Microsoft.Web.WebView2.Core;

namespace ICeClass.Desktop;

internal sealed partial class DesktopWindow : Window
{
    private readonly App _app;
    private readonly string _endpoint;
    private readonly string _initialAddress;
    private readonly bool _main;
    private readonly UpdateTrust _updateTrust;
    private readonly ReadingBrowser _browser;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TextBlock _status = DesktopStyle.Text("正在打开学校平台…", 12, muted: true);
    private readonly StackPanel _error = new() { MaxWidth = 460, Spacing = 16, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(32) };
    private readonly TextBlock _errorTitle = DesktopStyle.Text("正在准备工作台", 20, true);
    private readonly TextBlock _errorNote = DesktopStyle.Text("首次打开可能需要片刻，请稍候。", 14, muted: true);
    private readonly Button _retry = Dialogs.Button("重新连接", true);
    private readonly Button _runtime = Dialogs.Button("获取运行组件");
    private readonly Button _feedbackAction = ToolbarButton("反馈");
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, Height = 2, IsVisible = true };
    private readonly UpdateProgressView _updateProgress = new();
    private readonly Border _updatePanel;
    private UpdateProgress? _lastUpdateProgress;
    private string _updateStatus = "尚未检查桌面更新。";
    private readonly Border _toolbar;
    private readonly List<DesktopWindow> _children = [];
    private bool _initialized, _disposed, _checkingUpdate, _navigated, _needsRestart;
    private WindowState _beforeFullscreen;
    private CancellationTokenSource? _navigationTimeout;
    private ClassroomVoiceInbox? _voiceInbox;
    private SelfStudyInbox? _selfStudyInbox;
    private SelfStudyNoticeWindow? _selfStudyNotice;
    private ClassroomVoiceNoticeWindow? _voiceNotice;
    private TeacherFeedbackWindow? _feedbackWindow;
    private bool _openingFeedback;
    private readonly Stopwatch _navigationWatch = new();
    private CancellationTokenSource? _updateDownload;
    private Task? _backgroundUpdateTask;
    private DesktopUpdate? _offeredUpdate;
    private PreparedUpdate? _readyUpdate;
    private bool _automaticDownload, _pickingFile;
    private readonly HashSet<Guid> _recordingFrames = [];
    private readonly HashSet<CoreWebView2DownloadOperation> _pageDownloads = [];
    private readonly TeacherActions _teacherActions;
    private bool _teacherDocumentActive, _unifiedHeader, _refreshing;

    internal DesktopWindow(App app, string endpoint, bool main, string? address = null, UpdateTrust? updateTrust = null)
    {
        _app = app; _endpoint = endpoint; _main = main; _initialAddress = address ?? endpoint + "/";
        _updateTrust = updateTrust ?? UpdateTrust.Pinned;
        var portable = Program.Options.Portable;
        _browser = portable ? new PortableDesktopBrowser() : new ReadingBrowser();
        _browser.HandleEscapeKey = false; _browser.HandleFullscreenKey = false; _browser.IsVisible = false;
        InitializeClientDiagnostics();
        TeacherAction[] teacherActions =
        [
            new("teacher.settings.open", "打开桌面设置", false, "打开本机设置窗口，由老师自行保存。",
                _ => OpenTeacherDialogAsync(ShowSettingsAsync, "已打开桌面设置，请在窗口中保存；此回执不代表已保存。")),
            new("teacher.settings.read", "查看关闭窗口行为", false, "",
                _ => Task.FromResult(new TeacherActionResult(true, true,
                    _app.Settings.CloseToTray ? "关闭主窗口时最小化到托盘。" : "关闭主窗口时退出教师端。", "read"))),
            new("teacher.settings.update", "设置关闭窗口行为", true, "保存到本机。关闭主窗口时采用新设置。",
                SetCloseToTrayAsync, "closeToTray", "previousCloseToTray"),
            new("teacher.about", "查看教师端关于", false, "打开教师端版本与说明窗口。",
                _ => OpenTeacherDialogAsync(ShowAbout, "已打开教师端关于窗口。")),
            new("teacher.feedback", "打开反馈表单", false, "打开反馈表单，由老师填写并确认发送。",
                async context => await ShowFeedback(context) ? TeacherActionResult.Opened("已打开反馈表单，尚未发送反馈。")
                    : TeacherActionResult.Refused("feedback-unavailable", "反馈表单未打开，请检查教师端窗口。")),
            new("teacher.feedback.send", "发送文字反馈", true, "确认后提交所列文字反馈。",
                SendTeacherFeedbackAsync, "description"),
            new("teacher.refresh", "刷新教师工作台", false, "重新加载当前页面，请先保存尚未提交的内容。", RefreshTeacherActionAsync),
            new("teacher.updates.check", "检查教师端更新", false, "仅检查可用更新，不下载、安装或重启。",
                _ => CheckUpdatesCoreAsync(checkOnly: true)),
            new("teacher.updates.status", "查看教师端版本与更新进度", false, "读取当前运行版本以及下载和待安装状态。",
                _ => Task.FromResult(ReadTeacherUpdateStatus())),
            new("teacher.updates.download", "下载教师端更新", true, "确认后下载所列版本。下载受学校课表和本机使用状态约束。",
                DownloadTeacherUpdateAsync, "version"),
            new("teacher.updates.install", "安装已下载的教师端更新", true, "将请求重启教师端安装所列版本。请先保存尚未提交的内容。",
                InstallTeacherUpdateAsync, "version"),
            new("teacher.voice.download", "下载语音资源", false, "准备教师端本机转文字资源，可暂停续传。",
                _ => Task.FromResult(_app.RequestVoiceDownload()
                    ? TeacherVoiceStatus(_app.VoicePreparation, requested: true)
                    : TeacherActionResult.Refused("voice-unavailable", "语音资源准备未启动，请重新打开教师工作台。"))),
            new("teacher.voice.status", "查看语音资源进度", false, "读取本机语音资源的当前准备状态。",
                _ => Task.FromResult(TeacherVoiceStatus(_app.VoicePreparation)))
        ];
        if (portable)
            teacherActions = teacherActions.Where(action => action.Id is not ("teacher.updates.check" or "teacher.updates.download"
                or "teacher.updates.install" or "teacher.voice.download")).ToArray();
        _teacherActions = new(endpoint, ReadTeacherActionContextAsync, teacherActions);
        Title = main ? "ICeClass 班伴 · 教师端" : "ICeClass 班伴 · 教师端 · 新窗口";
        Width = 1280; Height = 820; MinWidth = 800; MinHeight = 560;
        Background = Brushes.White; SystemDecorations = SystemDecorations.Full;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; Icon = new WindowIcon(AppIconFactory.CreateStream());
        DesktopStyle.KeepWindowInWorkingArea(this);
        TeacherStyle.Apply(this);
        _browser.EscapePressed += async () => await ExitFullscreen();
        KeyDown += async (_, args) =>
        {
            if (WindowState == WindowState.FullScreen && args.Key == Key.Escape)
            { args.Handled = true; await ExitFullscreen(); }
        };
        var refresh = ToolbarButton("刷新页面"); refresh.Click += async (_, _) =>
        {
            await RefreshFromToolbarAsync();
        };
        var settings = ToolbarButton("桌面设置"); settings.Click += async (_, _) =>
        { await ShowSettingsAsync(); };
        var more = ToolbarButton("关于"); more.Click += async (_, _) =>
        { await ShowAbout(); };
        var feedback = _feedbackAction; feedback.Click += async (_, _) => await ShowFeedback();
        _browser.FocusOutside += forward =>
        {
            if (_unifiedHeader) _browser.FocusPage();
            else (forward ? refresh : feedback).Focus();
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { refresh, settings, more, feedback } };
        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,Auto"), Margin = new Thickness(16, 5) };
        _status.VerticalAlignment = VerticalAlignment.Center; _status.TextTrimming = TextTrimming.CharacterEllipsis; toolbar.Children.Add(_status);
        ToolTip.SetTip(_status, _endpoint);
        Grid.SetColumn(actions, 2); toolbar.Children.Add(actions);
        var surface = new Grid(); surface.Children.Add(_browser);
        AutomationProperties.SetLiveSetting(_errorTitle, AutomationLiveSetting.Polite);
        _error.Children.Add(_errorTitle); _error.Children.Add(_errorNote); _error.Children.Add(_retry); _error.Children.Add(_runtime); surface.Children.Add(_error);
        _retry.IsVisible = false; _runtime.IsVisible = false;
        _retry.Click += async (_, _) =>
        {
            try { if (_needsRestart) _app.Restart(); else if (!_initialized) await InitializePage(); else Navigate(); }
            catch (Exception error) { DesktopLog.Write(error); ShowError("重新连接未完成", "请从托盘退出工作台，再重新打开。您的登录资料仍会保留。"); }
        };
        _runtime.Click += (_, _) => OpenExternal("https://developer.microsoft.com/microsoft-edge/webview2/#download-section");
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*") };
        _toolbar = new Border { Classes = { "teacher-glass" }, Background = Brushes.Transparent, BorderBrush = DesktopStyle.Brush("#80FFFFFF"), BorderThickness = new Thickness(0, 0, 0, 1), Child = toolbar };
        layout.Children.Add(_toolbar);
        Grid.SetRow(_progress, 1); layout.Children.Add(_progress);
        _updatePanel = new Border { Classes = { "teacher-glass" }, Background = Brushes.Transparent, Padding = new Thickness(16, 8),
            BorderBrush = DesktopStyle.Brush("#E4ECF5"), BorderThickness = new Thickness(0, 0, 0, 1),
            Child = _updateProgress, IsVisible = false };
        Grid.SetRow(_updatePanel, 2); layout.Children.Add(_updatePanel);
        Grid.SetRow(surface, 3); layout.Children.Add(surface); Content = layout;
        if (_main) InitializeVoiceResources();
        Opened += async (_, _) => { _voicePreparation?.Start(); await InitializePage(); };
        Closing += (_, args) =>
        {
            if (_main && !_app.ExitRequested && _app.Settings.CloseToTray && _app.HasTray)
            { args.Cancel = true; _browser.SetPageVisible(false); Hide(); }
        };
        Closed += (_, _) => { DisposePage(); if (_main && !_app.ExitRequested) _app.Exit(); };
    }

    internal void SetStatus(string text) => _status.Text = text;
    private void SetUpdateState(string text, bool busy = false, bool ready = false, UpdateProgress? progress = null)
    {
        if (_disposed) return;
        _updateStatus = text; _lastUpdateProgress = progress;
        _updateProgress.SetState(text, busy, ready, progress);
        _updatePanel.IsVisible = true;
    }
    internal void RestorePage() { if (!_disposed) _browser.SetPageVisible(_error.IsVisible == false); }
    private string ConnectedStatus => new Uri(_endpoint).IsLoopback ? "本地验收" : "已连接学校平台";
    private static Button ToolbarButton(string text)
    {
        var button = Dialogs.Button(text); button.Classes.Add("toolbar-action"); button.FontSize = 14;
        button.MinHeight = 38; button.Padding = new Thickness(13, 7); return button;
    }

    private async Task InitializePage()
    {
        if (_initialized || _disposed) return;
        var portable = Program.Options.Portable;
        var confirmingUpdate = _main && !portable && DesktopUpdates.IsConfirmationLaunch;
        ShowLoading();
        try
        {
            await _browser.InitializeAsync(DesktopSettings.ProfileDirectory(App.DataDirectory, _endpoint), _lifetime.Token);
            if (_disposed) return;
            var core = _browser.Core!;
            core.Settings.IsWebMessageEnabled = true; core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = Program.Options.Review;
            core.Settings.IsPasswordAutosaveEnabled = false; core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsBuiltInErrorPageEnabled = false;
            var actionsScript = await ReadEmbeddedScriptAsync("ICeClass.Desktop.teacher-actions.js");
            var diagnosticsScript = await ReadEmbeddedScriptAsync("ICeClass.Desktop.diagnostics.js");
            if (confirmingUpdate) await VerifyUpdateBridgeAsync(core, actionsScript, _lifetime.Token);
            if (_disposed) return;
            core.WebMessageReceived += (_, args) =>
            {
                if (TeacherActions.IsMessage(args.WebMessageAsJson))
                {
                    // CoreWebView2.WebMessageReceived is for the main document only.
                    // Do not subscribe this bridge to CoreWebView2Frame.WebMessageReceived.
                    _ = HandleTeacherActionMessageAsync(args.WebMessageAsJson, args.Source); return;
                }
                if (!_disposed && DesktopSettings.SameOrigin(_endpoint, args.Source))
                {
                    if (ReadWorkbenchHeader(args.WebMessageAsJson)) return;
                    if (ReadUpdateWork(args.WebMessageAsJson)) return;
                    _app.Diagnostics.RecordBrowser(args.WebMessageAsJson, _endpoint);
                }
            };
            if (!portable) await core.AddScriptToExecuteOnDocumentCreatedAsync(UpdateWorkScript);
            var origin = new Uri(_endpoint).GetLeftPart(UriPartial.Authority);
            await RegisterSchoolScriptAsync(core, actionsScript, origin);
            core.IsDocumentPlayingAudioChanged += (_, _) => { if (core.IsDocumentPlayingAudio) _updateDownload?.Cancel(); };
            core.ScriptDialogOpening += (_, _) => _updateDownload?.Cancel();
            await RegisterSchoolScriptAsync(core, diagnosticsScript, origin);
            _app.Diagnostics.Record("runtime", "WebView2 就绪", _endpoint, core.Environment.BrowserVersionString);
            await RefreshClientDiagnosticSessionAsync();
            if (_disposed) return;
            core.NavigationStarting += (_, args) =>
            {
                if (!DesktopSettings.SameOrigin(_endpoint, args.Uri))
                { args.Cancel = true; if (args.IsUserInitiated) OpenExternal(args.Uri); return; }
                _teacherDocumentActive = false; _teacherActions.InvalidateDocument();
                _unifiedHeader = false; _toolbar.IsVisible = WindowState != WindowState.FullScreen;
                _updateDownload?.Cancel(); _recordingFrames.Clear();
                _navigated = false; ShowLoading(); SetStatus("正在连接…");
                _navigationWatch.Restart();
                _app.Diagnostics.Record("navigation", "开始加载", args.Uri);
                _navigationTimeout?.Cancel(); _navigationTimeout?.Dispose(); _navigationTimeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _ = NavigationDeadline(_navigationTimeout.Token);
            };
            core.ContentLoading += (_, args) => _teacherDocumentActive = !_disposed && !args.IsErrorPage;
            core.NavigationCompleted += (_, args) =>
            {
                _navigationTimeout?.Cancel(); _progress.IsVisible = false;
                if (_disposed) return;
                _app.Diagnostics.Record("navigation", args.IsSuccess ? "加载完成" : "加载失败", core.Source,
                    args.WebErrorStatus.ToString(), _navigationWatch.Elapsed.TotalMilliseconds, args.HttpStatusCode);
                if (args.IsSuccess && args.HttpStatusCode < 500)
                { _navigated = true; ShowPage(); SetStatus(ConnectedStatus); }
                else { _teacherDocumentActive = false; ShowError("暂时无法打开学校平台", "请检查网络或稍后重试。您的登录资料和学校数据不会因此被清除。"); }
            };
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (!args.IsUserInitiated) return;
                if (DesktopSettings.SameOrigin(_endpoint, args.Uri))
                {
                    var child = new DesktopWindow(_app, _endpoint, false, args.Uri); _children.Add(child);
                    child.Closed += (_, _) => _children.Remove(child); child.Show();
                }
                else OpenExternal(args.Uri);
            };
            core.PermissionRequested += (_, args) =>
            {
                args.State = DesktopSettings.SameOrigin(_endpoint, args.Uri) && args.PermissionKind == CoreWebView2PermissionKind.Microphone
                    ? CoreWebView2PermissionState.Default : CoreWebView2PermissionState.Deny;
            };
            core.ProcessFailed += (_, args) =>
            {
                _teacherDocumentActive = false; _teacherActions.InvalidateDocument();
                _app.Diagnostics.Record("runtime", "页面进程中断", detail: args.ProcessFailedKind.ToString());
                _needsRestart = true; ShowError("页面暂时中断", "点击“重新连接”会重新打开工作台。尚未提交的内容可能需要重新填写。");
            };
            core.ContainsFullScreenElementChanged += (_, _) =>
            {
                if (_disposed) return;
                if (core.ContainsFullScreenElement)
                {
                    _beforeFullscreen = WindowState;
                    _browser.HandleEscapeKey = true;
                    _toolbar.IsVisible = false;
                    WindowState = WindowState.FullScreen;
                }
                else
                {
                    _browser.HandleEscapeKey = false;
                    WindowState = _beforeFullscreen;
                    _toolbar.IsVisible = !_unifiedHeader;
                }
                Dispatcher.UIThread.Post(() => { if (!_disposed) _browser.FocusPage(); }, DispatcherPriority.Background);
            };
            core.DownloadStarting += DownloadStarting;
            _initialized = true; Navigate();
            if (_main)
            {
                _voiceInbox = new ClassroomVoiceInbox(_endpoint, ReadSessionAsync, diagnostics: _app.Diagnostics);
                _voiceInbox.Changed += UpdateVoiceNotice;
                _selfStudyInbox = new SelfStudyInbox(_endpoint, ReadSessionAsync);
                _selfStudyInbox.Changed += UpdateSelfStudyNotice;
                _ = WatchClassroomVoiceAsync(_lifetime.Token);
                if (!portable) _ = WatchDesktopUpdatesAsync(_lifetime.Token);
                if (confirmingUpdate && !_needsRestart)
                {
                    try { await DesktopUpdates.ConfirmLaunchAsync(() => Task.FromResult(!_disposed && !_needsRestart), _lifetime.Token); }
                    catch (OperationCanceledException) when (_disposed) { }
                    catch (Exception error) { DesktopLog.Write(error); }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebView2RuntimeNotFoundException error) when (!portable)
        {
            if (confirmingUpdate) DesktopLog.Write(error);
            if (_disposed) return;
            ShowError("还差一个运行组件", "这台电脑需要 Microsoft Edge WebView2。安装完成后，点击“重新连接”即可。");
            _runtime.IsVisible = true;
        }
        catch (Exception error)
        {
            if (_disposed) return;
            if (confirmingUpdate && _browser.Core is not null) _needsRestart = true;
            DesktopLog.Write(error);
            ShowError("工作台暂时无法启动", portable
                ? "请从 U 盘重新启动教师端，并检查包内的 WebView2 运行组件。"
                : "请关闭并重新打开客户端；如仍无法启动，可先使用学校网页端。");
        }
    }
    private async Task ExitFullscreen()
    {
        if (_disposed || _browser.Core is null) return;
        try { await _browser.Core.ExecuteScriptAsync("if(document.fullscreenElement) document.exitFullscreen();"); }
        catch (Exception error) { DesktopLog.Write(error); ShowError("全屏页面暂时中断", "请点击“重新连接”恢复工作台。"); _needsRestart = true; }
    }

    private async Task<string?> ReadSessionAsync()
    {
        if (_disposed || _browser.Core is null) return null;
        var cookies = await _browser.Core.CookieManager.GetCookiesAsync(_endpoint + "/api/classroom-voice");
        return _disposed ? null : cookies.FirstOrDefault(cookie => cookie.Name == "iceclass_session")?.Value;
    }

    private bool ReadWorkbenchHeader(string message)
    {
        if (!TryReadWorkbenchHeader(message, out var ready)) return false;
        if (_teacherDocumentActive && ready is { } unified)
        {
            _unifiedHeader = unified;
            _toolbar.IsVisible = !_unifiedHeader && WindowState != WindowState.FullScreen;
        }
        return true;
    }

    private static bool TryReadWorkbenchHeader(string message, out bool? ready)
    {
        ready = null;
        try
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "iceclass-teacher-shell") return false;
            if (root.TryGetProperty("ready", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                ready = value.GetBoolean();
            return true;
        }
        catch (JsonException) { return false; }
    }

    private async Task<string?> ReadTeacherDocumentAsync()
    {
        if (_disposed || !_teacherDocumentActive || _browser.Core is not { } core ||
            !DesktopSettings.SameOrigin(_endpoint, core.Source)) return null;
        var value = await core.ExecuteScriptAsync("window.top === window && window.ICeClassTeacherHost ? window.ICeClassTeacherHost.clientId : null");
        return _disposed || !_teacherDocumentActive ? null : JsonSerializer.Deserialize<string?>(value);
    }

    private async Task<TeacherActionContext?> ReadTeacherActionContextAsync()
    {
        var document = await ReadTeacherDocumentAsync();
        if (document is null || string.IsNullOrEmpty(await ReadSessionAsync())) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = new TeacherFeedbackClient(_endpoint, ReadSessionAsync);
        FeedbackAccount account;
        try { account = await client.AccountAsync(timeout.Token); }
        catch (InvalidOperationException) { return null; }
        if (document != await ReadTeacherDocumentAsync() || account.Session != await ReadSessionAsync()) return null;
        return new(document, account.Session, account.Csrf);
    }

    private async Task HandleTeacherActionMessageAsync(string message, string source)
    {
        try
        {
            if (_disposed || !_teacherDocumentActive || _browser.Core is not { } core) return;
            var reply = await _teacherActions.HandleAsync(message, source, core.Source, mainFrame: true);
            if (reply is null || _disposed || !_teacherDocumentActive ||
                !TeacherActions.TrustedSource(_endpoint, source, core.Source, mainFrame: true) ||
                reply.ClientId != await ReadTeacherDocumentAsync()) return;
            core.PostWebMessageAsJson(JsonSerializer.Serialize(reply, TeacherActions.Json));
            if (reply.Result is TeacherActionResult result) result.ReplyScheduled();
        }
        catch (Exception) { /* Never echo transport errors, credentials, or native exception messages into the page. */ }
    }

    private Task ShowSettingsAsync()
    {
        _app.Diagnostics.Record("action", "桌面设置", _browser.Core?.Source ?? _endpoint);
        return _app.ShowSettingsAsync();
    }

    private async Task<TeacherActionResult> SetCloseToTrayAsync(TeacherActionContext expected, JsonElement payload)
    {
        if (!payload.TryGetProperty("closeToTray", out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !payload.TryGetProperty("previousCloseToTray", out var previous) || previous.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return new(false, true, "请先查看关闭窗口行为，并给出当前及新的设置。", "invalid-settings");
        if (expected != await ReadTeacherActionContextAsync())
            return new(false, true, "登录或页面已变化，请在当前教师工作台重新操作。", "document-changed");
        return _app.SetCloseToTray(value.GetBoolean(), previous.GetBoolean());
    }

    private static async Task<TeacherActionResult> OpenTeacherDialogAsync(Func<Task> open, string detail)
    {
        var pending = open();
        if (pending.IsCompleted)
        {
            await pending;
            return TeacherActionResult.Refused("dialog-closed", "窗口已关闭，未确认保存任何内容。");
        }
        _ = ObserveTeacherDialogAsync(pending);
        return TeacherActionResult.Opened(detail);
    }

    private static async Task ObserveTeacherDialogAsync(Task pending)
    {
        try { await pending; }
        catch (Exception error) { DesktopLog.Write(error); }
    }

    private async Task<bool> ConfirmRefreshAsync(string? document, string token)
    {
        _app.Diagnostics.Record("action", "刷新页面", _browser.Core?.Source ?? _endpoint);
        if (document is not null && _browser.Core is { } core)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnReply(object? _, CoreWebView2WebMessageReceivedEventArgs args)
            {
                if (!DesktopSettings.SameOrigin(_endpoint, args.Source)) return;
                try
                {
                    using var json = JsonDocument.Parse(args.WebMessageAsJson);
                    var reply = json.RootElement;
                    if (reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("type", out var type) &&
                        type.ValueKind == JsonValueKind.String && type.GetString() == "iceclass-refresh-confirmed" &&
                        reply.TryGetProperty("token", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == token &&
                        reply.TryGetProperty("accepted", out var accepted) && accepted.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        completion.TrySetResult(accepted.GetBoolean());
                }
                catch (JsonException) { }
            }
            void OnNavigation(object? _, CoreWebView2NavigationStartingEventArgs args) => completion.TrySetResult(false);
            core.WebMessageReceived += OnReply;
            core.NavigationStarting += OnNavigation;
            try
            {
                var started = await core.ExecuteScriptAsync($$"""
                    (() => {
                      if (window.ICeClassTeacherHost?.clientId !== {{JsonSerializer.Serialize(document)}}) return false;
                      const ui = window.ICeClassUI;
                      if (!ui?.confirmRefresh || document.getElementById('appShell')?.classList.contains('hidden')) return null;
                      const token = {{JsonSerializer.Serialize(token)}};
                      const reply = accepted => window.chrome.webview.postMessage({type:'iceclass-refresh-confirmed', token, accepted});
                      Promise.resolve(ui.confirmRefresh(token)).then(reply, () => reply(false));
                      return true;
                    })()
                    """);
                if (started == "true") return await completion.Task.WaitAsync(TimeSpan.FromSeconds(85), _lifetime.Token);
                if (started != "null") return false;
            }
            catch (TimeoutException) { return false; }
            finally { core.WebMessageReceived -= OnReply; core.NavigationStarting -= OnNavigation; }
        }
        return await Dialogs.Confirm(this, "刷新工作台？", "页面会重新加载。请先保存尚未提交的内容。", "刷新");
    }

    private async Task ReloadTeacherDocumentAsync(string? document, string token)
    {
        if (document is not null && _browser.Core is { } core)
        {
            var result = await core.ExecuteScriptAsync($$"""
                (() => {
                  if (window.ICeClassTeacherHost?.clientId !== {{JsonSerializer.Serialize(document)}}) return false;
                  const ui = window.ICeClassUI;
                  if (!ui?.reloadAfterConfirmation || document.getElementById('appShell')?.classList.contains('hidden')) return null;
                  if (ui.reloadAfterConfirmation({{JsonSerializer.Serialize(token)}})) return true;
                  window.ICeClass?.toast('页面内容已变化，刷新未执行。请重新确认。');
                  return false;
                })()
                """);
            if (result != "null" || document != await ReadTeacherDocumentAsync()) return;
        }
        Navigate();
    }

    private async Task RefreshFromToolbarAsync()
    {
        if (_refreshing || _disposed) return;
        _refreshing = true;
        try
        {
            var document = await ReadTeacherDocumentAsync();
            var context = document is null ? null : await ReadTeacherActionContextAsync();
            var source = _browser.Core?.Source;
            var token = Guid.NewGuid().ToString("N");
            if (!await ConfirmRefreshAsync(document, token) || _disposed || source != _browser.Core?.Source ||
                document != await ReadTeacherDocumentAsync() || context != await ReadTeacherActionContextAsync()) return;
            await ReloadTeacherDocumentAsync(document, token);
        }
        catch (Exception error) { DesktopLog.Write(error); }
        finally { _refreshing = false; }
    }

    private async Task<TeacherActionResult> RefreshTeacherActionAsync(TeacherActionContext expected)
    {
        if (_refreshing) return TeacherActionResult.Refused("refresh-busy", "正在确认刷新，请稍候。");
        _refreshing = true;
        var token = Guid.NewGuid().ToString("N");
        try
        {
            if (!await ConfirmRefreshAsync(expected.ClientId, token)) return new(false, true, "已取消刷新，页面未重新加载。", "cancelled");
            if (expected != await ReadTeacherActionContextAsync())
                return TeacherActionResult.Refused("document-changed", "登录或页面已变化，本次刷新未执行。");
            return new(true, false, "已确认刷新，即将重新加载；完成状态尚未核实。", "started")
            {
                AfterReply = () => Dispatcher.UIThread.Post(async () =>
                {
                    try { if (expected == await ReadTeacherActionContextAsync()) await ReloadTeacherDocumentAsync(expected.ClientId, token); }
                    catch (Exception error) { DesktopLog.Write(error); }
                }, DispatcherPriority.Background)
            };
        }
        finally { _refreshing = false; }
    }

    private async Task<bool> ShowFeedback(TeacherActionContext? expected = null)
    {
        if (_feedbackWindow is not null) { _feedbackWindow.Activate(); return true; }
        if (_openingFeedback || _disposed) return false;
        _openingFeedback = true;
        _updateDownload?.Cancel();
        var opening = Stopwatch.StartNew();
        _app.Diagnostics.Record("feedback", "点击反馈", _browser.Core?.Source ?? _endpoint);
        _feedbackAction.IsEnabled = false; _feedbackAction.Content = "正在打开…";
        TeacherFeedbackClient? client = null;
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (_disposed) return false;
            client = new(_endpoint, ReadSessionAsync, diagnostics: _app.Diagnostics);
            var account = await client.AccountAsync(_lifetime.Token);
            if (_disposed) return false;
            if (expected is not null && (expected.Identity != account.Session || expected.Scope != account.Csrf ||
                expected.ClientId != await ReadTeacherDocumentAsync())) return false;
            _feedbackWindow = new TeacherFeedbackWindow(client, account, CaptureFeedbackPage,
                () => FeedbackDiagnostics.Page(_browser.Core?.Source),
                CollectFeedbackDiagnostics, _app.Diagnostics);
            client = null;
            _feedbackWindow.Closed += (_, _) => _feedbackWindow = null;
            _feedbackWindow.Show(this);
            _app.Diagnostics.Record("feedback", "表单已打开", _browser.Core?.Source ?? _endpoint, milliseconds: opening.Elapsed.TotalMilliseconds);
            return true;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            _app.Diagnostics.Record("feedback", "打开失败", detail: error.GetType().Name, milliseconds: opening.Elapsed.TotalMilliseconds);
            if (!_disposed) await Dialogs.Message(this, "暂时无法打开反馈", error is InvalidOperationException ? error.Message : "请确认已登录教师工作台，并检查学校平台连接。");
        }
        finally
        {
            client?.Dispose(); _openingFeedback = false;
            if (!_disposed) { _feedbackAction.Content = "反馈"; _feedbackAction.IsEnabled = true; }
        }
        return false;
    }

    private async Task<TeacherActionResult> SendTeacherFeedbackAsync(TeacherActionContext expected, JsonElement payload)
    {
        var description = payload.TryGetProperty("description", out var supplied) && supplied.ValueKind == JsonValueKind.String
            ? supplied.GetString()?.Trim() : null;
        if (description is null || description.Length is < 1 or > 2000)
            return new(false, true, "请填写 1 至 2000 字的问题描述。", "invalid-feedback");
        if (_feedbackWindow is not null || _openingFeedback)
            return new(false, true, "反馈表单正在编辑，请在原表单继续处理。", "feedback-busy");
        using var client = new TeacherFeedbackClient(_endpoint, ReadSessionAsync, diagnostics: _app.Diagnostics);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var account = await client.AccountAsync(timeout.Token);
        if (expected.Identity != account.Session || expected.Scope != account.Csrf || expected.ClientId != await ReadTeacherDocumentAsync())
            return new(false, true, "登录或页面已变化，请重新确认反馈。", "document-changed");
        var report = new FeedbackReport(description, "", DesktopUpdates.CurrentVersion,
            System.Runtime.InteropServices.RuntimeInformation.OSDescription, $"{RenderScaling * 100:0}%",
            DateTimeOffset.Now.ToString("O"), FeedbackDiagnostics.Page(_browser.Core?.Source));
        var id = await client.SendAsync(account, report, null, [], timeout.Token);
        return new(true, true, $"文字反馈已送达。反馈编号 {id}。", "sent");
    }

    private async Task<string> CollectFeedbackDiagnostics(CancellationToken token)
    {
        var state = $"学校平台：{FeedbackDiagnostics.Page(_endpoint)}\n当前页面：{FeedbackDiagnostics.Page(_browser.Core?.Source)}\n" +
            $"连接状态：{_status.Text}\n页面已就绪：{_navigated}\nWebView2：{_browser.Core?.Environment.BrowserVersionString ?? "尚未就绪"}\n" +
            $"窗口：{ClientSize.Width:0}×{ClientSize.Height:0} DIP；缩放 {RenderScaling * 100:0}%\n" +
            $"Windows 动画：{(DesktopStyle.AnimationsEnabled() ? "开启" : "关闭")}\n" +
            $"语音资源：{_voicePreparation?.Current.Message ?? "未初始化"}\n" +
            $"客户端更新：检查中={_checkingUpdate}；下载中={_updateDownload is not null}；待安装={_readyUpdate?.Version ?? "无"}\n";
        if (_browser.Core is { } core)
        {
            try
            {
                var motion = await core.ExecuteScriptAsync("JSON.stringify({reducedMotion:matchMedia('(prefers-reduced-motion: reduce)').matches,visibility:document.visibilityState,animations:document.getAnimations().length})")
                    .WaitAsync(TimeSpan.FromSeconds(2), token);
                state += "网页动画状态：" + JsonSerializer.Deserialize<string>(motion) + "\n";
            }
            catch (OperationCanceledException) { throw; }
            catch { state += "网页动画状态：暂不可读取\n"; }
        }
        await _app.Diagnostics.FlushAsync(token);
        state += "诊断存储：" + _app.Diagnostics.StorageStatus;
        return await Task.Run(() => FeedbackDiagnostics.Collect(App.DataDirectory, state), token);
    }

    private async Task<FeedbackImage> CaptureFeedbackPage()
    {
        if (_disposed || _browser.Core is null || !_navigated || !IsVisible) throw new InvalidOperationException("请先打开需要反馈的页面。");
        using var stream = new MemoryStream();
        await _browser.Core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        return FeedbackImage.Create("当前页面.png", stream.ToArray());
    }

    private async Task WatchClassroomVoiceAsync(CancellationToken token)
    {
        await Task.WhenAll(Poll(_voiceInbox!.RefreshAsync), Poll(_selfStudyInbox!.RefreshAsync));

        async Task Poll(Func<CancellationToken, Task> refresh)
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
                do
                {
                    try { await refresh(token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    catch (Exception error) when (error is HttpRequestException or IOException or System.Text.Json.JsonException)
                    { /* Retry metadata independently, preserving reminders through temporary failures. */ }
                }
                while (await timer.WaitForNextTickAsync(token));
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { if (!_disposed) DesktopLog.Write(error); }
        }
    }

    private void UpdateVoiceNotice()
    {
        if (_disposed || _voiceInbox is null) return;
        if (_voiceNotice is not null) { _voiceNotice.UpdateMessages(); return; }
        if (_voiceInbox.Pending.Count == 0) return;
        _updateDownload?.Cancel();
        _voiceNotice = new ClassroomVoiceNoticeWindow(_voiceInbox, this, Program.Options.Portable ? null : StartVoiceDownload);
        _voiceNotice.Closed += (_, _) => _voiceNotice = null;
        _voiceNotice.Show();
    }

    private void UpdateSelfStudyNotice()
    {
        if (_disposed || _selfStudyInbox is null) return;
        if (_selfStudyInbox.Pending.Count == 0)
        {
            var previous = _selfStudyNotice; _selfStudyNotice = null; previous?.Close(); return;
        }
        if (_selfStudyNotice is not null) { _selfStudyNotice.Update(); return; }
        var notice = new SelfStudyNoticeWindow(_selfStudyInbox, this, () => {
            Show(); WindowState = WindowState.Normal; Activate();
            if (_browser.Core is { } core && DesktopSettings.SameOrigin(_endpoint, core.Source))
                _ = core.ExecuteScriptAsync("document.querySelector('[data-view=\"self-study\"]:not(.hidden)')?.click()");
        });
        _selfStudyNotice = notice;
        notice.Closed += (_, _) => { if (ReferenceEquals(_selfStudyNotice, notice)) _selfStudyNotice = null; };
        notice.Show();
    }

    private void Navigate()
    {
        if (_disposed || _browser.Core is null) return;
        try
        {
            if (_browser.Core.Source is { Length: > 0 } source && DesktopSettings.SameOrigin(_endpoint, source)) _browser.Core.Reload();
            else _browser.Core.Navigate(_initialAddress);
        }
        catch (Exception error) { _needsRestart = true; DesktopLog.Write(error); ShowError("页面暂时无法打开", "点击“重新连接”可重新打开工作台，您的登录资料会保留。"); }
    }
    private async Task NavigationDeadline(CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(35), token); if (!_disposed && !_navigated) { _browser.Core?.Stop(); ShowError("连接时间有些长", "网络可能较弱。请检查网络后重试，或稍后再打开工作台。"); } }
        catch (OperationCanceledException) { }
    }
    private void ShowLoading()
    {
        _browser.SetPageVisible(false); _browser.IsVisible = false;
        _errorTitle.Text = "正在准备工作台"; _errorNote.Text = "首次打开可能需要片刻，请稍候。";
        _error.IsVisible = true; _retry.IsVisible = false; _runtime.IsVisible = false; _progress.IsVisible = true;
    }
    private void ShowPage() { _error.IsVisible = false; _browser.IsVisible = true; _browser.SetPageVisible(IsVisible); }
    private void ShowError(string title, string note)
    {
        if (WindowState == WindowState.FullScreen) WindowState = _beforeFullscreen;
        _unifiedHeader = false; _toolbar.IsVisible = true;
        _progress.IsVisible = false; _browser.SetPageVisible(false); _browser.IsVisible = false;
        _errorTitle.Text = title; _errorNote.Text = note; _error.IsVisible = true; _retry.IsVisible = true;
        SetStatus("等待重新连接");
    }
    private async void DownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs args)
    {
        _pickingFile = true; _updateDownload?.Cancel();
        var deferral = args.GetDeferral(); args.Handled = true;
        try
        {
            var name = Path.GetFileName(args.ResultFilePath);
            var result = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "保存文件", SuggestedFileName = name, ShowOverwritePrompt = true });
            var path = result?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path) || _disposed) { args.Cancel = true; return; }
            args.ResultFilePath = path; SetStatus("正在保存文件…");
            var download = args.DownloadOperation;
            _pageDownloads.Add(download);
            download.StateChanged += (_, _) =>
            {
                if (_disposed) return;
                if (download.State is CoreWebView2DownloadState.Completed or CoreWebView2DownloadState.Interrupted) _pageDownloads.Remove(download);
                SetStatus(download.State == CoreWebView2DownloadState.Completed ? "文件已保存：" + Path.GetFileName(path)
                    : download.State == CoreWebView2DownloadState.Interrupted ? "文件未保存完成，请重试" : "正在保存文件…");
            };
        }
        catch (Exception error) { args.Cancel = true; DesktopLog.Write(error); SetStatus("文件未保存，请重试"); }
        finally
        {
            _pickingFile = false;
            // Dispose completes the event. Calling Complete as well completes it twice.
            try { deferral.Dispose(); }
            catch (Exception error) { DesktopLog.Write(error); if (!_disposed) SetStatus("文件未保存完成，请重试"); }
        }
    }
    private static void OpenExternal(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(uri.UserInfo)) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { DesktopLog.Write(error); }
    }
    private async Task ShowAbout()
    {
        var diagnosticSession = await ReadSessionAsync();
        _app.Diagnostics.Record("action", "关于", _browser.Core?.Source ?? _endpoint);
        var window = Dialogs.Window("关于 ICeClass 班伴 · 教师端", 740);
        window.Height = 660; window.SizeToContent = SizeToContent.Manual; window.CanResize = true;
        window.MinWidth = 600; window.MinHeight = 500;
        DesktopStyle.KeepWindowInWorkingArea(window);
        var portable = Program.Options.Portable;
        Action? checkUpdates = portable ? null : async () => { window.Close(); await CheckUpdatesAsync(); };
        var cacheDirectory = portable ? Path.Combine(App.DataDirectory, "About") : null;
        window.Content = AboutContent.Build("教师端", DesktopUpdates.CurrentVersion,
            () => window.Close(), checkUpdates, CollectFeedbackDiagnostics,
            (report, token) => SubmitClientDiagnosticsAsync("manual", report, token, diagnosticSession),
            acknowledgementsEndpoint: _endpoint, acknowledgementsCacheDirectory: cacheDirectory);
        await window.ShowDialog(this);
    }
    internal async Task CheckUpdatesAsync() => await CheckUpdatesCoreAsync(checkOnly: false);

    private static TeacherActionResult TeacherVoiceStatus(VoicePreparationState? state, bool requested = false)
    {
        if (state is null) return TeacherActionResult.Refused("voice-unavailable", "语音资源尚未初始化。");
        if (requested && !state.Ready) return new(true, false, "已请求准备语音资源。当前状态：" + state.Message, "started");
        var detail = state.Progress is { TotalBytes: > 0 } progress && !state.Ready ? " " + progress.Detail : "";
        return new(true, true, state.Message + detail, state.Ready ? "ready" : "checked");
    }

    private TeacherActionResult ReadTeacherUpdateStatus()
    {
        if (Program.Options.Portable)
            return new(true, true, $"当前运行版本 {DesktopUpdates.CurrentVersion}。U 盘版随便携包更新。", "checked", UpdateAvailable: false);
        var version = _readyUpdate?.Version ?? _offeredUpdate?.Version;
        var detail = $"当前运行版本 {DesktopUpdates.CurrentVersion}。";
        if (version is not null) detail += $"{(_readyUpdate is null ? "可用更新" : "待安装版本")} {version}。";
        detail += _updateStatus;
        if (_lastUpdateProgress is { TotalBytes: > 0 } progress && _readyUpdate is null) detail += " " + progress.Detail;
        return new(true, true, detail, _readyUpdate is null ? "checked" : "prepared", UpdateAvailable: version is not null, Version: version);
    }

    private static string? ConfirmedUpdateVersion(JsonElement payload) =>
        payload.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String
            && Version.TryParse(version.GetString(), out _) ? version.GetString() : null;

    private async Task<TeacherActionResult> DownloadTeacherUpdateAsync(TeacherActionContext expected, JsonElement payload)
    {
        var version = ConfirmedUpdateVersion(payload);
        if (version is null) return TeacherActionResult.Refused("update-version", "请先检查可用更新，并核对所列版本。");
        if (_checkingUpdate || _updateDownload is not null)
            return TeacherActionResult.Refused("update-busy", "教师端正在检查或下载更新，可查看更新进度。");
        _checkingUpdate = true;
        var preparing = false;
        try
        {
            _readyUpdate = await DesktopUpdates.PendingAsync(_lifetime.Token, trust: _updateTrust);
            if (_readyUpdate is not null)
                return _readyUpdate.Version == version
                    ? new(true, true, "教师端更新 " + version + " 已下载并通过校验，等待安装。", "prepared", Version: version)
                    : TeacherActionResult.Refused("update-version", "待安装版本已变化，请重新核对。");
            var offer = _offeredUpdate = await DesktopUpdates.CheckPlanFirstAsync(_endpoint, _lifetime.Token, trust: _updateTrust);
            if (offer is null || offer.Version != version)
                return TeacherActionResult.Refused("update-version", "可用版本已变化，请重新检查后确认下载。");
            if (expected != await ReadTeacherActionContextAsync())
                return TeacherActionResult.Refused("document-changed", "登录或页面已变化，本次下载未开始。");
            preparing = true;
            _ = PrepareConfirmedUpdateAsync(offer);
            return new(true, false, "已请求下载教师端更新 " + version + "。可让班班查看更新进度。", "started", Version: version);
        }
        catch (UpdateTrustException error)
        {
            SetUpdateState(error.Message);
            return TeacherActionResult.Refused("update-failed", error.Message);
        }
        catch (Exception error)
        {
            DesktopLog.Write(error);
            return TeacherActionResult.Refused("update-failed", "无法核对待下载版本，请查看教师端更新状态。");
        }
        finally { if (!preparing) _checkingUpdate = false; }
    }

    private async Task PrepareConfirmedUpdateAsync(DesktopUpdate offer)
    {
        try { await PrepareUpdateAsync(offer, automatic: false); }
        catch (OperationCanceledException error)
        { SetUpdateState(error is DesktopUpdatePausedException ? error.Message : "桌面更新已暂停，课间空闲时可继续", progress: _lastUpdateProgress); }
        catch (UpdateTrustException error) { SetUpdateState(error.Message); }
        catch (Exception error)
        { DesktopLog.Write(error); SetUpdateState("桌面更新未完成，请检查网络后重试。", progress: _lastUpdateProgress); }
        finally { _checkingUpdate = false; }
    }

    private async Task<TeacherActionResult> InstallTeacherUpdateAsync(TeacherActionContext expected, JsonElement payload)
    {
        var version = ConfirmedUpdateVersion(payload);
        if (version is null) return TeacherActionResult.Refused("update-version", "请先检查已下载的更新版本。");
        if (_checkingUpdate || _updateDownload is not null)
            return TeacherActionResult.Refused("update-busy", "教师端正在检查或下载更新，可查看更新进度。");
        _checkingUpdate = true;
        try
        {
            var pending = _readyUpdate = await DesktopUpdates.PendingAsync(_lifetime.Token, trust: _updateTrust);
            if (pending is null || pending.Version != version)
                return TeacherActionResult.Refused("update-version", "没有可安装的所列版本，请重新查看更新状态。");
            if (!await ConfirmUpdateRestartAsync(pending.Version))
                return new(false, true, "已取消立即更新。", "cancelled");
            if (expected != await ReadTeacherActionContextAsync())
                return TeacherActionResult.Refused("document-changed", "登录或页面已变化，本次更新未重启。");
            await DesktopUpdates.RunGuardedAsync(_ => Task.FromResult(true), () => UpdateBusy(false), ReadUpdateActivityAsync, _lifetime.Token);
            return new(true, false, "已确认重启安装教师端更新 " + version + "，安装结果待重启后核实。", "started")
            {
                AfterReply = () => Dispatcher.UIThread.Post(async () =>
                {
                    try { if (expected == await ReadTeacherActionContextAsync() && !UpdateBusy(false)) _app.Restart(); }
                    catch (Exception error) { DesktopLog.Write(error); SetUpdateState("教师端未能重启，请从托盘继续安装。", ready: true); }
                }, DispatcherPriority.Background)
            };
        }
        catch (DesktopUpdatePausedException error)
        { return new(false, true, error.Message, "paused"); }
        catch (UpdateTrustException error)
        {
            SetUpdateState(error.Message);
            return TeacherActionResult.Refused("update-failed", error.Message);
        }
        catch (Exception error)
        {
            DesktopLog.Write(error);
            return TeacherActionResult.Refused("update-failed", "无法准备重启，请查看教师端更新状态。");
        }
        finally { _checkingUpdate = false; }
    }

    private Task<bool> ConfirmUpdateRestartAsync(string version) => Dialogs.Confirm(this, "桌面更新已就绪 " + version,
        "下次启动会安装更新。现在更新会重新打开工作台，学校平台与登录资料会保留。请先保存尚未提交的内容。", "立即更新");

    private async Task<TeacherActionResult> CheckUpdatesCoreAsync(bool checkOnly)
    {
        if (Program.Options.Portable) return TeacherActionResult.Refused("update-disabled", "U 盘版随便携包更新。");
        if (_checkingUpdate) return TeacherActionResult.Refused("update-busy", "已有更新检查正在进行，请查看教师端状态。");
        _checkingUpdate = true;
        try
        {
            CancelBackgroundUpdate();
            if (_backgroundUpdateTask is { } background)
            { try { await background; } catch (OperationCanceledException) { } }
            _readyUpdate = await DesktopUpdates.PendingAsync(_lifetime.Token, trust: _updateTrust);
            _app.SetUpdateReady(_readyUpdate is not null);
            if (_readyUpdate is not null)
            {
                if (checkOnly) return new(true, true, $"桌面更新 {_readyUpdate.Version} 已就绪，等待安装。", "checked", UpdateAvailable: true, Version: _readyUpdate.Version);
                if (!await ConfirmUpdateRestartAsync(_readyUpdate.Version))
                    return new(false, true, "已取消立即更新。", "cancelled");
                await DesktopUpdates.RunGuardedAsync(_ => Task.FromResult(true), () => UpdateBusy(false), ReadUpdateActivityAsync, _lifetime.Token);
                _app.Restart(); return new(true, false, "已开始重新打开工作台。", "started");
            }
            SetUpdateState("正在检查桌面更新…", busy: true);
            var update = _offeredUpdate = await DesktopUpdates.CheckPlanFirstAsync(_endpoint, _lifetime.Token, trust: _updateTrust);
            if (update is null) { SetUpdateState("暂未发现可用的桌面更新"); return new(true, true, "暂未发现可用的桌面更新。", "checked", UpdateAvailable: false); }
            if (checkOnly) { SetUpdateState("发现桌面更新 " + update.Version); return new(true, true, "发现桌面更新，本次仅检查，尚未下载或安装。", "checked", UpdateAvailable: true, Version: update.Version); }
            if (!await Dialogs.Confirm(this, "发现桌面更新 " + update.Version,
                "下载完成后，下次启动时安装。上课或正在使用语音等功能时暂停下载。", "下载"))
            { SetUpdateState("已取消下载更新。"); return new(false, true, "已取消下载更新。", "cancelled"); }
            await PrepareUpdateAsync(update, automatic: false);
            return new(true, true, "桌面更新已下载，将在下次启动时安装。", "prepared");
        }
        catch (OperationCanceledException error)
        {
            SetUpdateState(error is DesktopUpdatePausedException ? error.Message : "桌面更新已暂停，课间空闲时可继续", progress: _lastUpdateProgress);
            return TeacherActionResult.Refused("update-paused", "更新检查已暂停，未确认可用更新。");
        }
        catch (UpdateTrustException error)
        {
            _offeredUpdate = null;
            SetUpdateState(error.Message);
            return TeacherActionResult.Refused("update-failed", error.Message);
        }
        catch (Exception error)
        {
            DesktopLog.Write(error); SetUpdateState("暂时无法更新，请检查网络后重试。", progress: _lastUpdateProgress);
            if (!checkOnly) await Dialogs.Message(this, "桌面更新未完成", "请检查网络后重试。当前程序与登录资料保持，网页功能会随学校平台更新。");
            return TeacherActionResult.Refused("update-failed", "暂时无法检查桌面更新，请检查学校平台连接。");
        }
        finally { _checkingUpdate = false; }
    }

    internal void CancelBackgroundUpdate() { if (_automaticDownload) _updateDownload?.Cancel(); }
    private bool UpdateBusy(bool automatic) => _disposed || !_navigated || _voicePreparation?.IsDownloading == true || _recordingFrames.Count > 0 || _pickingFile
        || _openingFeedback || _pageDownloads.Count > 0 || _browser.Core?.IsDocumentPlayingAudio == true || _app.UpdateBusy(automatic);

    private async Task<DesktopUpdateActivity> ReadUpdateActivityAsync(CancellationToken token)
    {
        var session = await ReadSessionAsync();
        var activity = await DesktopUpdates.ReadActivityAsync(_endpoint, session, token);
        return session == await ReadSessionAsync() ? activity : new(false, true, TimeSpan.Zero);
    }

    private async Task PrepareUpdateAsync(DesktopUpdate update, bool automatic)
    {
        using var download = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _updateDownload = download; _automaticDownload = automatic;
        try
        {
            SetUpdateState("正在准备桌面更新…", busy: true);
            _readyUpdate = await DesktopUpdates.RunGuardedAsync(token => DesktopUpdates.PrepareAsync(_endpoint, update,
                new Progress<UpdateProgress>(p => SetUpdateState(p.Message, busy: true, progress: p)), token, trust: _updateTrust),
                () => UpdateBusy(automatic), ReadUpdateActivityAsync, download.Token);
            _app.SetUpdateReady(true);
            SetUpdateState("桌面更新已下载，下次启动时安装；也可从托盘选择“立即更新”", ready: true, progress: _lastUpdateProgress);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // A release can retire its payload hashes. Recheck the offer next
            // time while keeping the staged bytes for an unchanged plan.
            _offeredUpdate = null;
            throw;
        }
        finally { _updateDownload = null; _automaticDownload = false; }
    }

    private async Task WatchDesktopUpdatesAsync(CancellationToken token)
    {
        try
        {
            try
            {
                _readyUpdate = await DesktopUpdates.PendingAsync(token, trust: _updateTrust); _app.SetUpdateReady(_readyUpdate is not null);
                if (_readyUpdate is not null) SetUpdateState("桌面更新已下载，下次启动时安装；也可从托盘选择“立即更新”", ready: true);
            }
            catch (UpdateTrustException error) { SetUpdateState(error.Message); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            { DesktopLog.Write(error); }
            var lastCheck = DateTimeOffset.MinValue;
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            do
            {
                try
                {
                    if (_checkingUpdate || _readyUpdate is not null || UpdateBusy(true)) continue;
                    if (_offeredUpdate is null && DateTimeOffset.UtcNow - lastCheck < TimeSpan.FromMinutes(30)) continue;
                    if (DateTimeOffset.UtcNow - lastCheck >= TimeSpan.FromMinutes(30))
                    {
                        lastCheck = DateTimeOffset.UtcNow;
                        _offeredUpdate = await DesktopUpdates.CheckPlanFirstAsync(_endpoint, token, trust: _updateTrust);
                    }
                    if (_offeredUpdate is null || _checkingUpdate || UpdateBusy(true)) continue;
                    _backgroundUpdateTask = PrepareUpdateAsync(_offeredUpdate, automatic: true);
                    await _backgroundUpdateTask;
                }
                catch (OperationCanceledException error)
                { SetUpdateState(error is DesktopUpdatePausedException ? error.Message : "桌面更新已暂停，课间空闲时可继续", progress: _lastUpdateProgress); }
                catch (UpdateTrustException error) { _offeredUpdate = null; SetUpdateState(error.Message); }
                catch (Exception error)
                {
                    lastCheck = DateTimeOffset.MinValue;
                    if (!_disposed) DesktopLog.Write(error);
                    SetUpdateState("桌面更新未完成，请检查网络后重试。", progress: _lastUpdateProgress);
                }
                finally { _backgroundUpdateTask = null; }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_disposed) DesktopLog.Write(error); }
    }

    private bool ReadUpdateWork(string message)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(message);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "iceclass-update-work") return false;
            if (!Guid.TryParse(root.GetProperty("id").GetString(), out var frame)) return false;
            if (root.GetProperty("busy").GetBoolean()) { _recordingFrames.Add(frame); _updateDownload?.Cancel(); }
            else _recordingFrames.Remove(frame);
            return true;
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException) { return false; }
    }

    private const string UpdateWorkScript = """
(() => {
  const tracks = new Set(), recorders = new Set(), pending = new Set();
  const id = crypto.randomUUID();
  let previous;
  const emit = busy => {
    if (busy === previous) return;
    previous = busy;
    window.chrome.webview.postMessage({type: "iceclass-update-work", id, busy});
  };
  const report = () => emit(tracks.size + recorders.size + pending.size > 0 ||
    [...document.querySelectorAll('dialog[open], [role="dialog"]:not([hidden])')].some(dialog => dialog.getClientRects().length > 0));
  new MutationObserver(report).observe(document, {subtree: true, childList: true, attributes: true,
    attributeFilter: ["open", "hidden", "class", "style", "role"]});
  window.addEventListener("pagehide", () => emit(false), {once: true});
  const devices = navigator.mediaDevices;
  if (devices?.getUserMedia) {
    const original = devices.getUserMedia;
    devices.getUserMedia = async function(...args) {
      const request = {}; pending.add(request); report();
      try {
        const stream = await original.apply(this, args);
        for (const track of stream.getTracks()) {
          tracks.add(track);
          const clear = () => { tracks.delete(track); report(); };
          track.addEventListener("ended", clear, {once: true});
          const stop = track.stop;
          track.stop = function() { try { return stop.call(this); } finally { clear(); } };
        }
        return stream;
      } finally { pending.delete(request); report(); }
    };
  }
  if (typeof MediaRecorder !== "undefined") {
    const start = MediaRecorder.prototype.start;
    MediaRecorder.prototype.start = function(...args) {
      const clear = () => { recorders.delete(this); report(); };
      this.addEventListener("stop", clear, {once: true});
      this.addEventListener("error", clear, {once: true});
      recorders.add(this); report();
      try { return start.apply(this, args); } catch (error) { clear(); throw error; }
    };
  }
})();
""";
    internal void DisposePage()
    {
        if (_disposed) return; _disposed = true; _teacherDocumentActive = false; _teacherActions.InvalidateDocument(closed: true);
        DisposeClientDiagnostics();
        _lifetime.Cancel(); _navigationTimeout?.Cancel(); _navigationTimeout?.Dispose();
        _voicePreparation?.Dispose();
        _feedbackWindow?.CloseWithOwner(); _voiceNotice?.Close(); _voiceInbox?.Dispose();
        _selfStudyNotice?.Close(); _selfStudyInbox?.Dispose();
        foreach (var child in _children.ToArray()) child.Close(); _browser.DisposeBrowser();
    }
}
