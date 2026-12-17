using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ICeClass.Updates;
using ICeClass.VideoBooth.Transport;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace ICeClass.Receiver;

/// <summary>Application-owned local plugin. Page navigation never owns its camera lifetime.</summary>
internal sealed class ClassroomWorkshopService : IAsyncDisposable
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(45);
    private const string ReadyTimeoutMessage = "展台启动超时，请重新打开。";
    private const string PhoneSummaryNumber = @"(?:-|[0-9]{1,10}(?:\.[0-9]{1,3})?)";
    private const string PhoneSummaryInteger = @"(?:-|[0-9]{1,10})";
    private static readonly Regex PhoneSummaryFormat = new(
        @"\AVideoBooth phone (?:periodic|stop|phone-off|source-switch|disconnect|close) route=(?:lan|wan|relay|-) resolution=(?:[0-9]{1,5}x[0-9]{1,5}|-)" +
        $" fpsAvg={PhoneSummaryNumber} fpsMin={PhoneSummaryNumber}(?: sourceFps={PhoneSummaryNumber} senderFps={PhoneSummaryNumber})? mbps={PhoneSummaryNumber}" +
        $" freezes={PhoneSummaryInteger} freezeSeconds={PhoneSummaryNumber} limit=(?:none|bandwidth|cpu|other|-)" +
        $"(?: availKbps={PhoneSummaryNumber})?(?: recoveries={PhoneSummaryInteger})?\\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    internal static bool IsPhoneSummary(string line)
    {
        if (line.Length > 256) return false;
        try { return PhoneSummaryFormat.IsMatch(line); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private readonly ClassroomPluginPackage _package;
    private readonly string _boothData;
    private readonly string? _installedBrowserFolder;
    internal CoreWebView2EnvironmentOptions? CameraEnvironmentOptions { private get; init; }
    internal ClassroomPluginProcess.Launch LaunchPlugin { private get; init; } = ClassroomPluginProcess.Start;
    private readonly SemaphoreSlim _operations = new(1, 1), _writes = new(1, 1);
    private readonly SemaphoreSlim _cameraStarts = new(1, 1);
    private readonly Dictionary<(object Owner, string Id), CancellationTokenSource> _cameraOpenings = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClassroomPluginMessage>> _pending = new();
    private CancellationTokenSource? _opening;
    private Task _preparation = Task.CompletedTask;
    private bool _preparing, _prepareFailed;
    private const string PrepareFailed = "官方视频展台准备未完成，请重试或用教室端安装包修复。";
    private ClassroomPluginProcess? _child;
    private ClassroomPluginLaunchFiles? _builtInFiles;
    private Task<int>? _boothExit;
    private NamedPipeServerStream? _pipe;
    private CancellationTokenSource? _run;
    private ClassroomPluginInstallation? _installation;
    private sealed record BoothCapture(NamedPipeServerStream Pipe, string? Id, VideoBoothCamera Camera)
    {
        internal Task? Stopping { get; set; }
    }
    private BoothCapture? _localCapture;
    internal CardQuizHost? BoardCameraHost { get; set; }
    internal ClassroomLessonAudio? LessonAudio { get; init; }
    private string _message = "导入本机插件包，开始课堂展示。", _scope = "";
    private bool _starting, _ready, _waitingForPlacement, _closingChild, _busy, _disposed, _damaged, _blocked, _needsAttention;
    private int _stopRequests;
    private bool IsStopping => _stopRequests != 0;
    internal event Action? Changed;
    internal event Action<string, JsonElement>? ActionRequested;
    internal event Action? ReviewInvalidated;
    internal bool IsRunning => _boothExit is { IsCompleted: false };

    internal ClassroomWorkshopService(string? root = null, string? boothData = null)
        : this(new ClassroomPluginPackage(root ?? ReceiverPaths.PluginDirectory(AppContext.BaseDirectory),
            RuntimeInformation.OSArchitecture == Architecture.X86 ? "win-x86" : "win-x64",
            ClassroomPluginTrust.ReadEmbedded(), ICeClass.Updates.IncrementalUpdates.TargetPath(AppContext.BaseDirectory, ClassroomPluginPackage.BundledArchivePath)),
            boothData ?? ReceiverPaths.BoothData)
    { }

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
            else if (_package.NeedsBundledProvision(_installation)) SchedulePreparation();
            else if (_installation is not null) _message = _installation.Enabled ? "已启用，可以打开视频展台。" : "已安装，从创意工坊打开时自动启用。";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException)
        { _damaged = true; _message = "展台安装无法读取，请在教室设置中卸载后重新安装。展台设置已保留。"; }
        SystemEvents.SessionSwitch += SessionSwitch;
        SystemEvents.PowerModeChanged += PowerChanged;
    }

    internal object Snapshot() => new { installed = _installation is not null || _damaged, enabled = !_blocked && _installation?.Enabled == true,
        running = IsRunning, starting = _starting, busy = _busy || _preparing, preparing = _preparing, retryPreparation = _prepareFailed,
        ready = _ready && !_waitingForPlacement, message = _preparing ? "正在准备视频展台…" : _message,
        needsAttention = _needsAttention || _blocked || _damaged,
        name = "视频展台", version = _installation?.Manifest.Version };

    private VideoBoothPlacementWindow? _placement;

    private string? GetVideoBoothPlacementError()
    {
        if (_disposed) return "创意工坊已关闭。";
        if (!_package.HasApprovedBuild) return ClassroomPluginPackage.Unapproved;
        if (_placement is not null || _opening is not null || (_busy && !_preparing) || _starting || IsStopping) return "正在处理视频展台，请稍后再试。";
        if (_damaged) return "展台安装无法读取，请在教室设置中卸载后重新安装。";
        if (_installation is null && !_preparing && !_prepareFailed) return "请先在创意工坊安装视频展台。";
        return null;
    }

    internal async Task<PixelRect?> PlaceVideoBoothAsync(Window owner, Screen screen, ReceiverConfig binding,
        CancellationToken token, Action? selectionConfirmed = null)
    {
        token.ThrowIfCancellationRequested();
        if (GetVideoBoothPlacementError() is { } reason) throw new InvalidOperationException(reason);

        using var opening = CancellationTokenSource.CreateLinkedTokenSource(token);
        var overlay = _placement = new VideoBoothPlacementWindow(screen);
        var closed = false;
        void OnClosed(object? sender, EventArgs args)
        {
            closed = true;
            opening.Cancel();
        }
        overlay.Closed += OnClosed;

        async Task<PixelRect?> SelectAsync()
        {
            var selection = await overlay.Result;
            if (selection is not null && !opening.IsCancellationRequested) selectionConfirmed?.Invoke();
            return selection;
        }

        try
        {
            overlay.Show(owner);
            overlay.Activate();

            var selection = SelectAsync();
            await HandleAsync("open", owner, binding, opening.Token, selection);
            opening.Token.ThrowIfCancellationRequested();
            return await selection;
        }
        catch (OperationCanceledException) when (closed && !token.IsCancellationRequested) { return null; }
        finally
        {
            _placement = null;
            overlay.Closed -= OnClosed;
            if (!closed) overlay.Close();
        }
    }

    private void SchedulePreparation()
    {
        _preparing = true;
        _prepareFailed = false;
        _preparation = Dispatcher.UIThread.InvokeAsync(PrepareBundledAsync, DispatcherPriority.Background);
    }

    private async Task PrepareBundledAsync()
    {
        try
        {
            // Wait out the executable's rollback window before taking the workshop operation lock.
            if (UpdateInstaller.IsUpdateLaunch)
            {
                var applying = IncrementalUpdates.SafePath(AppContext.BaseDirectory, ".updates/applying.json");
                while (!_disposed && File.Exists(applying)) await Task.Delay(250);
            }
            await _operations.WaitAsync();
            try
            {
                if (_disposed || _damaged) return;
                await Task.Run(() => _package.ProvisionBundledAsync(CancellationToken.None));
                _installation = _package.Read();
                _blocked = !_package.HasApprovedBuild;
                if (_installation is not null) SetMessage(_installation.Enabled ? "已启用，可以打开视频展台。" : "已安装，从创意工坊打开时自动启用。");
            }
            finally { _operations.Release(); }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            AppLog.Error("Could not prepare approved VideoBooth package", error);
            _prepareFailed = true;
            SetMessage(PrepareFailed, needsAttention: true);
        }
        finally { _preparing = false; Publish(); }
    }

    internal async Task<object> HandleAsync(string operation, Window owner, ReceiverConfig binding, CancellationToken token,
        Task<PixelRect?>? placement = null)
    {
        if (operation is not ("status" or "install" or "enable" or "disable" or "open" or "stop" or "uninstall")) throw new ArgumentException("工坊操作无效。");
        if (_disposed) throw new InvalidOperationException("创意工坊已关闭。");
        if (operation == "status") return Snapshot();
        if (_preparing && operation is "install" or "enable") throw new InvalidOperationException("正在准备视频展台…");
        // A new selection over a running window must not lock out Stop while the teacher is drawing.
        using var opening = operation == "open" ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
        if (opening is not null)
        {
            if (_opening is not null || IsStopping) throw new InvalidOperationException("正在处理视频展台，请稍后再试。");
            _opening = opening;
            token = opening.Token;
        }
        try
        {
            if (opening is not null)
            {
                token.ThrowIfCancellationRequested();
                if (_prepareFailed && !_busy) SchedulePreparation();
                // The caller can leave without cancelling the shared official package installation.
                await _preparation.WaitAsync(token);
                if (_prepareFailed) throw new InvalidOperationException(PrepareFailed);
            }
            if (opening is not null && IsRunning && placement is { IsCompleted: false }) await placement.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return await ExecuteAsync(operation, owner, binding, token, placement);
        }
        finally { if (ReferenceEquals(_opening, opening)) _opening = null; }
    }

    private async Task<object> ExecuteAsync(string operation, Window owner, ReceiverConfig binding, CancellationToken token,
        Task<PixelRect?>? placement)
    {
        var stopping = operation is "stop" or "disable" or "uninstall";
        if (stopping)
        {
            BeginStop();
            try { await _operations.WaitAsync(token); }
            catch { _stopRequests--; Publish(); throw; }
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
                    _installation = _package.Read(); _blocked = !_package.HasApprovedBuild;
                    _prepareFailed = false;
                    SetMessage("已安装，从创意工坊打开时自动启用。"); break;
                }
                case "enable":
                {
                    using var verified = await VerifyLaunchAsync(launch: false, token);
                    _package.SetEnabled(true); _installation = _package.Read();
                    SetMessage("已启用，可以打开视频展台。"); break;
                }
                case "disable":
                    await StopCoreAsync();
                    _package.SetEnabled(false); _installation = _package.Read();
                    SetMessage("已禁用，展示已停止。"); break;
                case "uninstall":
                    await StopCoreAsync();
                    await Task.Run(_package.Uninstall, token); _installation = null; _damaged = _prepareFailed = false;
                    _blocked = !_package.HasApprovedBuild;
                    SetMessage("已卸载，展台配对和连接资料已保留。"); break;
                case "open":
                    await StartCoreAsync(binding, token, placement);
                    break;
                case "stop": await StopCoreAsync(); SetMessage("展示已停止，可以重新打开。"); break;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetMessage(error is OperationCanceledException ? "操作已取消，可重新尝试。" : error.Message,
                needsAttention: error is not OperationCanceledException);
            throw;
        }
        finally { _busy = false; if (stopping) _stopRequests--; _operations.Release(); Publish(); }
        return Snapshot();
    }

    internal void SetBinding(ReceiverConfig binding)
    {
        var scope = Scope(binding);
        if (_scope.Length > 0 && _scope != scope) { InvalidateReview(); Suspend(); }
        _scope = scope;
    }
    internal static string Scope(ReceiverConfig binding) => ReceiverConfig.NormalizeEndpoint(binding.Endpoint) + "\n" +
        binding.DeviceId + "\n" + binding.ClassId + "\n" + binding.DeviceToken + "\n" + binding.VersionHeader;

    private async Task<ClassroomPluginLaunchFiles> VerifyLaunchAsync(bool launch, CancellationToken token)
    {
        try
        {
            var requireEnabled = launch && _installation?.Enabled == true;
            var verified = await Task.Run(() => _package.VerifyLaunchAsync(requireEnabled, token, _installedBrowserFolder, prepareBrowser: launch), token);
            _blocked = false;
            return verified;
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or KeyNotFoundException)
        {
            _blocked = true;
            throw;
        }
    }

    private async Task StartCoreAsync(ReceiverConfig binding, CancellationToken token, Task<PixelRect?>? placement)
    {
        if (!_package.HasApprovedBuild) throw new InvalidDataException(ClassroomPluginPackage.Unapproved);
        if (_damaged) throw new InvalidOperationException("展台安装无法读取，请在教室设置中卸载后重新安装。");
        if (_installation is null) throw new InvalidOperationException("请先在创意工坊安装视频展台。");
        if (string.IsNullOrWhiteSpace(binding.ClassId) || string.IsNullOrWhiteSpace(binding.DeviceToken)) throw new InvalidOperationException("请先完成教室绑定。");
        if (_scope.Length > 0 && _scope != Scope(binding)) throw new InvalidOperationException("教室绑定已变化，请重新打开工坊。");
        _scope = Scope(binding);
        if (IsRunning)
        {
            if (_ready) await ActivateBoothAsync(placement, token);
            else if (placement is not null) throw new InvalidOperationException("展台正在启动，请稍后再打开。");
            return;
        }
        await EndRunAsync();
        var run = _run = new CancellationTokenSource();
        _waitingForPlacement = placement is not null;
        _starting = true; SetMessage("正在打开视频展台…");
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(token, run.Token);
        ClassroomPluginLaunchFiles? files = null;
        try
        {
            files = await VerifyLaunchAsync(launch: true, opening.Token);
            opening.Token.ThrowIfCancellationRequested();
            if (_scope != Scope(binding)) throw new InvalidOperationException("教室绑定已变化，请重新打开工坊。");
            if (!_installation.Enabled)
            {
                // Only a deliberate open may reactivate a disabled installation, after full verification.
                _package.SetEnabled(true);
                _installation = _package.Read();
            }
            var name = "ICeClass.VideoBooth." + Guid.NewGuid().ToString("N");
            var prepare = _waitingForPlacement;
            // The field kit runs our compiled-in booth with its own data tree, never an external assembly.
            // A normal installation still falls back only on the two recognized process policy errors.
            NamedPipeServerStream? pipe = null;
            if (!ReceiverConfig.FieldTrial)
            {
                try
                {
                    (_child, pipe) = await Task.Run(() =>
                    {
                        var process = LaunchPlugin(files, name, _boothData, out var channel, prepare);
                        return (process, channel);
                    }, opening.Token);
                }
                catch (ClassroomPluginProcess.PolicyBlocked error)
                {
                    AppLog.Info($"VideoBooth standalone blocked by Windows policy ({error.NativeErrorCode}); starting built-in workshop.");
                }
            }
            int pid;
            if (_child is { } child && pipe is not null)
            {
                pid = child.Process.Id;
                _boothExit = ObserveExitAsync(child.Process);
            }
            else
            {
                (pipe, _boothExit) = await StartBuiltInAsync(files, name, prepare, run.Token, opening.Token);
                _builtInFiles = files;
                pid = Environment.ProcessId;
            }
            _pipe = pipe;
            files = null; // The active booth owns the verified files.
            var hello = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = ListenAsync(pipe, pid, _boothExit, hello, ready, prepare, run.Token);
            await hello.Task.WaitAsync(TimeSpan.FromSeconds(15), opening.Token);
            if (placement is null) _ = WatchReadinessAsync(pipe, ready.Task, run.Token);
            else
            {
                string? failure;
                try { failure = await ready.Task.WaitAsync(ReadyTimeout, opening.Token); }
                catch (TimeoutException error) { throw new InvalidOperationException(ReadyTimeoutMessage, error); }
                opening.Token.ThrowIfCancellationRequested();
                if (failure is not null) throw new InvalidOperationException(failure);
                await ActivateBoothAsync(placement, opening.Token);
                opening.Token.ThrowIfCancellationRequested();
                _starting = false;
                SetMessage("视频展台已打开。");
            }
        }
        catch
        {
            await EndRunAsync();
            throw;
        }
        finally { _waitingForPlacement = false; files?.Dispose(); }
    }

    private async Task<(NamedPipeServerStream Pipe, Task<int> Exit)> StartBuiltInAsync(ClassroomPluginLaunchFiles files, string name,
        bool prepare, CancellationToken stopping, CancellationToken opening)
    {
        try
        {
            // Only the compiled-in entry point and assets run here. The verified
            // package contributes its online configuration and host browser selection.
            var browser = files.UsesHostWebView2 ? files.BrowserFolder! :
                await ClassroomWebViewRuntime.SelectForPluginAsync(files, RuntimeInformation.ProcessArchitecture, _installedBrowserFolder, opening);
            opening.ThrowIfCancellationRequested();
            return await Task.Run(() =>
            {
                opening.ThrowIfCancellationRequested();
                ClassroomPluginPackage.PrepareBoothData(_boothData);
                var online = files.HasApprovedOnlineSettings ? ConnectionChoice.ReadSettings(Path.GetDirectoryName(files.EntryPoint)!) : null;
                // The signed kit uses online pairing. Only the local desktop needs this HTTP(S) listener.
                var hosted = new BoothHostSettings(ReceiverConfig.UsesAcceptanceProfile && ReceiverConfig.FieldTrial ? null : online,
                    LoopbackOnly: ReceiverConfig.FieldTrial);
                var pipe = ClassroomPluginProcess.CreatePipe(name);
                try
                {
                    var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var thread = new Thread(() =>
                    {
                        try
                        {
                            var options = new VideoBooth.StartupOptions(_boothData, name, null, prepare, browser);
                            exited.TrySetResult(VideoBooth.Program.Run(options, hosted, stopping));
                        }
                        catch (Exception error)
                        {
                            AppLog.Info($"VideoBooth built-in workshop stopped: {error.GetType().Name} (0x{error.HResult:X8}).");
                            exited.TrySetResult(1);
                        }
                    }) { IsBackground = true, Name = "ICeClass VideoBooth" };
                    thread.SetApartmentState(ApartmentState.STA);
                    thread.Start();
                    return (pipe, exited.Task);
                }
                catch { pipe.Dispose(); throw; }
            }, opening);
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            AppLog.Info($"VideoBooth built-in startup failed: {error.GetType().Name} (0x{error.HResult:X8}).");
            throw new InvalidOperationException("内置视频展台未能打开。请重新打开；若仍失败，请用教室端安装包修复 WebView2。", error);
        }
    }

    private static async Task<int> ObserveExitAsync(Process process)
    {
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    private async Task WatchReadinessAsync(NamedPipeServerStream pipe, Task<string?> ready, CancellationToken token)
    {
        try { await ready.WaitAsync(ReadyTimeout, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (TimeoutException)
        {
            await _operations.WaitAsync();
            try
            {
                if (!ReferenceEquals(_pipe, pipe) || ready.IsCompleted || IsStopping) return;
                _busy = true; Publish();
                await EndRunAsync();
                SetMessage(ReadyTimeoutMessage, needsAttention: true);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            { SetMessage(error.Message, needsAttention: true); }
            finally { _busy = false; _operations.Release(); Publish(); }
        }
    }

    private async Task ActivateBoothAsync(Task<PixelRect?>? placement, CancellationToken token)
    {
        var selection = placement is null ? null : await placement.WaitAsync(token);
        if (placement is not null && selection is null) throw new OperationCanceledException(token);
        token.ThrowIfCancellationRequested();
        var process = _child?.Process;
        if (process is { HasExited: false }) AllowSetForegroundWindow(process.Id);
        _waitingForPlacement = false;
        var target = selection is { } bounds ? (object)new { x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height } : new { };
        await CommandAsync("activate", target, token);
        // The host can position the verified AppContainer window above other desktop windows.
        if (process is not null && !process.HasExited)
        {
            process.Refresh();
            PlatformTopmostService.Reassert(process.MainWindowHandle);
        }
    }

    private async Task ListenAsync(NamedPipeServerStream pipe, int processId, Task<int> exited, TaskCompletionSource helloCompletion,
        TaskCompletionSource<string?> readiness, bool prepared, CancellationToken token)
    {
        string? startupFailure = null;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
            handshake.CancelAfter(TimeSpan.FromSeconds(15));
            var connection = pipe.WaitForConnectionAsync(handshake.Token);
            if (await Task.WhenAny(connection, exited) == exited && !connection.IsCompletedSuccessfully)
            {
                handshake.Token.ThrowIfCancellationRequested();
                startupFailure = processId == Environment.ProcessId
                    ? "内置视频展台未能打开，请重新打开视频展台。"
                    : $"展台启动失败：插件在连接前退出（退出码 0x{await exited:X8}）。";
                handshake.Cancel();
            }
            await connection;
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != processId || exited.IsCompleted)
                throw new InvalidDataException("插件连接与启动实例不匹配。");
            var hello = await ClassroomPluginProtocol.ReadAsync(pipe, handshake.Token);
            if (hello.Type != "hello" || hello.Payload.GetProperty("pluginId").GetString() != ClassroomPluginPackage.PluginId ||
                hello.Payload.GetProperty("processId").GetInt32() != processId) throw new InvalidDataException("视频展台插件握手失败。");
            helloCompletion.TrySetResult();
            while (!token.IsCancellationRequested)
            {
                var message = await ClassroomPluginProtocol.ReadAsync(pipe, token);
                if (!ReferenceEquals(_pipe, pipe)) return;
                if (_pending.TryGetValue(message.RequestId, out var response))
                {
                    if (message.Type is not ("ack" or "frame" or "error")) throw new InvalidDataException("插件返回了错误的消息类型。");
                    if (_pending.TryRemove(message.RequestId, out _)) response.TrySetResult(message);
                    continue;
                }
                switch (message.Type)
                {
                    case "ready":
                        Dispatcher.UIThread.Post(() => {
                            if (!ReferenceEquals(_pipe, pipe) || _ready || IsStopping) return;
                            if (!readiness.TrySetResult(null)) return;
                            _ready = true;
                            if (!_waitingForPlacement) { _starting = false; SetMessage("视频展台已打开。"); }
                            Dispatcher.UIThread.Post(() => _ = PrepareBoothCameraAsync(pipe, token), DispatcherPriority.Background);
                        }); break;
                    case "state":
                        if (message.Payload.TryGetProperty("phoneSummary", out var summary))
                        {
                            if (summary.ValueKind == JsonValueKind.String && summary.GetString() is { } line &&
                                IsPhoneSummary(line)) AppLog.Info(line);
                            break;
                        }
                        var text = message.Payload.GetProperty("message").GetString();
                        if (text is not { Length: <= 200 }) throw new InvalidDataException("插件状态无效。");
                        var reportsLaunchFailure = text.StartsWith("展台启动失败：", StringComparison.Ordinal);
                        if (reportsLaunchFailure)
                        {
                            startupFailure = text;
                            var kind = processId == Environment.ProcessId ? "built-in" : "standalone";
                            var code = text.Contains("0x80070005", StringComparison.OrdinalIgnoreCase) ? " (0x80070005)" : "";
                            AppLog.Info($"VideoBooth {kind} failed before ready{code}.");
                        }
                        Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_pipe, pipe)) SetMessage(text, needsAttention: reportsLaunchFailure); }); break;
                    case "page_reset":
                        Dispatcher.UIThread.Post(() => {
                            if (!ReferenceEquals(_pipe, pipe) || IsStopping) return;
                            InvalidateReview();
                            CancelCameraOpenings(pipe);
                            if (_localCapture is { Id: not null } capture && capture.Pipe == pipe) CloseBoothCamera(pipe, capture.Id);
                            SetMessage("展台页面已恢复，请重新选择画面来源。", needsAttention: true);
                        }); break;
                    case "frame_held": case "frame_released": case "remote_selection": case "phone_question_share": case "ppt_authorize":
                    case "review_requested": case "resume_requested": case "review_invalidated": case "question_requested": case "compare_review_requested": case "open_workshop":
                        Dispatcher.UIThread.Post(() => {
                            if (!ReferenceEquals(_pipe, pipe) || IsStopping) return;
                            if (message.Type != "open_workshop" && _installation?.Enabled != true) return;
                            ActionRequested?.Invoke(message.Type, message.Payload);
                        }); break;
                    case "lesson_audio_state":
                        var audio = LessonAudioState.Parse(message.Payload);
                        Dispatcher.UIThread.Post(() => {
                            if (ReferenceEquals(_pipe, pipe) && _ready && !_waitingForPlacement && !IsStopping && _installation?.Enabled == true)
                                LessonAudio?.SetState(audio);
                        });
                        break;
                    case "lesson_audio_pcm":
                        var block = LessonAudioPcm.Parse(message.Payload);
                        Dispatcher.UIThread.Post(() => {
                            if (ReferenceEquals(_pipe, pipe) && _ready && !IsStopping && _installation?.Enabled == true)
                                LessonAudio?.Receive(block);
                        });
                        break;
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
                            else if (_ready && !IsStopping && !_waitingForPlacement)
                            {
                                if (message.Type == "list_cameras") _ = ListBoothCamerasAsync(pipe, cameraId!, token);
                                else _ = OpenBoothCameraAsync(pipe, cameraId!, label, message.Payload, token);
                            }
                        }); break;
                    case "camera_stats":
                        var captureId = message.Payload.GetProperty("id").GetString();
                        var sampleId = message.Payload.GetProperty("sampleId").GetString();
                        if (!Guid.TryParseExact(captureId, "N", out _) || !Guid.TryParseExact(sampleId, "N", out _))
                            throw new InvalidDataException("展台相机诊断请求无效。");
                        Dispatcher.UIThread.Post(() => _ = SampleBoothCameraAsync(pipe, captureId!, sampleId!, token));
                        break;
                    // A late reply belongs to a cancelled command and is deliberately discarded.
                    case "ack": case "frame": case "error": break;
                    default: throw new InvalidDataException("视频展台发送了未知消息。");
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            var authenticated = helloCompletion.Task.IsCompletedSuccessfully;
            helloCompletion.TrySetException(new InvalidOperationException(startupFailure ?? "视频展台连接中断，请关闭展台后重新打开。"));
            var failure = startupFailure ?? "视频展台已停止或连接中断，请重新打开。";
            var hadReady = !readiness.TrySetResult(failure);
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (!ReferenceEquals(_pipe, pipe)) return;
                _ready = false;
                CancelCameraOpenings(pipe);
                // A pending command can hold the operation lock while waiting for its reply.
                foreach (var pending in _pending.Values) pending.TrySetException(new IOException("视频展台连接已结束。"));
                _pending.Clear();

                // StartCoreAsync owns a failed handshake and a placement that hasn't finished opening.
                if (!authenticated || token.IsCancellationRequested || _closingChild) return;
                if (prepared && _starting)
                {
                    if (hadReady) _run?.Cancel();
                    return;
                }

                await _operations.WaitAsync();
                try
                {
                    if (!ReferenceEquals(_pipe, pipe)) return;
                    CloseBoothCamera(pipe);
                    InvalidateReview();
                    // The pipe closes just before the process or built-in window exits.
                    var closedNormally = false;
                    if (startupFailure is null && error is EndOfStreamException && !IsStopping)
                    {
                        try
                        {
                            closedNormally = await exited.WaitAsync(TimeSpan.FromSeconds(2)) == 0;
                        }
                        catch (TimeoutException) { }
                    }
                    await EndRunAsync();
                    if (!IsStopping) SetMessage(closedNormally ? "视频展台已关闭，可以重新打开。" : failure, needsAttention: !closedNormally);
                }
                catch (Exception cleanupError) when (cleanupError is not OutOfMemoryException)
                {
                    SetMessage(cleanupError.Message, needsAttention: true);
                }
                finally { _operations.Release(); }
            });
        }
        finally { await pipe.DisposeAsync(); }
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

    internal Task AuthorizeCameraOpenAsync(object owner, string id, Func<Task<bool>> releaseOther, Func<bool, Task> allow, CancellationToken lifetime) =>
        AuthorizeCameraOpenAsync(owner, id, _ => releaseOther(), (released, _) => allow(released), lifetime);

    internal async Task AuthorizeCameraOpenAsync(object owner, string id, Func<CancellationToken, Task<bool>> releaseOther,
        Func<bool, CancellationToken, Task> allow, CancellationToken lifetime)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(lifetime, deadline.Token);
        var key = (owner, id);
        if (!_cameraOpenings.TryAdd(key, opening)) throw new InvalidOperationException("相机请求已在处理。");
        var entered = false;
        var granted = false;
        var cancellation = opening.Token;
        try
        {
            entered = await _cameraStarts.WaitAsync(TimeSpan.FromSeconds(8), cancellation);
            if (!entered) throw new InvalidOperationException("另一相机仍在开启，请关闭它后重试。");
            cancellation.ThrowIfCancellationRequested();
            var released = await releaseOther(cancellation).WaitAsync(cancellation);
            cancellation.ThrowIfCancellationRequested();
            await allow(released, cancellation).WaitAsync(cancellation);
            granted = true;
            // Wait until getUserMedia settles. A cancelled UI may still receive a track it needs to stop.
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!granted && deadline.IsCancellationRequested && !lifetime.IsCancellationRequested)
                throw new InvalidOperationException("开启摄像头超时，请重试。");
        }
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

    private void CancelCameraOpenings(NamedPipeServerStream pipe)
    {
        foreach (var entry in _cameraOpenings.Where(entry => ReferenceEquals(entry.Key.Owner, pipe)).ToArray())
            entry.Value.Cancel();
    }

    internal async Task<bool> ReleaseBoothCameraAsync(string label, CancellationToken token)
    {
        if (_boothExit is not { IsCompleted: false } exited) return false;
        if (IsStopping)
        {
            try { await exited.WaitAsync(TimeSpan.FromSeconds(5), token); }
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

    private Task StopBoothCaptureAsync(NamedPipeServerStream pipe, string id, CancellationToken token)
    {
        if (_localCapture is not { } active || !ReferenceEquals(active.Pipe, pipe) || active.Id != id) return Task.CompletedTask;
        return active.Stopping ??= StopBoothCaptureCoreAsync(active, token);
    }

    private async Task StopBoothCaptureCoreAsync(BoothCapture active, CancellationToken token)
    {
        try { await active.Camera.StopAsync(token); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            active.Camera.Dispose();
            if (!token.IsCancellationRequested) AppLog.Error("Stop booth camera", error);
        }
        if (ReferenceEquals(_localCapture, active))
            _localCapture = active.Camera.IsDisposed ? null : new(active.Pipe, null, active.Camera);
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
        _localCapture = new(pipe, null, camera);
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
            if (ReferenceEquals(_pipe, pipe) && !IsStopping && !token.IsCancellationRequested)
                await CommandAsync("camera_devices", new { id, devices, error = message }, token);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
        { AppLog.Error("Reply with booth camera devices", error); }
    }

    private async Task PrepareBoothCameraAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        if (token.IsCancellationRequested || !ReferenceEquals(_pipe, pipe) || !_ready || IsStopping) return;
        try { await GetBoothCamera(pipe, token).PrepareAsync(BoothCameraProfile, token); }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException) { AppLog.Error("Prepare booth camera", error); }
    }

    private async Task SampleBoothCameraAsync(NamedPipeServerStream pipe, string id, string sampleId, CancellationToken token)
    {
        if (!_ready || IsStopping || token.IsCancellationRequested || !ReferenceEquals(_pipe, pipe) ||
            _localCapture is not { Id: var captureId } active || captureId != id || !ReferenceEquals(active.Pipe, pipe)) return;
        try
        {
            var stats = await active.Camera.SampleAsync(token);
            if (ReferenceEquals(_localCapture, active) && ReferenceEquals(_pipe, pipe) && !IsStopping)
                await CommandAsync("camera_stats", new { id, sampleId, stats }, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException or System.Runtime.InteropServices.COMException)
        { AppLog.Error("Read booth camera statistics", error); }
    }

    private async Task ReplyBoothCameraErrorAsync(NamedPipeServerStream pipe, string id, string error, CancellationToken token)
    {
        try
        {
            if (ReferenceEquals(_pipe, pipe) && !IsStopping && !token.IsCancellationRequested)
                await CommandAsync("camera_access", new { id, released = false, error }, token);
        }
        catch (Exception failure) when (failure is IOException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
        { AppLog.Error("Reply to booth camera request", failure); }
    }

    private async Task OpenBoothCameraAsync(NamedPipeServerStream pipe, string id, string label, JsonElement request, CancellationToken token)
    {
        async Task Reply(bool released, CancellationToken cancellation, JsonElement? capture = null)
        {
            cancellation.ThrowIfCancellationRequested();
            // The page can settle the camera request before its command acknowledgment arrives.
            if (ReferenceEquals(_pipe, pipe) && !IsStopping && !token.IsCancellationRequested)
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
                cancellation => BoardCameraHost?.ReleaseCameraAsync(label, cancellation) ?? Task.FromResult(false),
                async (released, cancellation) =>
                {
                    if (offer is null) { await Reply(released, cancellation); return; }
                    if (_localCapture is { Id: not null } previous)
                        await StopBoothCaptureAsync(previous.Pipe, previous.Id, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    var camera = GetBoothCamera(pipe, token);
                    _localCapture = new(pipe, id, camera);
                    try
                    {
                        var capture = await camera.StartAsync(BoothCameraProfile, offer, deviceId, cancellation);
                        await Reply(released, cancellation, capture);
                    }
                    catch { CloseBoothCamera(pipe, id); throw; }
                }, token);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            CloseBoothCamera(pipe, id);
            await ReplyBoothCameraErrorAsync(pipe, id, error is OperationCanceledException ? "摄像头切换已中断，请重试。" : error.Message, token);
        }
    }

    internal void InvalidateReview()
    {
        LessonAudio?.Reset();
        ReviewInvalidated?.Invoke();
    }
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
    private void BeginStop()
    {
        _stopRequests++;
        _opening?.Cancel();
        InvalidateReview();
        if (_starting) _run?.Cancel();
        Publish();
    }

    internal async Task StopAsync()
    {
        BeginStop();
        await _operations.WaitAsync();
        _busy = true; Publish();
        try { await StopCoreAsync(); }
        finally { _busy = false; _stopRequests--; _operations.Release(); Publish(); }
    }
    private async Task StopCoreAsync()
    {
        _closingChild = true;
        try
        {
            CloseBoothCamera();
            if (_pipe is { } pipe) CancelCameraOpenings(pipe);
            if (_boothExit is { IsCompleted: false } exited)
            {
                SetMessage("正在停止视频展台…");
                try { await CommandAsync("exit", new { }, CancellationToken.None); }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException) { }
                _run?.Cancel(); _pipe?.Dispose();
                try { await exited.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException) { }
            }
            await EndRunAsync();
        }
        finally { _closingChild = false; _starting = false; _ready = false; Publish(); }
    }

    private async Task EndRunAsync()
    {
        var run = _run;
        var pipe = _pipe;
        _pipe = null;
        _run = null;
        _starting = _ready = _waitingForPlacement = false;
        run?.Cancel();
        run?.Dispose();
        pipe?.Dispose();
        if (pipe is not null) CancelCameraOpenings(pipe);
        CloseBoothCamera();
        if (_boothExit is not { } exited) return;
        _child?.EndJob();
        try { await exited.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { throw new InvalidOperationException("视频展台尚未停止，文件已保留。请关闭展台后重试。"); }
        _boothExit = null;
        _child?.Dispose();
        _child = null;
        _builtInFiles?.Dispose();
        _builtInFiles = null;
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
            ClassroomStyle.Caption("已通过本版教室端的官方组件校验。打开时自动启用，摄像头由你开启。"),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { cancel, install } } } };
        using var cancelled = token.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(false)));
        return await dialog.ShowDialog<bool>(owner);
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; _disposed = true;
        SystemEvents.SessionSwitch -= SessionSwitch; SystemEvents.PowerModeChanged -= PowerChanged;
        LessonAudio?.Dispose();
        await StopAsync();
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
