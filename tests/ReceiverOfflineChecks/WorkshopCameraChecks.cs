using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using ICeClass.Receiver;
using Microsoft.Web.WebView2.Core;

internal static partial class WorkshopLifecycleChecks
{
    internal static void RunCamera(string worksheet) => RunOnUiThread(() => CheckCameraAsync(Path.GetFullPath(worksheet)));

    private static async Task CheckCameraAsync(string worksheet)
    {
        var root = Path.Combine(Path.GetTempPath(), "ICeClass-workshop-camera-" + Guid.NewGuid().ToString("N"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(85));
        const string numericIce = "--disable-features=WebRtcHideLocalIpsWithMdns";
        string? disconnected = null;
        using var camera = new VideoBoothCamera(message => disconnected = message, new CoreWebView2EnvironmentOptions(
            $"{numericIce} --use-fake-device-for-media-stream --use-file-for-fake-video-capture=\"{worksheet}\""));
        var viewer = new ClassroomBrowser { EnvironmentOptions = new CoreWebView2EnvironmentOptions(numericIce) };
        var window = new Window { Width = 640, Height = 360, ShowActivated = false, ShowInTaskbar = false, Content = viewer };
        try
        {
            if (!File.Exists(worksheet)) throw new FileNotFoundException("Missing synthetic Y4M input.", worksheet);
            window.Show();
            await viewer.InitializeAsync(Path.Combine(root, "viewer"), deadline.Token);
            var core = viewer.Core!;
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.NavigationCompleted += (_, e) => loaded.TrySetResult(e.IsSuccess);
            core.NavigateToString("<video muted autoplay playsinline style='width:100%;height:100%'></video>");
            if (!await loaded.Task.WaitAsync(deadline.Token)) throw new InvalidOperationException("The camera viewer did not load.");
            async Task<JsonElement> Evaluate(string expression)
            {
                var result = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new
                    { expression, awaitPromise = true, returnByValue = true })).WaitAsync(deadline.Token);
                using var response = JsonDocument.Parse(result);
                if (response.RootElement.TryGetProperty("exceptionDetails", out var error))
                    throw new InvalidOperationException(error.GetProperty("text").GetString());
                return response.RootElement.GetProperty("result").GetProperty("value").Clone();
            }

            var offer = await Evaluate("""
                (async () => {
                  const peer = window.cameraTestPeer = new RTCPeerConnection();
                  const video = document.querySelector('video');
                  peer.ontrack = event => { video.srcObject = event.streams[0] || new MediaStream([event.track]); };
                  const videoReceiver = peer.addTransceiver('video', {direction:'recvonly'});
                  const codecs = RTCRtpReceiver.getCapabilities('video').codecs;
                  const h264 = codec => codec.mimeType === 'video/H264' && codec.sdpFmtpLine?.includes('packetization-mode=1');
                  videoReceiver.setCodecPreferences([...codecs].sort((a, b) => Number(h264(b)) - Number(h264(a))));
                  await peer.setLocalDescription(await peer.createOffer());
                  if (peer.iceGatheringState !== 'complete') await new Promise(resolve => {
                    const done = () => { if (peer.iceGatheringState === 'complete') resolve(); };
                    peer.addEventListener('icegatheringstatechange', done);
                    done();
                  });
                  window.readCameraTest = async () => {
                    const report = await peer.getStats();
                    const frame = [...report.values()].find(item => item.type === 'inbound-rtp' && item.kind === 'video');
                    return frame ? {
                      width: video.videoWidth, height: video.videoHeight, decoded: frame.framesDecoded,
                      dropped: frame.framesDropped, freezes: frame.freezeCount, time: frame.timestamp, bytes: frame.bytesReceived,
                      codec: report.get(frame.codecId)?.mimeType, decoder: frame.decoderImplementation ?? null
                    } : null;
                  };
                  return peer.localDescription.sdp;
                })()
                """);
            var profile = Path.Combine(root, "host");
            var inputs = await camera.ListDevicesAsync(profile, deadline.Token);
            var id = inputs.EnumerateArray().First().GetProperty("id").GetString()!;
            var answer = await camera.StartAsync(profile, VideoBoothCamera.LocalOffer(offer.GetString()!), id, deadline.Token);
            await Evaluate("cameraTestPeer.setRemoteDescription({type:'answer',sdp:" + answer.GetProperty("sdp").GetRawText() + "}).then(() => true)");
            for (var attempt = 0; ; attempt++)
            {
                var state = await Evaluate("readCameraTest()");
                if (state.ValueKind == JsonValueKind.Object && state.GetProperty("width").GetInt32() > 0) break;
                if (attempt >= 80) throw new InvalidOperationException("The host did not deliver decoded camera frames.");
                await Task.Delay(150, deadline.Token);
            }
            await Task.Delay(2500, deadline.Token);
            var before = await Evaluate("readCameraTest()");
            JsonElement final = before;
            for (var i = 0; i < 21; ++i)
            {
                await Task.Delay(1000, deadline.Token);
                final = await Evaluate("readCameraTest()");
                if (final.GetProperty("width").GetInt32() != 1920 || final.GetProperty("height").GetInt32() != 1080)
                    throw new InvalidOperationException($"The decoded loopback resolution fell below 1920x1080 after {i + 1}s: {final}; sender: {await camera.SampleAsync(deadline.Token)}");
            }
            double Delta(string key) => final.GetProperty(key).GetDouble() - before.GetProperty(key).GetDouble();
            var seconds = Delta("time") / 1000;
            var fps = Delta("decoded") / seconds;
            var sender = await camera.SampleAsync(deadline.Token) ?? throw new InvalidOperationException("Missing live camera statistics.");
            Console.WriteLine(JsonSerializer.Serialize(new { seconds, fps, mbps = Delta("bytes") * 8 / seconds / 1_000_000,
                freezes = Delta("freezes"), dropped = Delta("dropped"), receiver = final, sender }));
            if (disconnected is not null || seconds < 20 || fps < 28 || Delta("freezes") != 0 || Delta("dropped") > 2 ||
                final.GetProperty("codec").GetString() != "video/H264" || sender.GetProperty("codec").GetString() != "video/H264" ||
                sender.GetProperty("contentHint").GetString() != "" ||
                sender.GetProperty("degradationPreference").GetString() != "balanced" ||
                sender.GetProperty("frameWidth").GetInt32() != 1920 || sender.GetProperty("frameHeight").GetInt32() != 1080 ||
                (sender.TryGetProperty("scaleResolutionDownBy", out var scale) && scale.GetDouble() != 1) ||
                sender.GetProperty("maxBitrate").GetInt32() != 10_000_000 ||
                sender.GetProperty("maxFramerate").GetInt32() != 30)
                throw new InvalidOperationException("The WebView2 host loopback did not meet the HD configuration or playback targets.");
            await camera.StopAsync(deadline.Token);
            if (await camera.SampleAsync(deadline.Token) is not null) throw new InvalidOperationException("The stopped camera still reports live statistics.");
            Console.WriteLine("PASS real WebView2 host camera loopback, HD playback and release");
        }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        finally
        {
            window.Close();
            ((IClassicDesktopStyleApplicationLifetime)Avalonia.Application.Current!.ApplicationLifetime!).Shutdown(Environment.ExitCode);
        }
    }
}
