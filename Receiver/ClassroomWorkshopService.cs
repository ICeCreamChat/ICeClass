using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ICeClass.Updates;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace ICeClass.Receiver;

/// <summary>Application-owned local plugin. Page navigation never owns its camera lifetime.</summary>
internal sealed class ClassroomWorkshopService : IAsyncDisposable
{
    private readonly ClassroomPluginPackage _package;
    private readonly string _boothData;
    private readonly string? _installedBrowserFolder;
    internal CoreWebView2EnvironmentOptions? CameraEnvironmentOptions { private get; init; }
    private readonly SemaphoreSlim _operations = new(1, 1), _writes = new(1, 1);
    private readonly SemaphoreSlim _cameraStarts = new(1, 1);
    private readonly Dictionary<(object Owner, string Id), CancellationTokenSource> _cameraOpenings = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClassroomPluginMessage>> _pending = new();
    private ClassroomPluginProcess? _child;
    private NamedPipeServerStream? _pipe;
    private CancellationTokenSource? _run;
    private ClassroomPluginInstallation? _installation;
    private (NamedPipeServerStream Pipe, string? Id, VideoBoothCamera Camera)? _localCapture;
    internal CardQuizHost? BoardCameraHost { get; set; }
    private string _message = "导入本机插件包，开始课堂展示。", _scope = "";
    private bool _starting, _ready, _waitingForPlacement, _busy, _stopping, _disposed, _damaged, _blocked, _needsAttention;
    internal event Action? Changed;
    internal event Action<string, JsonElement>? ActionRequested;
    internal event Action? ReviewInvalidated;
    internal bool IsRunning => _child?.Process is { HasExited: false };

    internal ClassroomWorkshopService(string? root = null, string? boothData = null)
        : this(new ClassroomPluginPackage(root ?? ClassroomPluginPackage.ProfileRoot(AppContext.BaseDirectory, preview: false),
            RuntimeInformation.OSArchitecture == Architecture.X86 ? "win-x86" : "win-x64",
            ClassroomPluginTrust.ReadEmbedded(), Path.Combine(AppContext.BaseDirectory, ClassroomPluginPackage.BundledArchivePath)),
            boothData ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ICeClass", "Receiver", "VideoBooth", "data"))
    {
        if (!_damaged && _package.NeedsBundledProvision(_installation))
            Dispatcher.UIThread.Post(async () => await PrepareBundledAsync(), DispatcherPriority.Background);
    }

    internal ClassroomWorkshopService(ClassroomPluginPackage package, string boothData, string? installedBrowserFolder = null)
    {
        _package = package;
        _boothData = Path.GetFullPath(boothData);
        _installedBrowserFolder = installedBrowserFolder;
        try
        {
            _installation = _package.Read();
            _blocked = !_package.HasApprovedBuild;
            if (_blocked) _message = ClassroomPluginPackage.Unapproved;
            else if (_installation is not null) _message = _installation.Enabled ? "已启用，可以打开视频展台。" : "已安装，启用后即可使用。";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException)
        { _damaged = true; _message = "展台安装无法读取，请在教室设置中卸载后重新安装。展台设置已保留。"; }
        SystemEvents.SessionSwitch += SessionSwitch;
        SystemEvents.PowerModeChanged += PowerChanged;
    }

    internal object Snapshot() => new { installed = _installation is not null || _damaged, enabled = !_blocked && _installation?.Enabled == true,
        running = IsRunning, starting = _starting, busy = _busy, ready = _ready && !_waitingForPlacement, message = _message,
        needsAttention = _needsAttention || _blocked || _damaged,
        name = "视频展台", version = _installation?.Manifest.Version };

    internal string? GetVideoBoothPlacementError()
    {
        if (_disposed) return "创意工坊已关闭。";
        if (!_package.HasApprovedBuild) return ClassroomPluginPackage.Unapproved;
        if (_busy || _starting || _stopping) return "正在处理视频展台，请稍后再试。";
        if (_damaged) return "展台安装无法读取，请在教室设置中卸载后重新安装。";
        if (_installation?.Enabled != true) return "请在教室端的创意工坊安装并启用视频展台。";
        return null;
    }

    private async Task PrepareBundledAsync()
    {
        await _operations.WaitAsync();
        try
        {
            if (_disposed || _damaged || !_package.NeedsBundledProvision(_installation)) return;
            _busy = true;
            Publish();
            // Wait out the executable's rollback window before replacing an existing plugin.
            if (UpdateInstaller.IsUpdateLaunch)
            {
                var applying = IncrementalUpdates.SafePath(AppContext.BaseDirectory, ".updates/applying.json");
                while (!_disposed && File.Exists(applying)) await Task.Delay(250);
                if (_disposed) return;
            }
            if (await Task.Run(() => _package.ProvisionBundledAsync(CancellationToken.None)))
            {
                _installation = _package.Read();
                SetMessage(_installation?.Enabled == true ? "已启用，可以打开视频展台。" : "已安装，启用后即可使用。");
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            AppLog.Error("Could not prepare approved VideoBooth package", error);
            SetMessage("官方视频展台准备未完成，请用教室端安装包修复。", needsAttention: true);
        }
        finally { _busy = false; _operations.Release(); Publish(); }
    }

    internal async Task<object> HandleAsync(string operation, Window owner, ReceiverConfig binding, CancellationToken token,
        Task<PixelRect?>? placement = null)
    {
        if (operation is not ("status" or "install" or "enable" or "disable" or "open" or "stop" or "uninstall")) throw new ArgumentException("工坊操作无效。");
        if (_disposed) throw new InvalidOperationException("创意工坊已关闭。");
        if (operation == "status") return Snapshot();
        // A new selection over a running window must not lock out Stop while the teacher is drawing.
        if (operation == "open" && IsRunning && placement is { IsCompleted: false }) await placement.WaitAsync(token);
        var stopping = operation is "stop" or "disable" or "uninstall";
        if (stopping) { _stopping = true; InvalidateReview(); if (_starting) _run?.Cancel(); }
        if (stopping)
        {
            try { await _operations.WaitAsync(token); }
            catch { _stopping = false; throw; }
        }
        else if (!await _operations.WaitAsync(0, token)) throw new InvalidOperationException("正在处理插件，请稍候。停止操作仍可使用。");
        _busy = true; Publish();
        try
        {
            switch (operation)
            {
                case "install":
                {
                    if (!_package.HasApprovedBuild) throw new InvalidDataException(ClassroomPluginPackage.Unapproved);
                    if (_installation is not null || _damaged) throw new InvalidOperationException("请先卸载现有插件，再导入新包。展台资料会保留。");
                    var selected = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                        Title = "选择视频展台插件包", AllowMultiple = false,
                        FileTypeFilter = [new FilePickerFileType("视频展台 ZIP 插件包") { Patterns = ["*.zip"] }] });
                    if (selected.Count == 0) break;
                    var path = selected[0].TryGetLocalPath() ?? throw new InvalidOperationException("请选择本机 ZIP 文件。");
                    using var candidate = ClassroomPluginPackage.Open(path);
                    var manifest = await Task.Run(() => _package.InspectApprovedAsync(candidate, token), token);
                    if (!await ConfirmInstall(owner, manifest, token)) break;
                    SetMessage("正在安装视频展台…");
                    await Task.Run(() => _package.InstallAsync(candidate, token), token);
                    _installation = _package.Read(); SetMessage("已安装，启用后即可使用。"); break;
                }
                case "enable":
                {
                    using var verified = await Task.Run(() => _package.VerifyLaunchAsync(requireEnabled: false, token), token);
                    _package.SetEnabled(true); _installation = _package.Read(); _blocked = false;
                    SetMessage("已启用，可以打开视频展台。"); break;
                }
                case "disable":
                    await StopCoreAsync();
                    _package.SetEnabled(false); _installation = _package.Read();
                    SetMessage("已禁用，展示已停止。"); break;
                case "uninstall":
                    await StopCoreAsync();
                    await Task.Run(_package.Uninstall, token); _installation = null; _damaged = false;
                    SetMessage("已卸载，展台配对和连接资料已保留。"); break;
                case "open":
                    await StartCoreAsync(binding, token, placement);
                    break;
                case "stop": await StopCoreAsync(); SetMessage("展示已停止，可以重新打开。"); break;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if ((operation is "open" or "enable") && error is InvalidDataException or IOException or UnauthorizedAccessException)
                _blocked = true;
            SetMessage(error is OperationCanceledException ? "操作已取消，可重新尝试。" : error.Message,
                needsAttention: error is not OperationCanceledException);
            throw;
        }
        finally { _busy = false; if (stopping) _stopping = false; _operations.Release(); Publish(); }
        return Snapshot();
    }

    internal void SetBinding(ReceiverConfig binding)
    {
        var scope = Scope(binding);
        if (_scope.Length > 0 && _scope != scope) { InvalidateReview(); Suspend(); }
        _scope = scope;
    }
    private static string Scope(ReceiverConfig binding) => ReceiverConfig.NormalizeEndpoint(binding.Endpoint) + "\n" + binding.DeviceId + "\n" + binding.ClassId + "\n" + binding.DeviceToken;

    private async Task StartCoreAsync(ReceiverConfig binding, CancellationToken token, Task<PixelRect?>? placement)
    {
        if (!_package.HasApprovedBuild) throw new InvalidDataException(ClassroomPluginPackage.Unapproved);
        if (_installation?.Enabled != true) throw new InvalidOperationException(placement is not null
            ? "请在教室端的创意工坊安装并启用视频展台。" : "请先启用视频展台插件。");
        if (string.IsNullOrWhiteSpace(binding.ClassId) || string.IsNullOrWhiteSpace(binding.DeviceToken)) throw new InvalidOperationException("请先完成教室绑定。");
        if (_scope.Length > 0 && _scope != Scope(binding)) throw new InvalidOperationException("教室绑定已变化，请重新打开工坊。");
        _scope = Scope(binding);
        if (IsRunning)
        {
            if (_ready) await ActivateBoothAsync(placement, token);
            else if (placement is not null) throw new InvalidOperationException("展台正在启动，请稍后再打开。");
            return;
        }
        _child?.Dispose(); _child = null;
        _pipe?.Dispose(); _pipe = null;
        _run?.Dispose(); _run = new CancellationTokenSource();
        _waitingForPlacement = placement is not null;
        _starting = true; _ready = false; _stopping = false; SetMessage("正在打开视频展台…");
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(token, _run.Token);
        ClassroomPluginLaunchFiles? files = null;
        try
        {
            files = await Task.Run(() => _package.VerifyLaunchAsync(requireEnabled: true, opening.Token, _installedBrowserFolder), opening.Token);
            opening.Token.ThrowIfCancellationRequested();
            if (_scope != Scope(binding)) throw new InvalidOperationException("教室绑定已变化，请重新打开工坊。");
            var name = "ICeClass.VideoBooth." + Guid.NewGuid().ToString("N");
            var prepare = _waitingForPlacement;
            var (child, pipe) = await Task.Run(() =>
            {
                var process = ClassroomPluginProcess.Start(files, name, _boothData, out var channel, prepare);
                return (process, channel);
            }, opening.Token);
            _child = child;
            _pipe = pipe;
            files = null; // Transferred to the managed process.
            var hello = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = ListenAsync(pipe, child, hello, ready, _run.Token);
            await hello.Task.WaitAsync(TimeSpan.FromSeconds(15), opening.Token);
            _ = PrepareBoothCameraAsync(pipe, _run.Token);
            if (placement is not null)
            {
                string? failure;
                try { failure = await ready.Task.WaitAsync(TimeSpan.FromSeconds(45), opening.Token); }
                catch (TimeoutException error) { throw new InvalidOperationException("展台启动超时，请重新打开。", error); }
                opening.Token.ThrowIfCancellationRequested();
                if (failure is not null) throw new InvalidOperationException(failure);
                await ActivateBoothAsync(placement, opening.Token);
                _starting = false;
                SetMessage("视频展台已打开。");
            }
            _blocked = false;
        }
        catch
        {
            _stopping = true;
            try { await EndRunAsync(); }
            finally { _starting = false; _ready = false; _stopping = false; }
            throw;
        }
        finally { _waitingForPlacement = false; files?.Dispose(); }
    }

    private async Task ActivateBoothAsync(Task<PixelRect?>? placement, CancellationToken token)
    {
        if (placement is null)
        {
            await CommandAsync("activate", new { }, token);
            return;
        }
        if (await placement.WaitAsync(token) is not { } bounds) throw new OperationCanceledException(token);
        token.ThrowIfCancellationRequested();
        var process = _child?.Process;
        if (process is not null) AllowSetForegroundWindow(process.Id);
        _waitingForPlacement = false;
        await CommandAsync("activate", new { x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height }, token);
        // The host can position the verified AppContainer window above other desktop windows.
        if (process is not null && !process.HasExited)
        {
            process.Refresh();
            PlatformTopmostService.Reassert(process.MainWindowHandle);
        }
    }

    private async Task ListenAsync(NamedPipeServerStream pipe, ClassroomPluginProcess child, TaskCompletionSource helloCompletion,
        TaskCompletionSource<string?> readiness, CancellationToken token)
    {
        var process = child.Process;
        string? startupFailure = null;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
            handshake.CancelAfter(TimeSpan.FromSeconds(15));
            using (var exitWatch = CancellationTokenSource.CreateLinkedTokenSource(handshake.Token))
            {
                var connection = pipe.WaitForConnectionAsync(handshake.Token);
                var exited = process.WaitForExitAsync(exitWatch.Token);
                if (await Task.WhenAny(connection, exited) == exited)
                {
                    await exited;
                    handshake.Token.ThrowIfCancellationRequested();
                    startupFailure = $"展台启动失败：插件进程在连接前退出（退出码 0x{process.ExitCode:X8}）。";
                    handshake.Cancel();
                }
                exitWatch.Cancel();
                await connection;
            }
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != process.Id || process.HasExited)
                throw new InvalidDataException("插件连接与启动实例不匹配。");
            var hello = await ClassroomPluginProtocol.ReadAsync(pipe, handshake.Token);
            if (hello.Type != "hello" || hello.Payload.GetProperty("pluginId").GetString() != ClassroomPluginPackage.PluginId ||
                hello.Payload.GetProperty("processId").GetInt32() != process.Id) throw new InvalidDataException("视频展台插件握手失败。");
            helloCompletion.TrySetResult();
            while (!token.IsCancellationRequested)
            {
                var message = await ClassroomPluginProtocol.ReadAsync(pipe, token);
                if (!ReferenceEquals(_pipe, pipe)) return;
                if (_pending.TryRemove(message.RequestId, out var response))
                {
                    if (message.Type is not ("ack" or "frame" or "error")) throw new InvalidDataException("插件返回了错误的消息类型。");
                    response.TrySetResult(message); continue;
                }
                switch (message.Type)
                {
                    case "ready":
                        Dispatcher.UIThread.Post(() => {
                            if (!ReferenceEquals(_pipe, pipe) || _stopping) return;
                            _ready = true;
                            if (!_waitingForPlacement) { _starting = false; SetMessage("视频展台已打开。"); }
                            readiness.TrySetResult(null);
                        }); break;
                    case "state":
                        var text = message.Payload.GetProperty("message").GetString();
                        if (text is not { Length: <= 200 }) throw new InvalidDataException("插件状态无效。");
                        var reportsLaunchFailure = text.StartsWith("展台启动失败：", StringComparison.Ordinal);
                        if (reportsLaunchFailure) startupFailure = text;
                        Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_pipe, pipe)) SetMessage(text, needsAttention: reportsLaunchFailure); }); break;
                    case "review_requested": case "resume_requested": case "review_invalidated": case "question_requested": case "open_workshop":
                        Dispatcher.UIThread.Post(() => {
                            if (!ReferenceEquals(_pipe, pipe) || _stopping) return;
                            if (message.Type != "open_workshop" && _installation?.Enabled != true) return;
                            ActionRequested?.Invoke(message.Type, message.Payload);
                        }); break;
                    case "list_cameras": case "camera_requested": case "camera_settled": case "camera_stopped":
                        var cameraId = message.Payload.GetProperty("id").GetString();
                        if (!Guid.TryParseExact(cameraId, "N", out _)) throw new InvalidDataException("展台相机操作无效。");
                        var label = message.Type == "camera_requested" ? ReadCameraLabel(message.Payload.GetProperty("label").GetString()) : "";
                        Dispatcher.UIThread.Post(async () => {
                            if (!ReferenceEquals(_pipe, pipe)) return;
                            if (message.Type == "camera_settled") FinishCameraOpen(pipe, cameraId!);
                            else if (message.Type == "camera_stopped")
                            {
                                var stopped = StopBoothCaptureAsync(pipe, cameraId!, token);
                                FinishCameraOpen(pipe, cameraId!);
                                await stopped;
                            }
                            else if (_ready && !_stopping && !_waitingForPlacement)
                            {
                                if (message.Type == "list_cameras") _ = ListBoothCamerasAsync(pipe, cameraId!, token);
                                else _ = OpenBoothCameraAsync(pipe, cameraId!, label, message.Payload, token);
                            }
                        }); break;
                    // A late reply belongs to a cancelled command and is deliberately discarded.
                    case "ack": case "frame": case "error": break;
                    default: throw new InvalidDataException("视频展台发送了未知消息。");
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            helloCompletion.TrySetException(new InvalidOperationException(startupFailure ?? "视频展台连接中断，请关闭展台后重新打开。"));
            var failure = startupFailure ?? "视频展台已停止或连接中断，请重新打开。";
            readiness.TrySetResult(failure);
            if (!ReferenceEquals(_pipe, pipe)) return;
            foreach (var pending in _pending.Values) pending.TrySetException(new IOException("视频展台连接已结束。"));
            _pending.Clear();
            Dispatcher.UIThread.Post(() => {
                if (!ReferenceEquals(_pipe, pipe)) return;
                _ready = false; _starting = false; InvalidateReview();
                if (!_stopping)
                {
                    child.EndJob();
                    SetMessage(error is OperationCanceledException && startupFailure is null ? "视频展台连接已结束。" : failure, needsAttention: true);
                }
            });
        }
        finally
        {
            pipe.Dispose();
            Dispatcher.UIThread.Post(() =>
            {
                CloseBoothCamera(pipe);
                foreach (var entry in _cameraOpenings.Where(entry => ReferenceEquals(entry.Key.Owner, pipe)).ToArray())
                    entry.Value.Cancel();
            });
        }
    }

    internal async Task<ClassroomPluginMessage> CommandAsync(string type, object payload, CancellationToken token)
    {
        var pipe = _pipe;
        if (pipe is null || !pipe.IsConnected || !IsRunning) throw new InvalidOperationException("视频展台尚未就绪。");
        var id = Guid.NewGuid().ToString("N");
        var response = new TaskCompletionSource<ClassroomPluginMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = response;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token, _run?.Token ?? CancellationToken.None);
        limit.CancelAfter(TimeSpan.FromSeconds(type == "freeze_frame" ? 8 : 5));
        try
        {
            await _writes.WaitAsync(limit.Token);
            try { await ClassroomPluginProtocol.WriteAsync(pipe, type, id, payload, limit.Token); }
            finally { _writes.Release(); }
            var result = await response.Task.WaitAsync(limit.Token);
            if (result.Type == "error") throw new InvalidOperationException(result.Payload.GetProperty("message").GetString() is { Length: <= 200 } text ? text : "展台未能完成此操作。");
            if ((type == "freeze_frame" && result.Type != "frame") || (type != "freeze_frame" && result.Type != "ack")) throw new InvalidDataException("插件响应类型不符。");
            return result;
        }
        finally { _pending.TryRemove(id, out _); }
    }

    internal static string ReadCameraLabel(string? label) => label is { Length: <= 256 }
        ? label.Trim() : throw new InvalidDataException("摄像头名称无效。");

    internal async Task AuthorizeCameraOpenAsync(object owner, string id, Func<Task<bool>> releaseOther, Func<bool, Task> allow, CancellationToken lifetime)
    {
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var key = (owner, id);
        if (!_cameraOpenings.TryAdd(key, opening)) throw new InvalidOperationException("相机请求已在处理。");
        var entered = false;
        try
        {
            entered = await _cameraStarts.WaitAsync(TimeSpan.FromSeconds(8), opening.Token);
            if (!entered) throw new InvalidOperationException("另一相机仍在开启，请关闭它后重试。");
            opening.Token.ThrowIfCancellationRequested();
            var released = await releaseOther();
            opening.Token.ThrowIfCancellationRequested();
            await allow(released);
            // Wait until getUserMedia settles. A cancelled UI may still receive a track it needs to stop.
            await Task.Delay(Timeout.InfiniteTimeSpan, opening.Token);
        }
        catch (OperationCanceledException) when (opening.IsCancellationRequested) { }
        finally
        {
            _cameraOpenings.Remove(key);
            if (entered) _cameraStarts.Release();
        }
    }

    internal void FinishCameraOpen(object owner, string id)
    {
        if (_cameraOpenings.TryGetValue((owner, id), out var opening)) opening.Cancel();
    }

    internal async Task<bool> ReleaseBoothCameraAsync(string label, CancellationToken token)
    {
        if (_child?.Process is not { HasExited: false } process) return false;
        if (_stopping)
        {
            try { await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token); }
            catch (TimeoutException) { throw new InvalidOperationException("视频展台正在关闭摄像头，请稍后恢复收答。"); }
            return false;
        }
        if (!_ready) return false;
        var capture = _localCapture;
        var reply = await CommandAsync("release_camera", new { label }, token);
        if (!reply.Payload.TryGetProperty("released", out var released) || released.ValueKind != JsonValueKind.True) return false;
        if (capture is { Id: not null } active) await StopBoothCaptureAsync(active.Pipe, active.Id, token);
        return true;
    }

    private async Task StopBoothCaptureAsync(NamedPipeServerStream pipe, string id, CancellationToken token)
    {
        if (_localCapture is not { } active || !ReferenceEquals(active.Pipe, pipe) || active.Id != id) return;
        try { await active.Camera.StopAsync(token); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            active.Camera.Dispose();
            if (!token.IsCancellationRequested) AppLog.Error("Stop booth camera", error);
        }
        if (_localCapture == active)
            _localCapture = active.Camera.IsDisposed ? null : (pipe, null, active.Camera);
    }

    private void CloseBoothCamera(NamedPipeServerStream? pipe = null, string? id = null)
    {
        if (_localCapture is not { } active || (pipe is not null && !ReferenceEquals(pipe, active.Pipe)) ||
            (id is not null && id != active.Id)) return;
        _localCapture = null;
        active.Camera.Dispose();
    }

    private string BoothCameraProfile => Path.Combine(Path.GetDirectoryName(_boothData)!, "host-camera");

    private VideoBoothCamera GetBoothCamera(NamedPipeServerStream pipe, CancellationToken token)
    {
        if (_localCapture is { } existing)
        {
            if (!ReferenceEquals(existing.Pipe, pipe)) throw new InvalidOperationException("视频展台连接已更改，请重试。");
            if (!existing.Camera.IsDisposed) return existing.Camera;
        }

        VideoBoothCamera? camera = null;
        camera = new VideoBoothCamera(message => Dispatcher.UIThread.Post(async () =>
        {
            if (_localCapture is not { } active || !ReferenceEquals(active.Camera, camera)) return;
            CloseBoothCamera(pipe);
            if (active.Id is not { } id) return;
            FinishCameraOpen(pipe, id);
            await ReplyBoothCameraErrorAsync(pipe, id, message, token);
        }), CameraEnvironmentOptions);
        _localCapture = (pipe, null, camera);
        return camera;
    }

    private async Task ListBoothCamerasAsync(NamedPipeServerStream pipe, string id, CancellationToken token)
    {
        JsonElement? devices = null;
        string? message = null;
        try { devices = await GetBoothCamera(pipe, token).ListDevicesAsync(BoothCameraProfile, token); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            AppLog.Error("Read booth camera devices", error);
            message = error is InvalidDataException or InvalidOperationException ? error.Message :
                ClassroomWebViewRuntime.Recovery(error) ?? "无法读取摄像头列表，请刷新重试。";
        }
        try
        {
            if (ReferenceEquals(_pipe, pipe) && !_stopping && !token.IsCancellationRequested)
                await CommandAsync("camera_devices", new { id, devices, error = message }, token);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
        { AppLog.Error("Reply with booth camera devices", error); }
    }

    private async Task PrepareBoothCameraAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        if (token.IsCancellationRequested || !ReferenceEquals(_pipe, pipe) || _stopping) return;
        try { await GetBoothCamera(pipe, token).PrepareAsync(BoothCameraProfile, token); }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException) { AppLog.Error("Prepare booth camera", error); }
    }

    private async Task ReplyBoothCameraErrorAsync(NamedPipeServerStream pipe, string id, string error, CancellationToken token)
    {
        try
        {
            if (ReferenceEquals(_pipe, pipe) && !_stopping && !token.IsCancellationRequested)
                await CommandAsync("camera_access", new { id, released = false, error }, token);
        }
        catch (Exception failure) when (failure is IOException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
        { AppLog.Error("Reply to booth camera request", failure); }
    }

    private async Task OpenBoothCameraAsync(NamedPipeServerStream pipe, string id, string label, JsonElement request, CancellationToken token)
    {
        async Task Reply(bool released, JsonElement? capture = null)
        {
            if (ReferenceEquals(_pipe, pipe) && !_stopping && !token.IsCancellationRequested)
                await CommandAsync("camera_access", new { id, released, capture }, token);
        }
        try
        {
            var offer = request.TryGetProperty("offer", out var value) && value.ValueKind == JsonValueKind.String
                ? VideoBoothCamera.LocalOffer(value.GetString()!) : null;
            var deviceId = request.TryGetProperty("deviceId", out var device) && device.ValueKind == JsonValueKind.String
                ? device.GetString()! : "";
            if (deviceId.Length > 256) throw new InvalidDataException("摄像头选择无效。");
            await AuthorizeCameraOpenAsync(pipe, id,
                () => BoardCameraHost?.ReleaseCameraAsync(label, token) ?? Task.FromResult(false),
                async released =>
                {
                    if (offer is null) { await Reply(released); return; }
                    if (_localCapture is { Id: not null }) CloseBoothCamera();
                    var camera = GetBoothCamera(pipe, token);
                    _localCapture = (pipe, id, camera);
                    try
                    {
                        var capture = await camera.StartAsync(BoothCameraProfile, offer, deviceId, token);
                        await Reply(released, capture);
                    }
                    catch { CloseBoothCamera(pipe, id); throw; }
                }, token);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await ReplyBoothCameraErrorAsync(pipe, id, error is OperationCanceledException ? "摄像头切换已中断，请重试。" : error.Message, token);
        }
    }

    internal void InvalidateReview() => ReviewInvalidated?.Invoke();
    internal async Task StopDisplayAsync()
    {
        InvalidateReview();
        if (!_ready || !IsRunning) return;
        var capture = _localCapture;
        try
        {
            await CommandAsync("stop", new { }, CancellationToken.None);
            if (capture is { Id: not null } active)
                await StopBoothCaptureAsync(active.Pipe, active.Id, CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        { SetMessage("停止展示未完成，请关闭展台后重试。", needsAttention: true); }
    }
    internal async Task StopAsync()
    {
        InvalidateReview();
        if (_starting) _run?.Cancel();
        await _operations.WaitAsync();
        try { await StopCoreAsync(); }
        finally { _operations.Release(); }
    }
    private async Task StopCoreAsync()
    {
        _stopping = true; InvalidateReview();
        try
        {
            if (_child?.Process is { HasExited: false } process)
            {
                SetMessage("正在停止视频展台…");
                try { await CommandAsync("exit", new { }, CancellationToken.None); }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException) { }
                _run?.Cancel(); _pipe?.Dispose();
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException) { }
            }
            await EndRunAsync();
        }
        finally { _starting = false; _ready = false; _stopping = false; Publish(); }
    }

    private async Task EndRunAsync()
    {
        CloseBoothCamera();
        _run?.Cancel(); _pipe?.Dispose(); _pipe = null;
        if (_child is null) return;
        _child.EndJob();
        try { await _child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { throw new InvalidOperationException("视频展台尚未停止，文件已保留。请关闭展台后重试。"); }
        _child.Dispose(); _child = null;
    }

    private void SessionSwitch(object sender, SessionSwitchEventArgs args) { if (args.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff) Suspend(); }
    private void PowerChanged(object sender, PowerModeChangedEventArgs args) { if (args.Mode == PowerModes.Suspend) Suspend(); }
    internal void Suspend() => Dispatcher.UIThread.Post(async () => { try { await StopAsync(); SetMessage("展示已停止，需要时请重新打开。"); } catch (Exception error) when (error is not OutOfMemoryException) { SetMessage(error.Message, needsAttention: true); } });
    private void SetMessage(string text, bool needsAttention = false) { _message = text; _needsAttention = needsAttention; Publish(); }
    private void Publish() => Changed?.Invoke();

    private static async Task<bool> ConfirmInstall(Window owner, ClassroomPluginManifest manifest, CancellationToken token)
    {
        var dialog = new Window { Title = "安装视频展台", Width = 460, MinHeight = 240, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = DesktopStyle.Brush("#E5F0F8") };
        ClassroomStyle.Apply(dialog);
        var install = ClassroomStyle.Button("安装", true); var cancel = ClassroomStyle.Button("取消");
        install.Click += (_, _) => dialog.Close(true); cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 18, Children = {
            ClassroomStyle.SectionTitle("视频展台 " + manifest.Version),
            ClassroomStyle.Caption("已通过本版教室端的官方组件校验。安装后需手动启用，摄像头由你开启。"),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { cancel, install } } } };
        using var cancelled = token.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(false)));
        return await dialog.ShowDialog<bool>(owner);
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; _disposed = true;
        SystemEvents.SessionSwitch -= SessionSwitch; SystemEvents.PowerModeChanged -= PowerChanged;
        await StopAsync(); _run?.Dispose();
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
