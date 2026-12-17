using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;

namespace ICeClass.Receiver;

/// <summary>Dedicated camera origin. Device credentials and durable writes remain outside the page.</summary>
internal sealed class CardQuizHost : IDisposable
{
    private const string Host = "cardquiz.iceclass.local";
    private const string Page = "https://" + Host + "/card-quiz/classroom.html#banban";
    private static readonly JsonSerializerOptions CompanionStateJson = new() { PropertyNameCaseInsensitive = true };
    private readonly CardQuizService _service;
    private readonly ClassroomWorkshopService? _workshop;
    private readonly ReceiverConfig _config;
    internal ClassroomBrowser Browser { get; } = new() { Width = 1, Height = 1, Focusable = false,
        IsHitTestVisible = false, HandleEscapeKey = false, HandleFullscreenKey = false,
        PageBackground = BanbanClassroomStyle.DiscFill };
    private readonly CancellationTokenSource _lifetime = new();
    private TaskCompletionSource<bool>? _leave;
    private sealed record CameraRelease(string Id, TaskCompletionSource<bool> Reply);
    private CameraRelease? _cameraRelease;
    private readonly HashSet<string> _cameraFailures = [];
    private readonly TaskCompletionSource<bool> _paperLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<JsonObject>? _paperReceipt;
    private string? _paperOperationId;
    private int _suspendId;
    private bool _closed, _ready, _visible;
    private bool _failed, _lessonActive;
    private int _commitsInFlight;
    private string? _previewKey, _bufferId;
    private const int VideoSlotCount = 3;
    private readonly CoreWebView2SharedBuffer?[] _videoBuffers = new CoreWebView2SharedBuffer?[VideoSlotCount];
    private long _lastVideoFrame;
    internal event Action<CardQuizWheelState>? CompanionStateChanged;
    internal event Action<string,string>? PreviewFrame;
    internal event Action<string,IntPtr>? PreviewPixels;
    internal event Action<string>? FailedToLoad;
    internal event Action? CollapseRequested;
    internal bool IsBusy => !_closed && (_lessonActive || _commitsInFlight != 0);
    internal bool IsVisible => _visible;

    private static object? SetupMessage(CardQuizWheelSelection? selection) => selection is { } s
        ? new { publication = s.Publication, subject = s.Subject, template = s.Template, cardMode = s.CardMode } : null;

    internal CardQuizHost(ReceiverConfig config, ClassroomWorkshopService? workshop = null)
    {
        _config = new ReceiverConfig { Endpoint = ReceiverConfig.NormalizeEndpoint(config.Endpoint), DeviceId = config.DeviceId, ClassId = config.ClassId, ClassName = config.ClassName };
        _service = CardQuizService.For(config); _service.AuthorizationRevoked += OnAuthorizationRevoked;
        _workshop = workshop;
        if (_workshop is not null) _workshop.BoardCameraHost = this;
    }

    private static bool AllowedPage(string source) => Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.Host == Host && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
        uri.AbsolutePath == "/card-quiz/classroom.html" && uri.Query.Length == 0;
    internal void ActivateCompanionAction(CardQuizWheelCommand command)
    {
        var action = command.Action;
        if (!_ready) return;
        Post(new
        {
            type = "companion-action", action, sessionId = command.SessionId, key = command.Key, cardNumber = command.CardNumber, pageKey = command.PageKey,
            questionIndex = command.QuestionIndex,
            selection = SetupMessage(command.Selection),
        });
    }

    internal async Task<bool> WaitForLocalReadyAsync(CancellationToken token) =>
        await _paperLoaded.Task.WaitAsync(token) && !_closed && !_failed;

    internal async Task<JsonObject> RunPaperActionAsync(string operationId, JsonElement args, Func<CardQuizWheelSelection?> currentSelection, CancellationToken token)
    {
        if (!await WaitForLocalReadyAsync(token) || _service.IsRevoked)
            throw new InvalidOperationException("纸卡课堂尚未就绪或绑定已失效，请在白板上重新打开课堂。");
        if (_paperReceipt is not null) throw new InvalidOperationException("白板正在处理另一项纸卡操作。");
        var action = args.GetProperty("action").GetString();
        var stateKey = args.TryGetProperty("paperStateKey", out var key) ? key.GetString() : null;
        JsonElement? parameters = args.TryGetProperty("paperParameters", out var value) ? value : null;
        var pending = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        (_paperOperationId, _paperReceipt) = (operationId, pending);
        try
        {
            token.ThrowIfCancellationRequested();
            Post(new { type = "paper-action", id = operationId, action, stateKey, parameters, selection = SetupMessage(currentSelection()) });
            return await pending.Task.WaitAsync(token);
        }
        finally { (_paperOperationId, _paperReceipt) = (null, null); }
    }
    internal async Task InitializeAsync()
    {
        try
        {
            var assets = await ReadingLocalAssets.EnsureAsync(_lifetime.Token);
            var root = ReceiverConfig.IsPreview(_config) ? AppContext.BaseDirectory : ReceiverPaths.DataRoot;
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_config.Endpoint + "\n" + _config.ClassId + "\n" + _config.DeviceId)))[..24];
            await Browser.InitializeAsync(Path.Combine(root, "CardQuizBrowser", key), _lifetime.Token);
            var core = Browser.Core!;
            core.SetVirtualHostNameToFolderMapping(Host, assets, CoreWebView2HostResourceAccessKind.DenyCors);
            core.Settings.AreDefaultContextMenusEnabled = false; core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false; core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false; core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.NavigationStarting += (_, args) => { if (!AllowedPage(args.Uri)) args.Cancel = true; };
            core.PermissionRequested += (_, args) =>
            {
                if (!ClassroomWebViewRuntime.PermissionForThisRequest(args, Fail)) return;
                var origin = Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                    uri.Host == Host && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo);
                if (_visible && !_service.IsRevoked && origin && AllowedPage(core.Source) && args.PermissionKind == CoreWebView2PermissionKind.Camera)
                    args.State = CoreWebView2PermissionState.Allow;
            };
            core.WebMessageReceived += async (_, args) => await ReceiveAsync(core, args);
            core.ProcessFailed += (_, _) =>
            {
                Fail("纸卡页面已中断，请重新读取本机记录。");
            };
            core.Navigate(Page);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            AppLog.Error("Open card quiz failed", error);
            Fail(ClassroomWebViewRuntime.Recovery(error) ?? "无法打开纸卡答题，请重新读取本机记录。");
        }
    }

    private void Post(object value)
    {
        if (!_closed && !_failed && Browser.Core is { } core) core.PostWebMessageAsJson(JsonSerializer.Serialize(value));
    }

    internal void SetVisible(bool visible)
    {
        _visible = visible;
        if (!visible) SetPreviewKey(null);
        Browser.SetPageVisible(visible && _ready);
        if (_ready) Post(new { type = "visibility", visible, nativeDisc = true, cameraHandoff = _workshop is not null });
    }
    private async Task ReceiveAsync(CoreWebView2 core, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_closed || _failed || !ReferenceEquals(core, Browser.Core) || !AllowedPage(args.Source)) return;
        var json = args.WebMessageAsJson;
        if (json.Length > 20 * 1024 * 1024) return;
        var id = 0;
        try
        {
            var message = JsonNode.Parse(json)!.AsObject();
            if (message["type"]?.GetValue<string>() is string type)
            {
                switch (type)
                {
                    case "ready":
                        _ready = true; SetVisible(_visible);
                        if (_service.IsRevoked) OnAuthorizationRevoked("设备授权已失效，请联网核对绑定。");
                        break;
                    case "activity": _lessonActive = message["busy"]?.GetValue<bool>() == true; break;
                    case "paper-ready": _paperLoaded.TrySetResult(message["loaded"]?.GetValue<bool>() == true); break;
                    case "paper-receipt":
                        if (json.Length <= 8000 && AllowedPage(core.Source) && _paperReceipt is { } receipt && message["id"]?.GetValue<string>() == _paperOperationId)
                        {
                            if (message["result"] is JsonObject paperResult) receipt.TrySetResult(paperResult.DeepClone().AsObject());
                            else receipt.TrySetException(new InvalidOperationException(message["error"]?.GetValue<string>() ?? "纸卡操作未完成。"));
                        }
                        break;
                    case "collapse": CollapseRequested?.Invoke(); break;
                    case "preview-frame":
                        if (_visible && !_service.IsRevoked && json.Length < 67000 &&
                            message["key"]?.GetValue<string>() is { } key && message["frame"]?.GetValue<string>() is { } frame)
                            PreviewFrame?.Invoke(key,frame);
                        break;
                    case "preview-buffer":
                    case "preview-pixels":
                    case "preview-release":
                        if (_visible && !_service.IsRevoked && _previewKey is { } currentKey &&
                            message["key"]?.GetValue<string>() == currentKey &&
                            message["id"]?.GetValue<string>() is { } runId && Guid.TryParseExact(runId, "D", out _))
                        {
                            if (type == "preview-buffer") OpenVideoBuffers(core, currentKey, runId);
                            else if (_bufferId != runId) break;
                            else if (type == "preview-release") CloseVideoBuffers();
                            else if (message["slot"]?.GetValue<int>() is { } slot && slot is >= 0 and < VideoSlotCount &&
                                message["frame"]?.GetValue<long>() is { } frameNumber && frameNumber > _lastVideoFrame &&
                                _videoBuffers[slot] is { } buffer)
                            {
                                try
                                {
                                    // Subscribers consume PixelBytes synchronously while this slot is held.
                                    PreviewPixels?.Invoke(currentKey, buffer.Buffer);
                                    _lastVideoFrame = frameNumber;
                                    Post(new { type = "preview-consumed", id = runId, slot, frame = frameNumber });
                                }
                                catch (Exception error) when (error is not OutOfMemoryException)
                                {
                                    CloseVideoBuffers();
                                    AppLog.Error("Read classroom video buffer", error);
                                    Post(new { type = "preview-buffer-unavailable", id = runId });
                                }
                            }
                        }
                        break;
                    case "suspended":
                        if (message["suspendId"]?.GetValue<int>() == _suspendId)
                            _leave?.TrySetResult(message["saved"]?.GetValue<bool>() == true);
                        break;
                    case "camera-released":
                        if (_cameraRelease is { } release && message["id"]?.GetValue<string>() == release.Id)
                        {
                            if (message["error"]?.GetValue<string>() is { Length: > 0 and <= 200 } error)
                                release.Reply.TrySetException(new InvalidOperationException(error));
                            else release.Reply.TrySetResult(message["released"]?.GetValue<bool>() == true);
                        }
                        break;
                    case "camera-failure":
                        if (_visible && AllowedPage(core.Source) && message["reason"]?.GetValue<string>() is { } reason &&
                            reason is "NotFoundError" or "NotAllowedError" or "SecurityError" or "NotReadableError" or
                                "AbortError" or "OverconstrainedError" or "NotSupportedError" && _cameraFailures.Add(reason))
                            AppLog.Info("Paper camera unavailable: " + reason);
                        break;
                    case "camera-settled":
                        if (message["id"]?.GetValue<string>() is { } cameraId) _workshop?.FinishCameraOpen(this, cameraId);
                        break;
                    case "companion-state":
                        var state = message["state"]?.Deserialize<CardQuizWheelState>(CompanionStateJson);
                        if (state?.Lesson is not null)
                        {
                            SetPreviewKey(_visible && state.Lesson.Phase == "collect" && state.Preview is { Folded:false } view ? view.Key : null);
                            CompanionStateChanged?.Invoke(state);
                        }
                        break;
                }
                return;
            }
            id = message["id"]!.GetValue<int>(); if (id <= 0) return;
            var body = message["body"] as JsonObject ?? new JsonObject();
            var token = _lifetime.Token;
            object? result;
            switch (message["action"]?.GetValue<string>())
            {
                case "load": result = await Task.Run(() => _service.Load(body["sessionId"]?.GetValue<string>()), token); break;
                case "status": result = await Task.Run(() => _service.Status(body["sessionId"]?.GetValue<string>()), token); break;
                case "bootstrap": result = await Task.Run(() => _service.BootstrapAsync(token), token); break;
                case "publication": result = await Task.Run(() => _service.PublicationAsync(body["id"]!.GetValue<string>(), token, body["sessionId"]?.GetValue<string>()), token); break;
                case "commit":
                    // The first write can outlive the page before it reports an active classroom.
                    _commitsInFlight++;
                    try
                    {
                        var saved = await Task.Run(() => _service.Commit(body["journal"]!.AsObject()), token);
                        _lessonActive = saved["session"]!["endedAt"] is null;
                        result = saved;
                    }
                    finally { _commitsInFlight--; }
                    break;
                case "sync": result = await Task.Run(() => _service.SyncAsync(body["retry"]?.GetValue<bool>() == true, token), token); break;
                case "sync-session": result = await Task.Run(() => _service.SyncSessionAsync(body["sessionId"]!.GetValue<string>(), token), token); break;
                case "pair": result = await Task.Run(() => _service.PairAsync(body["sessionId"]!.GetValue<string>(), token), token); break;
                // A cancel sent just before the window closes still needs to reach the school.
                case "cancel-pair": result = await _service.CancelPairAsync(body["sessionId"]!.GetValue<string>(), body["pairId"]!.GetValue<string>(), CancellationToken.None); break;
                case "relay": result = await Task.Run(() => _service.RelayAsync(body, token), token); break;
                case "camera-start":
                    if (!_visible || _service.IsRevoked) throw new InvalidOperationException("请在已授权的白板课堂开启相机。");
                    if (_workshop is null) { result = new { released = false }; break; }
                    var cameraRequest = body["id"]?.GetValue<string>();
                    if (!Guid.TryParseExact(cameraRequest, "N", out _)) throw new InvalidDataException("纸卡相机操作无效。");
                    var label = ClassroomWorkshopService.ReadCameraLabel(body["label"]?.GetValue<string>());
                    await _workshop.AuthorizeCameraOpenAsync(this, cameraRequest!,
                        cancellation => _workshop.ReleaseBoothCameraAsync(label, cancellation), (released, cancellation) =>
                        {
                            cancellation.ThrowIfCancellationRequested();
                            Post(new { type = "response", id, value = new { released } });
                            return Task.CompletedTask;
                        }, token);
                    return;
                default: throw new InvalidDataException("纸卡操作不支持。");
            }
            if (!_closed) Post(new { type = "response", id, value = result });
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!_closed && id > 0) Post(new { type = "response", id, error = error is OperationCanceledException ? "操作已中断，请核对本机记录。" : error.Message });
        }
    }
    private void OpenVideoBuffers(CoreWebView2 core, string key, string runId)
    {
        CloseVideoBuffers();
        try
        {
            _bufferId = runId;
            for (var slot = 0; slot < _videoBuffers.Length; slot++)
            {
                var buffer = core.Environment.CreateSharedBuffer(BanbanCameraLens.PixelBytes);
                _videoBuffers[slot] = buffer;
                core.PostSharedBufferToScript(buffer, CoreWebView2SharedBufferAccess.ReadWrite,
                    JsonSerializer.Serialize(new { type = "preview-buffer", key, id = runId, slot }));
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CloseVideoBuffers();
            Post(new { type = "preview-buffer-unavailable", id = runId });
        }
    }
    private void CloseVideoBuffers()
    {
        _bufferId = null;
        _lastVideoFrame = 0;
        for (var slot = 0; slot < _videoBuffers.Length; slot++)
        {
            _videoBuffers[slot]?.Close();
            _videoBuffers[slot] = null;
        }
    }
    private void SetPreviewKey(string? key)
    {
        if (_previewKey == key) return;
        CloseVideoBuffers(); _previewKey = key;
    }
    private void Fail(string message)
    {
        if (_closed || _failed) return;
        _failed = true; _ready = false; _leave?.TrySetResult(false);
        _paperLoaded.TrySetResult(false);
        _paperReceipt?.TrySetResult(new() { ["verified"] = false, ["detail"] = "白板纸卡页面中断，请先核对本机记录。" });
        CompleteCameraRelease();
        _lifetime.Cancel();
        SetPreviewKey(null); Browser.DisposeBrowser(); FailedToLoad?.Invoke(message);
    }

    internal async Task<bool> ReleaseCameraAsync(string label, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();
        token.ThrowIfCancellationRequested();
        if (!_ready || _closed || _failed) return false;
        if (_cameraRelease is not null) throw new InvalidOperationException("纸卡相机正在让出，请稍后重试。");
        var pending = new CameraRelease(Guid.NewGuid().ToString("N"), new(TaskCreationOptions.RunContinuationsAsynchronously));
        _cameraRelease = pending;
        try
        {
            Post(new { type = "release-camera", id = pending.Id, label });
            return await pending.Reply.Task.WaitAsync(TimeSpan.FromSeconds(8), token);
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("纸卡相机未确认释放，请查看班班圆环后重试。");
        }
        finally { if (ReferenceEquals(_cameraRelease, pending)) _cameraRelease = null; }
    }
    private void CompleteCameraRelease()
    {
        var pending = _cameraRelease;
        _cameraRelease = null;
        pending?.Reply.TrySetResult(false);
    }
    internal async Task<bool> PrepareToCloseAsync()
    {
        if (!_ready || _closed) return !IsBusy;
        if (_leave is null || _leave.Task.IsCompleted)
        {
            _leave = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(new { type = "suspend", suspendId = ++_suspendId });
        }
        var leave = _leave;
        try { return await leave.Task.WaitAsync(TimeSpan.FromSeconds(8)) && _commitsInFlight == 0; }
        catch (TimeoutException) { leave.TrySetResult(false); return false; }
    }
    private void OnAuthorizationRevoked(string message) => Dispatcher.UIThread.Post(async () =>
    {
        if (_closed || !_ready) return;
        Post(new { type = "authorization", revoked = true, message });
        if (await PrepareToCloseAsync() || _closed) return;
        Fail("设备授权已失效，摄像头已关闭。请重新绑定后核对本机记录。");
    });
    public void Dispose()
    {
        if (_closed) return;
        _closed = true; _service.AuthorizationRevoked -= OnAuthorizationRevoked;
        if (ReferenceEquals(_workshop?.BoardCameraHost, this)) _workshop!.BoardCameraHost = null;
        CompleteCameraRelease();
        _paperLoaded.TrySetResult(false);
        _paperReceipt?.TrySetResult(new() { ["verified"] = false, ["detail"] = "白板纸卡页面已关闭，请先核对本机记录。" });
        _leave?.TrySetResult(false); _lifetime.Cancel(); SetPreviewKey(null); Browser.DisposeBrowser(); _lifetime.Dispose();
    }
}
