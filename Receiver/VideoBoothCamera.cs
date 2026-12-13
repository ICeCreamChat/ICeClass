using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace ICeClass.Receiver;

/// <summary>Captures a teacher-selected camera under the classroom app's Windows permissions.</summary>
internal sealed class VideoBoothCamera(Action<string> disconnected, CoreWebView2EnvironmentOptions? environmentOptions = null) : IDisposable
{
    private const string Origin = "https://boothcamera.iceclass.local";
    private const string Page = Origin + "/capture";
    private const string VideoModule = Origin + "/shared.js";
    private static readonly byte[] Content = Encoding.UTF8.GetBytes(Html);
    private readonly CancellationTokenSource _closing = new();
    private readonly SemaphoreSlim _requests = new(1, 1);
    private (string Id, TaskCompletionSource<JsonElement> Reply)? _listing;
    private (string Id, TaskCompletionSource<JsonElement> Reply)? _sampling;
    private CoreWebView2Controller? _controller;
    private IntPtr _parent;
    private (CancellationToken Token, TaskCompletionSource<JsonElement> Answer)? _arming;
    private bool _closed, _startingCapture, _capturing, _enumerationPermission;

    internal bool IsDisposed => _closed;

    internal async Task PrepareAsync(string profile, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _closing.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var cancellation = deadline.Token;
        await _requests.WaitAsync(cancellation);
        try { await GetCoreAsync(profile, cancellation); }
        finally { _requests.Release(); }
    }

    internal async Task<JsonElement> ListDevicesAsync(string profile, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _closing.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var cancellation = deadline.Token;
        await _requests.WaitAsync(cancellation);
        try
        {
            var core = await GetCoreAsync(profile, cancellation);
            // An idle Chromium page needs an origin grant to expose labels and IDs.
            // Use the same private-to-the-booth profile and origin as the explicit capture.
            _enumerationPermission = !_capturing;
            try
            {
                if (_enumerationPermission)
                    await core.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Camera, Origin, CoreWebView2PermissionState.Allow);
                cancellation.ThrowIfCancellationRequested();
                var id = Guid.NewGuid().ToString("N");
                var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                _listing = (id, reply);
                core.PostWebMessageAsJson(JsonSerializer.Serialize(new { listId = id }));
                var result = await reply.Task.WaitAsync(cancellation);
                if (result.TryGetProperty("unlabeled", out var unlabeled) && unlabeled.ValueKind == JsonValueKind.True)
                    throw new InvalidOperationException("无法读取摄像头名称，请检查摄像头权限后刷新。");
                return ReadDevices(result);
            }
            finally
            {
                _listing = null;
                if (_enumerationPermission)
                {
                    try
                    {
                        // Restore the default before any queued start can request camera access.
                        await core.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Camera, Origin, CoreWebView2PermissionState.Default);
                    }
                    catch { Dispose(); throw; }
                    finally
                    {
                        _enumerationPermission = false;
                        if (_closed) CloseController();
                    }
                }
            }
        }
        finally { _requests.Release(); }
    }

    internal async Task<JsonElement> StartAsync(string profile, string offer, string deviceId, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _closing.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(14));
        var cancellation = deadline.Token;
        await _requests.WaitAsync(cancellation);
        try
        {
            _startingCapture = true;
            var core = await GetCoreAsync(profile, cancellation);
            cancellation.ThrowIfCancellationRequested();
            var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _arming = (cancellation, pending);
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new { offer, deviceId }));
            var answer = await pending.Task.WaitAsync(cancellation);
            if (answer.TryGetProperty("error", out var errorName))
                throw new InvalidOperationException(errorName.GetString() switch
                {
                    "NotAllowedError" or "SecurityError" => "Windows 未允许教室端使用摄像头。请在 Windows 隐私设置中允许桌面应用访问摄像头，再试一次。",
                    "NotFoundError" => "没有找到摄像头。接入摄像头后重试。",
                    "NotReadableError" => "无法打开摄像头。请关闭其他使用摄像头的程序后重试。",
                    "OverconstrainedError" => "所选摄像头已不可用，请刷新列表后重新选择。",
                    _ => "教室端未能打开摄像头，请重试。"
                });
            _capturing = true;
            return answer;
        }
        finally
        {
            _startingCapture = false;
            _arming = null;
            _requests.Release();
        }
    }

    internal async Task StopAsync(CancellationToken token)
    {
        if (_closed) return;
        if (!_capturing)
        {
            // Permission or capture may still be pending. Close the page to cancel it.
            if (_startingCapture) Dispose();
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _closing.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        await _requests.WaitAsync(deadline.Token);
        try
        {
            if (_closed || !_capturing) return;
            var core = _controller!.CoreWebView2;
            if (await core.ExecuteScriptAsync("stopCapture()").WaitAsync(deadline.Token) != "true")
                throw new InvalidOperationException("教室端未能停止展台摄像头。");
            _capturing = false;
        }
        finally { _requests.Release(); }
    }

    internal async Task<JsonElement?> SampleAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _closing.Token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
        await _requests.WaitAsync(deadline.Token);
        try
        {
            if (!_capturing || _closed) return null;
            var id = Guid.NewGuid().ToString("N");
            var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _sampling = (id, reply);
            _controller!.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { sampleId = id }));
            return await reply.Task.WaitAsync(deadline.Token);
        }
        finally { _sampling = null; _requests.Release(); }
    }

    private async Task<CoreWebView2> GetCoreAsync(string profile, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_controller is { } existing) return existing.CoreWebView2;
        _parent = CreateWindowEx(0, "STATIC", "", 0x80000000, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_parent == IntPtr.Zero) throw new InvalidOperationException("无法打开教室端摄像头。");
        try { return await OpenCoreAsync(profile, cancellation); }
        catch { Dispose(); throw; }
    }

    private async Task<CoreWebView2> OpenCoreAsync(string profile, CancellationToken cancellation)
    {
        var options = environmentOptions ?? new CoreWebView2EnvironmentOptions("--disable-features=WebRtcHideLocalIpsWithMdns");
        var controller = await ClassroomWebViewRuntime.CreateControllerAsync(_parent, profile, cancellation, environmentOptions: options);
        if (_closed || cancellation.IsCancellationRequested)
        {
            controller.Close();
            throw new OperationCanceledException(cancellation);
        }
        _controller = controller;
        controller.Bounds = new System.Drawing.Rectangle(0, 0, 1, 1);
        var core = controller.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.NavigationStarting += (_, e) => e.Cancel = e.Uri != Page;
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        var recovery = new ICeClass.VideoBooth.BoothBrowserRecovery();
        core.ProcessFailed += (_, e) =>
        {
            if (_closed) return;
            var decision = recovery.OnFailure(e.ProcessFailedKind, Environment.TickCount64);
            System.Diagnostics.Trace.TraceWarning("Booth camera: {0} {1}", e.ProcessFailedKind, decision);
            if (decision == ICeClass.VideoBooth.BoothBrowserRecovery.Decision.Ignore) return;
            if (decision == ICeClass.VideoBooth.BoothBrowserRecovery.Decision.Reload)
            {
                try { core.Reload(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            // A reloaded capture document has lost its camera grant and peer connection.
            ReportDisconnected();
        };
        core.PermissionRequested += (_, e) =>
        {
            if (ClassroomWebViewRuntime.PermissionForThisRequest(e, message => _arming?.Answer.TrySetException(new InvalidOperationException(message))) &&
                _arming is { Token.IsCancellationRequested: false } && !_closed && e.PermissionKind == CoreWebView2PermissionKind.Camera &&
                Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == Origin && uri.UserInfo.Length == 0)
                e.State = CoreWebView2PermissionState.Allow;
        };
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            if (e.Request.Uri == VideoModule && e.ResourceContext == CoreWebView2WebResourceContext.Script)
            {
                var module = typeof(VideoBoothCamera).Assembly.GetManifestResourceStream("ICeClass.VideoBooth.Site.shared.js");
                if (module is not null)
                {
                    e.Response = core.Environment.CreateWebResourceResponse(module, 200, "OK",
                        "Content-Type: text/javascript; charset=utf-8\r\nCache-Control: no-store");
                    return;
                }
            }
            var local = e.Request.Uri == Page;
            e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(local ? Content : []),
                local ? 200 : 403, local ? "OK" : "Forbidden",
                "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nPermissions-Policy: camera=(self), microphone=()\r\nContent-Security-Policy: default-src 'none'; script-src 'self' 'unsafe-inline'; frame-ancestors 'none'");
        };
        core.WebMessageReceived += (_, e) =>
        {
            if (e.Source != Page || _closed) return;
            try
            {
                using var document = JsonDocument.Parse(e.WebMessageAsJson);
                var value = document.RootElement;
                if (value.ValueKind != JsonValueKind.Object) return;
                if (value.TryGetProperty("listId", out var id))
                {
                    if (_listing is { } list && id.ValueKind == JsonValueKind.String && id.GetString() == list.Id)
                        list.Reply.TrySetResult(value.Clone());
                }
                else if (value.TryGetProperty("sampleId", out var sampleId))
                {
                    if (_sampling is { } sample && sampleId.ValueKind == JsonValueKind.String && sampleId.GetString() == sample.Id &&
                        value.TryGetProperty("stats", out var stats)) sample.Reply.TrySetResult(stats.Clone());
                }
                else if (value.TryGetProperty("lost", out var lost) && lost.ValueKind == JsonValueKind.True) ReportDisconnected();
                else _arming?.Answer.TrySetResult(value.Clone());
            }
            catch (JsonException error)
            {
                if (_listing is { } list) list.Reply.TrySetException(error);
                else _arming?.Answer.TrySetException(error);
            }
        };
        // Recover even when a previous process ended before its temporary grant could be cleared.
        await core.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Camera, Origin, CoreWebView2PermissionState.Default);
        cancellation.ThrowIfCancellationRequested();
        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        core.NavigationCompleted += (_, e) => loaded.TrySetResult(e.IsSuccess);
        core.Navigate(Page);
        if (!await loaded.Task.WaitAsync(cancellation)) throw new InvalidOperationException("教室端摄像头页面未能加载。");
        return core;
    }

    private static JsonElement ReadDevices(JsonElement result)
    {
        const string error = "无法读取摄像头列表，请刷新重试。";
        if (!result.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Array || devices.GetArrayLength() > 24)
            throw new InvalidDataException(error);
        foreach (var device in devices.EnumerateArray())
        {
            if (device.ValueKind != JsonValueKind.Object ||
                !device.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= 256 } ||
                !device.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.String || label.GetString() is not { Length: > 0 and <= 256 })
                throw new InvalidDataException(error);
        }
        return devices;
    }

    private void ReportDisconnected()
    {
        if (_closed) return;
        const string message = "教室端摄像头已断开，请重试。";
        var error = new InvalidOperationException(message);
        if (_listing is { } list) list.Reply.TrySetException(error);
        if (_arming?.Answer.TrySetException(error) == true) return;
        disconnected(message);
    }

    // The trusted app pipe exchanges SDP only. A camera offer must target this computer.
    internal static string LocalOffer(string sdp)
    {
        if (sdp.Length is < 32 or > 16_384 || !sdp.StartsWith("v=0", StringComparison.Ordinal))
            throw new InvalidDataException("展台摄像头连接参数无效。");
        var local = NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address).ToHashSet();
        var unscoped = local.Where(address => address.AddressFamily == AddressFamily.InterNetworkV6)
            .Select(address => new IPAddress(address.GetAddressBytes())).ToHashSet();
        var candidates = 0;
        var lines = sdp.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var media = lines.Where(line => line.StartsWith("m=", StringComparison.Ordinal)).ToArray();
        if (media.Length != 1 || !media[0].StartsWith("m=video ", StringComparison.Ordinal) || !lines.Any(line => line.TrimEnd('\r') == "a=recvonly"))
            throw new InvalidDataException("展台摄像头只支持本机视频连接。");
        foreach (var line in lines)
        {
            var fields = line.TrimEnd('\r').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (line.StartsWith("a=candidate:", StringComparison.Ordinal))
            {
                if (fields.Length < 8 || fields[6] != "typ" || fields[7] != "host" || !IsLocal(fields[4]))
                    throw new InvalidDataException("展台摄像头只支持本机视频连接。");
                candidates++;
            }
            else if (line.StartsWith("a=remote-candidates:", StringComparison.Ordinal) ||
                (line.StartsWith("c=", StringComparison.Ordinal) || line.StartsWith("a=rtcp:", StringComparison.Ordinal) && fields.Length > 1) &&
                !(fields.Length >= 3 && (fields[^1] is "0.0.0.0" or "::" || IsLocal(fields[^1]))))
                throw new InvalidDataException("展台摄像头只支持本机视频连接。");
        }
        if (candidates == 0) throw new InvalidDataException("本机摄像头的视频连接未就绪，请重试。");
        return sdp;

        // Browser offers can omit the zone. An explicit zone still has to match a local interface.
        bool IsLocal(string value) => IPAddress.TryParse(value, out var address) && (IPAddress.IsLoopback(address) || local.Contains(address) ||
            address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 && unscoped.Contains(address));
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _closing.Cancel();
        _closing.Dispose();
        _arming?.Answer.TrySetCanceled();
        // A dedicated idle page may still be restoring its profile. No capture is armed there.
        if (!_enumerationPermission) CloseController();
    }

    private void CloseController()
    {
        var controller = _controller;
        _controller = null;
        try { controller?.Close(); }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        { AppLog.Error("Close booth camera WebView", error); }
        finally
        {
            if (_parent != IntPtr.Zero) DestroyWindow(_parent);
            _parent = IntPtr.Zero;
        }
    }

    private const string Html = """
        <!doctype html><meta charset="utf-8"><script type="module">
        import { clearCameraContentHint, preferVideoCodecs, tuneVideoSender, videoStats, withVideoBitrateHints } from './shared.js';
        let started = false, peer, stream;
        // Initialize WebRTC without requesting media or contacting a signaling server.
        try { peer = new RTCPeerConnection(); } catch {}
        function stopCapture() {
          started = false;
          stream?.getTracks().forEach(track => track.stop());
          peer?.close();
          stream = peer = undefined;
          return true;
        }
        window.stopCapture = stopCapture;
        chrome.webview.addEventListener('message', async ({data}) => {
          const send = value => chrome.webview.postMessage(value);
          if (data.listId) {
            try {
              const inputs = (await navigator.mediaDevices.enumerateDevices()).filter(input => input.kind === 'videoinput');
              const devices = inputs.filter(input => input.deviceId && input.deviceId.length <= 256 && input.label.trim()).slice(0,24)
                .map(input => ({id:input.deviceId, label:input.label.trim().slice(0,256)}));
              send({listId:data.listId, devices, unlabeled:inputs.length > 0 && devices.length === 0});
            } catch { send({listId:data.listId}); }
            return;
          }
          if (data.sampleId) {
            const active = peer;
            const stats = await videoStats(active, true);
            const sender = active === peer && active?.getSenders().find(item => item.track?.kind === 'video');
            const parameters = sender ? sender.getParameters() : null;
            const encoding = parameters?.encodings?.[0];
            send({sampleId:data.sampleId, stats:stats && sender ? {
              codec:stats.codec, qualityLimitationReason:stats.qualityLimitationReason,
              frameWidth:stats.frameWidth, frameHeight:stats.frameHeight, h264ProfileLevelId:stats.h264ProfileLevelId,
              implementation:stats.implementation, powerEfficient:stats.powerEfficient,
              contentHint:sender.track.contentHint, degradationPreference:parameters.degradationPreference,
              maxBitrate:encoding?.maxBitrate, maxFramerate:encoding?.maxFramerate,
              scaleResolutionDownBy:encoding?.scaleResolutionDownBy
            } : null});
            return;
          }
          if (started || typeof data.offer !== 'string') return;
          started = true;
          try {
            peer ??= new RTCPeerConnection();
            // A quiet worksheet can leave the local encoder at its low-bandwidth startup size.
            const sdp = withVideoBitrateHints(data.offer);
            try { await peer.setRemoteDescription({type:'offer', sdp}); }
            catch (error) {
              if (sdp === data.offer) throw error;
              await peer.setRemoteDescription({type:'offer', sdp:data.offer});
            }
            const deviceId = data.deviceId ? {exact:data.deviceId} : undefined;
            try {
              stream = await navigator.mediaDevices.getUserMedia({audio:false, video:{
                deviceId, width:{ideal:1920}, height:{ideal:1080}, frameRate:{ideal:30,max:30}
              }});
            } catch(error) {
              if (error?.name !== 'OverconstrainedError') throw error;
              stream = await navigator.mediaDevices.getUserMedia({audio:false, video:deviceId ? {deviceId} : true});
            }
            const track = stream.getVideoTracks()[0];
            function disconnected() {
              if (stream?.getVideoTracks()[0] !== track) return;
              stopCapture();
              send({lost:true});
            }
            track.addEventListener('ended', disconnected, {once:true});
            if (track.readyState !== 'live') { disconnected(); return; }
            clearCameraContentHint(track);
            const sender = peer.addTrack(track, stream);
            const transceiver = peer.getTransceivers().find(item => item.sender === sender);
            if (transceiver) {
              transceiver.direction = 'sendonly';
              preferVideoCodecs(transceiver);
            }
            const tuned = await tuneVideoSender(sender, 10_000_000);
            await peer.setLocalDescription(await peer.createAnswer());
            if (!tuned) await tuneVideoSender(sender, 10_000_000);
            if (peer.iceGatheringState !== 'complete') await new Promise(resolve => {
              const connection = peer;
              const numericHost = /^(?:a=)?candidate:\S+ +\d+ +\S+ +\d+ +(?:(?:\d{1,3}\.){3}\d{1,3}|[\da-f:.]*:[\da-f:.]+(?:%\d+)?) +\d+ +typ host(?:\s|$)/im;
              const timeout = setTimeout(finish, 1800);
              let settle;
              function finish() {
                clearTimeout(timeout);
                clearTimeout(settle);
                connection.removeEventListener('icecandidate', onCandidate);
                connection.removeEventListener('icegatheringstatechange', onState);
                resolve();
              }
              function acceptCandidate(candidate) {
                if (settle === undefined && numericHost.test(candidate)) settle = setTimeout(finish, 120);
              }
              function onCandidate({candidate}) {
                if (candidate === null) finish();
                else acceptCandidate(candidate.candidate);
              }
              function onState() { if (connection.iceGatheringState === 'complete') finish(); }
              connection.addEventListener('icecandidate', onCandidate);
              connection.addEventListener('icegatheringstatechange', onState);
              acceptCandidate(connection.localDescription.sdp);
              onState();
            });
            const actualId = track.getSettings()?.deviceId;
            send({sdp:peer.localDescription.sdp, label:track.label.slice(0,256), canSample:true,
              deviceId:typeof actualId === 'string' && actualId.length > 0 && actualId.length <= 256 ? actualId : undefined});
          } catch(error) {
            stopCapture();
            send({error:error?.name || 'Error'});
          }
        });
        </script>
        """;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int style, string className, string name, uint flags, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
}
