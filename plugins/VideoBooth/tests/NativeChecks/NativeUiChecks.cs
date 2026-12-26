using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using ICeClass.VideoBooth;
using ICeClass.VideoBooth.Transport;
using ICeClass.WebViews;

internal static class NativeUiChecks
{
    private static readonly string DirectoryRoot = Path.Combine(Path.GetTempPath(), "ICeClass.VideoBooth.NativeUiChecks", Guid.NewGuid().ToString("N"));

    internal static async Task Run(Form owner)
    {
        Directory.CreateDirectory(DirectoryRoot);
        var architecture = RuntimeInformation.ProcessArchitecture;
        var candidate = Environment.GetEnvironmentVariable(ClassroomWebViewBrowser.FolderVariable) ??
            Path.Combine(AppContext.BaseDirectory, "browser");
        var browser = ClassroomWebViewBrowser.IsCompatible(candidate, architecture) ? Path.GetFullPath(candidate) :
            ClassroomWebViewBrowser.FindEvergreen(architecture) ??
            throw new InvalidOperationException("The native UI checks need a compatible WebView2 runtime.");
        await EarlyProcess("exit", browser);
        await EarlyProcess("disconnect", browser);
        await EarlyProcess("ready-exit", browser);
        await ColdFloatingWindow(owner);
        await WindowGestureChecks.Run(owner);
        await RunHostedWindows(owner);
        await ManagedWindow(owner);
        Console.WriteLine("Isolated native UI artifacts: " + Path.GetFullPath(DirectoryRoot));
    }

    internal static async Task RunHostedWindows(Form owner)
    {
        await HostedWindow(owner, prepared: true);
        await HostedWindow(owner, prepared: false);
    }

    private static async Task EarlyProcess(string mode, string browser)
    {
        var pipeName = "ICeClass.VideoBooth.Early." + Guid.NewGuid().ToString("N");
        using var host = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var accepting = host.WaitForConnectionAsync();
        var executable = Path.Combine(AppContext.BaseDirectory, "ICeClass.VideoBooth.exe");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory };
        start.ArgumentList.Add("--data"); start.ArgumentList.Add(Path.Combine(DirectoryRoot, "early-" + mode));
        start.ArgumentList.Add("--iceclass-pipe"); start.ArgumentList.Add(pipeName);
        start.ArgumentList.Add("--browser-folder"); start.ArgumentList.Add(browser);
        start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        start.Environment[ClassroomWebViewBrowser.FolderVariable] = Path.Combine(DirectoryRoot, "unexpected-browser");
        start.Environment[ClassroomWebViewBrowser.ProfileVariable] = Path.Combine(DirectoryRoot, "unexpected-profile");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start new native executable.");
        try
        {
            var exited = process.WaitForExitAsync();
            if (await Task.WhenAny(accepting, exited).WaitAsync(TimeSpan.FromSeconds(12)) == exited)
                throw new InvalidOperationException($"Native executable exited before connecting in {mode} (code {process.ExitCode}).");
            await accepting.WaitAsync(TimeSpan.FromSeconds(12));
            var hello = await IceClassProtocol.ReadAsync(host, default).WaitAsync(TimeSpan.FromSeconds(12));
            Program.Expect(hello?.GetProperty("type").GetString() == "hello" && hello.Value.GetProperty("payload").GetProperty("processId").GetInt32() == process.Id, "real new executable sends early verified hello: " + mode);
            if (mode == "ready-exit")
            {
                var gotReady = false;
                using var readyDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                while (await IceClassProtocol.ReadAsync(host, readyDeadline.Token) is { } message)
                    if (message.GetProperty("type").GetString() == "ready") { gotReady = true; break; }
                Program.Expect(gotReady, "real new executable loads complete new page and reports managed ready");
            }
            if (mode is "exit" or "ready-exit")
            {
                var id = Guid.NewGuid().ToString("N");
                await host.WriteAsync(IceClassProtocol.Encode("exit", new { }, id)); await host.FlushAsync();
                var gotAck = false;
                while (await IceClassProtocol.ReadAsync(host, default).WaitAsync(TimeSpan.FromSeconds(10)) is { } message)
                {
                    if (mode == "exit") Program.Expect(message.GetProperty("type").GetString() != "ready", "early exit never reports page ready");
                    if (message.GetProperty("requestId").GetString() == id) { gotAck = message.GetProperty("type").GetString() == "ack"; break; }
                }
                Program.Expect(gotAck, mode == "exit" ? "exit before browser creation acknowledges exact request ID" : "real new executable acknowledges managed exit after page ready");
            }
            else host.Dispose();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Program.Expect(process.ExitCode == 0, "early " + mode + " releases startup and exits within host deadline");
        }
        finally
        {
            // A failed assertion must not leave this test-owned process alive.
            if (!process.HasExited) { host.Dispose(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
        }
    }

    private static async Task ColdFloatingWindow(Form owner)
    {
        var work = Screen.FromControl(owner).WorkingArea;
        var selection = new Rectangle(work.Left + work.Width / 8, work.Top + work.Height / 8,
            work.Width / 2, work.Height * 3 / 4);
        await using var server = await Task.Run(() => BoothServer.Start(Path.Combine(DirectoryRoot, "cold-float")));
        using var window = new WorkbenchForm(server, floatingBounds: selection);
        window.Show(owner);
        await window.Initialized.WaitAsync(TimeSpan.FromSeconds(35));
        Program.Expect(window.TopMost && window.FormBorderStyle == FormBorderStyle.None && window.Bounds == selection && window.ClientSize == window.Size,
            "cold launch uses the exact selected screen rectangle for a borderless topmost float");
        Program.Expect(window.Browser.Visible && await window.Browser.CoreWebView2.ExecuteScriptAsync("document.body.classList.contains('floating') && !document.getElementById('video').srcObject") == "true",
            "the first visible booth page is floating and awaits a teacher camera action");
        Program.Expect(window.Browser.Bounds == window.ClientRectangle &&
            await window.Browser.CoreWebView2.ExecuteScriptAsync("""
                (() => {
                    const stage = document.getElementById('stage'), bounds = stage.getBoundingClientRect();
                    const style = getComputedStyle(stage);
                    return bounds.x === 0 && bounds.y === 0 && bounds.width === innerWidth && bounds.height === innerHeight
                        && style.borderWidth === '0px' && style.borderRadius === '0px';
                })()
                """) == "true", "the packaged WebView layout fills the selected window without an inner frame");
        window.Close(); await Wait(() => Task.FromResult(window.IsDisposed));
    }

    private static async Task HostedWindow(Form owner, bool prepared)
    {
        var directory = Path.Combine(DirectoryRoot, prepared ? "prepared-data" : "hosted-data");
        string origin;
        await using (var initialServer = await Task.Run(() => BoothServer.Start(directory)))
        {
            origin = new Uri(initialServer.DesktopUrl).GetLeftPart(UriPartial.Authority);
            using var seed = new WorkbenchForm(initialServer, hostCamera: true);
            await seed.InitializeBrowser();
            await seed.Initialized;
            await seed.Browser.CoreWebView2.ExecuteScriptAsync("""
                localStorage.setItem('iceclass.video-booth.camera-preferences', JSON.stringify([
                    {id:'previous-usb',label:'USB 高拍仪',rotation:90,mirrored:true}
                ]))
                """);
            seed.Close();
            await Wait(() => Task.FromResult(seed.IsDisposed));
        }
        await using var server = await Task.Run(() => BoothServer.Start(directory));
        Program.Expect(new Uri(server.DesktopUrl).GetLeftPart(UriPartial.Authority) == origin,
            "restarting the server reuses the loopback origin and its saved camera preferences");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var token = deadline.Token;
        var pipeName = "ICeClass.VideoBooth.Placement." + Guid.NewGuid().ToString("N");
        using var host = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var accepting = host.WaitForConnectionAsync(token);
        var connecting = IceClassPipeClient.Connect(pipeName);
        await accepting;
        var cameraLists = new Queue<JsonElement>();
        async Task<JsonElement> Read(string type, string? request = null)
        {
            if (type == "list_cameras" && cameraLists.TryDequeue(out var queued)) return queued;
            while (await IceClassProtocol.ReadAsync(host, token) is { } message)
            {
                var incoming = message.GetProperty("type").GetString();
                if (incoming == "camera_requested" && type != incoming)
                    throw new InvalidOperationException("The hosted window requested capture before the teacher started.");
                if (incoming == "error" && request is not null && message.GetProperty("requestId").GetString() == request)
                    throw new InvalidOperationException(message.GetProperty("payload").GetProperty("message").GetString());
                if (incoming == type && (request is null || message.GetProperty("requestId").GetString() == request))
                    return message.GetProperty("payload");
                if (incoming == "list_cameras")
                {
                    if (type == "ready") throw new InvalidOperationException("Camera preference listing preceded readiness.");
                    cameraLists.Enqueue(message.GetProperty("payload"));
                }
            }
            throw new InvalidOperationException("The booth closed before sending " + type);
        }
        async Task Command(string type, object payload)
        {
            var id = Guid.NewGuid().ToString("N");
            await host.WriteAsync(IceClassProtocol.Encode(type, payload, id), token);
            await Read("ack", id);
        }
        await Read("hello");
        using var client = await connecting;
        using var window = new WorkbenchForm(directory, Task.FromResult(server), client, null, hostCamera: true, prepareFloat: prepared);
        Task<string> Script(string code) => window.Browser.CoreWebView2.ExecuteScriptAsync(code);
        var ready = Read("ready");
        if (prepared) await window.InitializeBrowser();
        else window.Show(owner);
        await ready;

        if (prepared)
        {
            Program.Expect(!window.Visible && await Script("!document.getElementById('refreshDevices').hasAttribute('aria-disabled')") == "true",
                "hidden preparation readies the WebView without listing cameras");
            var work = Screen.FromControl(owner).WorkingArea;
            await Command("activate", new { x = work.X + 8, y = work.Y + 8, width = work.Width / 2, height = work.Height * 3 / 4 });
            Program.Expect(window.Visible && window.TopMost && window.FormBorderStyle == FormBorderStyle.None &&
                await Script("document.activeElement.id === 'startCamera' && !document.activeElement.disabled && !document.getElementById('video').srcObject") == "true",
                "hosted placement focuses the camera action and waits before requesting capture");
        }
        var devices = new[] { new { id = "front", label = "内置摄像头" }, new { id = "usb", label = "USB 高拍仪" } };
        var listing = await Read("list_cameras");
        await Command("camera_devices", new { id = listing.GetProperty("id").GetString(), devices });
        Program.Expect(await Script("document.getElementById('cameraSelect').value === 'usb' && document.getElementById('startCamera').title === '打开 USB 高拍仪' && !document.getElementById('video').srcObject") == "true",
            prepared ? "placed window restores the saved USB selection without capture" : "workbench restores the saved USB selection after ready without capture");
        async Task CheckPhoneSummary(string? command, string reason)
        {
            await Script("""
                (() => {
                  const originalStop = window.booth.stop;
                  window.booth.stop = options => {
                    window.booth.stop = originalStop;
                    const result = originalStop(options);
                    return options?.returnPhoneSummary ? { phoneSummary: { event: options.reason, route: 'lan', width: 640, height: 480,
                      ...(options.reason === 'close' ? { availKbps: 312.5, recoveries: 2, room: 'fixture-private' } : {}) } } : result;
                  };
                })();
                """);
            var commandId = command is null ? null : Guid.NewGuid().ToString("N");
            if (command is not null) await host.WriteAsync(IceClassProtocol.Encode(command, new { }, commandId!), token);
            else window.Close();
            var reported = false;
            while (true)
            {
                var item = await IceClassProtocol.ReadAsync(host, token)
                    ?? throw new InvalidOperationException("The booth closed before reporting the phone summary.");
                var type = item.GetProperty("type").GetString();
                var payload = item.GetProperty("payload");
                if (type == "state" && payload.TryGetProperty("phoneSummary", out var summary))
                {
                    Program.Expect(!reported && !payload.TryGetProperty("message", out _) && summary.GetString() ==
                        $"VideoBooth phone {reason} route=lan resolution=640x480 fpsAvg=- fpsMin=- sourceFps=- senderFps=- mbps=- freezes=- freezeSeconds=- limit=-" +
                        (reason == "close" ? " availKbps=312.5 recoveries=2" : ""),
                        $"{command ?? "window close"} sends a fixed-format, log-only phone summary");
                    if (commandId is null) return;
                    reported = true;
                }
                if (item.GetProperty("requestId").GetString() != commandId) continue;
                Program.Expect(type == "ack" && reported, $"{command} forwards the phone summary before acknowledging (received {type})");
                return;
            }
        }
        if (!prepared)
        {
            await CheckPhoneSummary("stop", "stop");
            await CheckPhoneSummary("exit", "close");
            await Wait(() => Task.FromResult(window.IsDisposed));
            return;
        }
        await Script("document.getElementById('chooseCamera').click()");
        listing = await Read("list_cameras");
        await Command("camera_devices", new { id = listing.GetProperty("id").GetString(), devices });
        await Script("document.getElementById('refreshDevices').click()");
        listing = await Read("list_cameras");
        await Command("camera_devices", new { id = listing.GetProperty("id").GetString(), devices });
        Program.Expect(await Script("document.getElementById('cameraSelect').options.length === 3 && !document.getElementById('connectCamera').disabled") == "true",
            "enumeration and refresh leave the hosted camera idle");
        await Script("document.getElementById('cameraSelect').value='usb'; document.getElementById('connectCamera').click()");
        var capture = await Read("camera_requested");
        Program.Expect(capture.GetProperty("deviceId").GetString() == "usb" && capture.GetProperty("label").GetString() == "USB 高拍仪" &&
            capture.GetProperty("offer").GetString()!.Contains("a=recvonly", StringComparison.Ordinal),
            "manual start asks the host for the selected USB device");
        await Script("window.booth.cameraStats = ({ stats }) => { window.testSenderWidth = stats.frameWidth; return {}; };");
        await Command("camera_stats", new { id = capture.GetProperty("id").GetString(), sampleId = Guid.NewGuid().ToString("N"), stats = new { frameWidth = 1920 } });
        Program.Expect(await Script("window.testSenderWidth") == "1920", "native hosted camera stats reach desktop diagnostics");
        await CheckPhoneSummary(null, "close");
        await Wait(() => Task.FromResult(window.IsDisposed));
    }

    private static async Task ManagedWindow(Form owner)
    {
        var pipeName = "ICeClass.VideoBooth.NativeChecks." + Guid.NewGuid().ToString("N");
        using var host = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var accepting = host.WaitForConnectionAsync();
        var connecting = IceClassPipeClient.Connect(pipeName);
        await accepting;
        var messages = Channel.CreateUnbounded<JsonElement>();
        _ = Task.Run(async () =>
        {
            try { while (await IceClassProtocol.ReadAsync(host, default) is { } message) await messages.Writer.WriteAsync(message); }
            catch (Exception error) when (error is IOException or ObjectDisposedException) { }
            finally { messages.Writer.TryComplete(); }
        });
        async Task<JsonElement> Next() => await messages.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        using var client = await connecting;
        var hello = await Next();
        Program.Expect(hello.GetProperty("type").GetString() == "hello" && hello.GetProperty("payload").GetProperty("processId").GetInt32() == Environment.ProcessId, "managed hello precedes new window and media server");
        var directory = Path.Combine(DirectoryRoot, "managed-data");
        await using var server = await Task.Run(() => BoothServer.Start(directory));
        using var window = new WorkbenchForm(server, client);
        window.Show(owner);
        await window.Initialized.WaitAsync(TimeSpan.FromSeconds(35));
        async Task<string> Script(string code) => await window.Browser.CoreWebView2.ExecuteScriptAsync(code);
        var ready = await Next();
        Program.Expect(ready.GetProperty("type").GetString() == "ready" && await Script("window.booth.ready && new URLSearchParams(location.search).get('managed')==='1'") == "true", "ready follows actual new CSS/modules/API and synchronous booth contract");
        Program.Expect(await Script("document.title === '视频展台' && document.querySelectorAll('video').length === 1 && !document.getElementById('video').srcObject") == "true", "new branded page loads with one idle video and no startup camera");
        Program.Expect(!Directory.Exists(Path.Combine(directory, "managed-preparation")) && !File.Exists(Path.Combine(directory, "hotspot.json")), "ordinary open creates neither phone identity nor hotspot");
        Program.Expect(!window.IsTrustedDesktop(server.DesktopUrl) && !window.IsTrustedDesktop("file:///c:/windows/win.ini") && !window.IsTrustedDesktop(server.DesktopUrl + "&managed=1&other=1"), "trusted desktop requires exact managed URL and rejects files/modified query");
        long generation = 0;
        async Task<JsonElement> Event(string type)
        {
            for (var n = 0; n < 50; n++)
            {
                var item = await Next();
                if (item.GetProperty("payload").TryGetProperty("generation", out var next)) generation = next.GetInt64();
                if (item.GetProperty("type").GetString() == type) return item;
            }
            throw new InvalidOperationException("Missing event " + type);
        }
        async Task<JsonElement> Command(string type, object? value = null, string? requestId = null)
        {
            var id = requestId ?? Guid.NewGuid().ToString("N");
            var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(value ?? new { }))!;
            if (type is "freeze_frame" or "review_state" or "resume" && !payload.ContainsKey("generation")) payload["generation"] = JsonSerializer.SerializeToElement(generation);
            await host.WriteAsync(IceClassProtocol.Encode(type, payload, id)); await host.FlushAsync();
            for (var n = 0; n < 50; n++)
            {
                var item = await Next();
                if (item.GetProperty("payload").TryGetProperty("generation", out var next)) generation = next.GetInt64();
                if (item.GetProperty("requestId").GetString() == id) return item;
            }
            throw new InvalidOperationException("No command reply " + type);
        }
        static bool Is(JsonElement message, string type) => message.GetProperty("type").GetString() == type;
        Program.Expect(Is(await Command("freeze_frame"), "error"), "idle native freeze rejects missing live frame");
        Program.Expect(Is(await Command("arbitrary_command"), "error"), "unknown native command rejected");
        var duplicate = Guid.NewGuid().ToString("N");
        Program.Expect(Is(await Command("activate", requestId: duplicate), "ack") && Is(await Command("activate", requestId: duplicate), "error"), "native command ID preserved and duplicates rejected");
        var defaultBounds = window.Bounds;
        var workArea = Screen.FromControl(window).WorkingArea;
        var defaultDpi = window.DeviceDpi / 96d;
        var defaultSize = new Size((int)Math.Round(580 * defaultDpi), (int)Math.Round(440 * defaultDpi));
        Program.Expect(window.TopMost && defaultBounds == new Rectangle(workArea.X + (workArea.Width - defaultSize.Width) / 2,
            workArea.Y + (workArea.Height - defaultSize.Height) / 2, defaultSize.Width, defaultSize.Height),
            "managed launch without a selection centers a 580 by 440 DIP topmost float");
        Program.Expect(await Script("document.activeElement?.id === 'startCamera' && !document.querySelector('#floatWindow,#restoreWindow') && !window.booth.setFloating") == "true",
            "the float focuses Start and has no window mode switch");
        await Script("document.getElementById('minimizeWindow').click()");
        await Wait(() => Task.FromResult(window.WindowState == FormWindowState.Minimized));
        Program.Expect(Is(await Command("activate"), "ack") && window.WindowState == FormWindowState.Normal && window.TopMost &&
            window.Bounds == defaultBounds && await Script("document.activeElement?.id === 'startCamera'") == "true",
            "recalling the minimized float preserves its default bounds and Start focus");
        await Script("""
            (()=>{
              const canvas=document.createElement('canvas');canvas.width=320;canvas.height=180;
              const context=canvas.getContext('2d');let count=0;
              function draw(){
                if(window.__nextWork){
                  context.fillStyle='white'; context.fillRect(0,0,320,180);
                  context.fillStyle='#203954'; context.font='bold 23px sans-serif'; context.fillText('3 + 2 = 5',103,98);
                  return;
                }
                context.fillStyle='#ee2020';context.fillRect(0,0,160,180);context.fillStyle='#2020ee';context.fillRect(160,0,160,180);context.fillStyle='white';context.font='15px sans-serif';context.fillText('SYNTHETIC VIDEO',25,32);context.fillRect(20+(count++%80),50,5,5);
              }
              draw();const stream=canvas.captureStream(24);const timer=setInterval(draw,40);
              const track=stream.getVideoTracks()[0];const stop=track.stop.bind(track);track.stop=()=>{clearInterval(timer);stop();};
              Object.defineProperty(track, 'label', { value: '合成 USB 摄像头' });
              navigator.mediaDevices.enumerateDevices=async()=>[
                {kind:'videoinput',deviceId:'synthetic-usb',label:track.label}
              ];
              window.__synthetic=stream;navigator.mediaDevices.getUserMedia=async()=>stream;
              document.getElementById('startCamera').click();
            })()
            """);
        var cameraRequest = await Event("camera_requested");
        Program.Expect(await Script("!document.getElementById('video').srcObject") == "true",
            "managed capture waits for the classroom camera handoff");
        Program.Expect(Is(await Command("camera_access", new { id = cameraRequest.GetProperty("payload").GetProperty("id").GetString(), released = true }), "ack"),
            "the exact managed camera request can be granted");
        await Wait(async () => await Script("document.getElementById('video').videoWidth===320 && !document.getElementById('requestReview').disabled") == "true");
        foreach (var width in new[] { 580, 360 })
        {
            var physicalWidth = (int)Math.Round(width * defaultDpi);
            var placementSize = new { x = defaultBounds.X, y = defaultBounds.Y, width = physicalWidth, height = defaultBounds.Height };
            Program.Expect(Is(await Command("activate", placementSize), "ack") && window.Width == physicalWidth,
                $"real WebView2 places the {width} DIP fixture");
            var pictureBounds = window.Bounds;
            await Script("document.getElementById('moreButton').click();document.getElementById('sourceButton').click()");
            await Wait(async () => await Script($$"""
                (() => {
                  const stats = document.getElementById('sourceStats');
                  const rect = stats.getBoundingClientRect(), panel = stats.parentElement.getBoundingClientRect();
                  const style = getComputedStyle(stats);
                  return !stats.hidden && /^电脑 \/ USB · 320×180 · [\d.]+\s+fps$/.test(stats.textContent) &&
                    innerWidth === {{width}} && devicePixelRatio * 96 === {{window.DeviceDpi}} &&
                    rect.bottom <= Math.min(panel.bottom, innerHeight) && rect.right <= Math.min(panel.right, innerWidth) &&
                    style.fontFamily === getComputedStyle(document.documentElement).fontFamily && style.fontWeight === '400' &&
                    style.fontSize === '12px' && style.whiteSpace === 'nowrap';
                })()
                """) == "true");
            await WaitForWebViewSize(window);
            Program.Expect(window.Width == pictureBounds.Width,
                $"{window.DeviceDpi} DPI native WebView2 shows the source stats within the {width} DIP window ({window.ClientSize})");
            await Script("document.getElementById('closeSource').click()");
            await Wait(() => Task.FromResult(window.Bounds == pictureBounds));
        }
        Program.Expect(Is(await Command("activate"), "ack"), "the fixture restores the original placement after checking source stats");
        await CheckLivePictureEdges(window);
        await Script("document.getElementById('rotateVideo').click()");
        await CheckLivePictureEdges(window, quarterTurn: true);
        await Script("for (let turn = 0; turn < 3; turn++) document.getElementById('rotateVideo').click()");
        await Wait(() => Task.FromResult(MatchesAspect(window.Size, 16d / 9)));
        await Script("document.getElementById('toggleControls').click()");
        await Script("document.getElementById('requestReview').click()");
        var held = await Event("frame_held");
        var reviewRequest = await Event("review_requested");
        Program.Expect(held.GetProperty("payload").GetProperty("capturedAt").GetInt64() ==
            reviewRequest.GetProperty("payload").GetProperty("heldAnswer").GetProperty("capturedAt").GetInt64(),
            "direct review binds the held frame before contacting the host");
        var frame = await Command("freeze_frame", new { acceptHeldFrame = true });
        if (Is(frame, "error") && frame.GetProperty("payload").TryGetProperty("message", out var errorMessage))
            throw new InvalidOperationException("Native freeze failed: " + errorMessage.GetString());
        Program.Expect(Is(frame,"frame"), "real synchronous WebView2 freeze returns frame instead of Promise empty object");
        var payload = frame.GetProperty("payload"); var firstGeneration = payload.GetProperty("generation").GetInt64();
        Program.Expect(payload.GetProperty("width").GetInt64() == 320 && payload.GetProperty("height").GetInt64() == 180
            && payload.GetProperty("capturedAt").GetInt64() > 0 && firstGeneration == generation
            && payload.GetProperty("processEpoch").GetInt64() == held.GetProperty("payload").GetProperty("workItemId").GetInt64()
            && payload.GetProperty("rotation").GetInt64() == 0 && !payload.GetProperty("mirrored").GetBoolean(), "frame fields and normalized integer timestamps/generation traverse native pipe");
        using (var bytes = new MemoryStream(Convert.FromBase64String(payload.GetProperty("dataUrl").GetString()!.Split(',')[1])))
        using (var image = new Bitmap(bytes))
            Program.Expect(image.GetPixel(120,100).R > 200 && image.GetPixel(240,100).B > 200, "exported PNG contains actual synthetic video pixels");
        var expectedPng = JsonSerializer.Serialize(payload.GetProperty("dataUrl").GetString());
        await Wait(async () => await Script("(() => { const image = document.getElementById('frozenFrame'); " +
            $"return !image.hidden && image.complete && image.naturalWidth === 320 && image.getAttribute('src') === {expectedPng}; }})()") == "true");
        Program.Expect(true, "displayed fixed image exactly matches pipe PNG");
        Program.Expect(Is(await Command("review_state", new { state="complete", verdict="incorrect", strength="步骤清晰。", nextStep="请检查定义域。", knowledgePoints=new[]{"定义域"} }), "ack")
            && JsonSerializer.Deserialize<string>(await Script("document.getElementById('reviewTitle').textContent")) == "有需修正的地方", "native review result updates actual page");
        var area = Screen.FromControl(owner).WorkingArea;
        var placement = new { x = area.Left + 32, y = area.Top + 56, width = area.Width / 2, height = area.Height * 2 / 3 };
        Program.Expect(Is(await Command("activate", placement), "ack"), "the host can open a live booth as a float from the ring");
        await Wait(async () => window.TopMost && await Script("document.body.classList.contains('floating')") == "true");
        Program.Expect(FitsWithin(window.Bounds, new Rectangle(placement.x, placement.y, placement.width, placement.height), 16d / 9),
            "a running booth centers the fitted picture within the new selection");
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape'}))");
        await Wait(() => Task.FromResult(window.WindowState == FormWindowState.Minimized));
        // Stay minimized past the visible frame-stall threshold.
        await Task.Delay(TimeSpan.FromSeconds(3));
        var resized = new { x = placement.x + 12, y = placement.y, width = placement.width + 30, height = placement.height - 24 };
        Program.Expect(Is(await Command("activate", resized), "ack") && window.WindowState == FormWindowState.Normal && window.TopMost
            && FitsWithin(window.Bounds, new Rectangle(resized.x, resized.y, resized.width, resized.height), 16d / 9)
            && await Script("document.getElementById('video').srcObject === window.__synthetic && window.__synthetic.active && !document.getElementById('frozenFrame').hidden") == "true",
            "the ring recalls the same minimized window, camera and review frame");
        Program.Expect(Is(await Command("activate"), "ack") && window.TopMost && FitsWithin(window.Bounds, defaultBounds, 16d / 9),
            "activate without placement fits the retained frame within the centered default bounds");
        var dpiScale = window.DeviceDpi / 96d;
        Program.Expect(window.TopMost && window.ClientSize == window.Size && MatchesAspect(window.Size, 16d / 9),
            "the topmost window client occupies the entire native picture frame");
        var widthBeforeResize = window.Width;
        await Script("document.getElementById('resizeGrip').dispatchEvent(new KeyboardEvent('keydown',{key:'ArrowLeft'}))");
        await Wait(() => Task.FromResult(window.Width == widthBeforeResize - (int)Math.Round(16 * dpiScale)));
        Program.Expect(MatchesAspect(window.Size, 16d / 9), "the WebView keyboard resize keeps the native picture proportion");
        // Keep the physical pointer checks away from floating tools near the screen center.
        Program.Expect(Is(await Command("activate", new { x = area.Left + 92, y = area.Top + 100, width = window.Width, height = window.Height }), "ack"),
            "the native resize fixture uses the same picture size near the upper left");
        await CheckNativeResize(owner, window, 16d / 9);
        await WaitForWebViewSize(window);
        await Wait(async () => await Script("document.getElementById('stage').classList.contains('fills-picture')") == "true");
        Console.WriteLine("DPI/layout: " + window.DeviceDpi + ", " + window.ClientSize + ", " + await Script("({width:innerWidth,height:innerHeight,dpr:devicePixelRatio})"));
        const string narrowLayout = """
            (() => {
                const stage = document.getElementById('stage'), bounds = stage.getBoundingClientRect();
                const style = getComputedStyle(stage), tolerance = 1 / devicePixelRatio;
                const controls = ['minimizeWindow', 'closeWindow', 'resumeReview', 'stopVideo', 'resizeGrip'].map(id => {
                    const control = document.getElementById(id), rect = control.getBoundingClientRect();
                    return { id, hidden: control.hidden, rect: rect.toJSON() };
                });
                const valid = controls.every(({hidden, rect}) => !hidden && rect.width >= 44 && rect.height >= 44 &&
                    rect.left >= 0 && rect.right <= innerWidth + tolerance && rect.top >= 0 && rect.bottom <= innerHeight + tolerance);
                return bounds.x === 0 && bounds.y === 0 && Math.abs(bounds.width - innerWidth) <= tolerance
                    && Math.abs(bounds.height - innerHeight) <= tolerance
                    && style.borderWidth === '0px' && style.borderRadius === '0px' && valid
                    ? true : { bounds: bounds.toJSON(), border: style.borderWidth, radius: style.borderRadius, controls };
            })()
            """;
        var layout = await Script(narrowLayout);
        Program.Expect(layout == "true", "the fitted native WebView stays borderless and keeps its 44px controls: " + layout);
        await Script("document.getElementById('resumeReview').click()"); await Event("resume_requested");
        Program.Expect(Is(await Command("resume"),"ack"), "native host resume after teacher resume is idempotent");
        await Script("document.activeElement?.blur()");
        Cursor.Position = new Point(window.Right + 8, window.Bottom + 8);
        await Wait(async () => await Script("document.body.classList.contains('controls-collapsed')") == "true");
        await Wait(async () => await Script("""
            (() => {
                const toggle = document.getElementById('toggleControls'), rect = toggle.getBoundingClientRect();
                const hint = getComputedStyle(toggle, '::before');
                return rect.width >= 44 && rect.height >= 44 && Math.abs(rect.x + rect.width / 2 - innerWidth / 2) <= 1
                    && hint.width === '36px' && hint.height === '4px' && hint.opacity === '0'
                    && toggle.getAttribute('aria-label') === '显示展台工具栏'
                    && !document.getElementById('toolbar').inert
                    && ['requestReview', 'pauseVideo', 'stopVideo', 'listenLesson', 'moreButton'].every(id => {
                        const button = document.getElementById(id), box = button.getBoundingClientRect();
                        return box.width >= 44 && box.height >= 44 && !button.disabled
                            && button.contains(document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2));
                    });
            })()
            """) == "true");
        Program.Expect(true, "compact toolbar keeps freeze, review and stop directly accessible alongside the 44px wake target");
        await CheckLivePictureEdges(window);
        await Script("document.getElementById('video').click()");
        Program.Expect(await Script("!document.body.classList.contains('controls-collapsed') && !document.getElementById('toolbar').inert") == "true",
            "tapping the native canvas restores the full tool layer");
        await Script("document.getElementById('moreButton').click(); document.getElementById('selectFocus').click()");
        Program.Expect(await Script("!document.getElementById('focusBox').hidden && document.activeElement.id === 'focusBox'") == "true",
            "keyboard focus action holds a frame and exposes the selection");
        await Script("document.getElementById('requestReview').click()"); await Event("review_requested");
        Program.Expect(Is(await Command("freeze_frame",new { generation=firstGeneration }),"error")
            && Is(await Command("review_state",new { generation=firstGeneration,state="complete",verdict="correct",strength="旧结论",knowledgePoints=new[]{"定义域"} }),"error")
            && Is(await Command("resume",new { generation=firstGeneration }),"error"), "native commands reject old generation freeze/result/resume against actual page");
        Program.Expect(Is(await Command("freeze_frame", new { acceptHeldFrame = true }), "error"), "incompatible host cannot silently omit an explicit focus");
        var selected = await Command("freeze_frame", new { acceptHeldFrame = true, supportsReviewContext = true });
        Program.Expect(Is(selected, "frame") && selected.GetProperty("payload").TryGetProperty("focus", out var cropArea)
            && cropArea.GetProperty("x").GetInt32() == 80 && cropArea.GetProperty("y").GetInt32() == 45
            && cropArea.GetProperty("width").GetInt32() == 160 && cropArea.GetProperty("height").GetInt32() == 90,
            "the same held 320x180 crop survives real WebView2 and IPC after stale commands were rejected");
        Program.Expect(Is(await Command("review_state", new {state="complete", verdict="incorrect",
            strength="等式左边已经列出。", nextStep="注意加号。", knowledgePoints=new[]{"加法"} }), "ack"),
            "a focused ordinary review can finish before a teacher saves the sample");
        await Script("""
            window.__more = id => {
                for (const key of ['moreButton', 'comparisonTools', id]) document.getElementById(key).click();
            };
            window.__more('sampleSave');
            window.__nextWork = true;
            """);
        Program.Expect(await Script("document.getElementById('sampleSave').disabled && !document.getElementById('sampleClear').disabled") == "true",
            "the teacher can save this crop only once and without a second review");
        await Wait(async () => await Script("""
            (() => {
              const c = document.createElement('canvas').getContext('2d');
              c.drawImage(document.getElementById('video'), 0, 0);
              return c.getImageData(18, 18, 1, 1).data[1] > 220;
            })()
            """) == "true");
        await Script("document.getElementById('resumeReview').click()");
        await Event("resume_requested");
        await Script("document.getElementById('moreButton').click(); document.getElementById('selectFocus').click()");
        await Event("frame_held");
        await Script("window.__more('sampleCompare')");
        await Event("review_requested");
        var comparison = await Command("freeze_frame", new { acceptHeldFrame = true, supportsReviewContext = true });
        Program.Expect(Is(comparison, "frame"), "WebView2 transfers the selected answer, prior crop and enhancement over the native pipe");
        var work = comparison.GetProperty("payload");
        var options = ReviewFrameContext.Parse(work);
        Program.Expect(options.Comparisons is [{ Width: 160, Height: 90 }] &&
            options.Focus is { X: 80, Y: 45, Width: 160, Height: 90 } && options.Detail is not null &&
            work.GetProperty("processEpoch").GetInt64() != selected.GetProperty("payload").GetProperty("processEpoch").GetInt64(),
            "only the earlier crop is retained alongside an independently focused new page and a real JPEG detail");
        if (Environment.GetCommandLineArgs().Contains("--school-contract"))
            await CheckSchoolContract(work, options);
        await Script("window.__realFreeze=window.booth.freezeFrame;window.booth.freezeFrame=async()=>({});");
        Program.Expect(Is(await Command("freeze_frame"),"error"), "native bridge explicitly rejects Promise methods");
        await Script("window.booth.freezeFrame=window.__realFreeze;");
        var independent = await Command("release_camera", new { label = "另一台 USB" });
        Program.Expect(Is(independent,"ack") && !independent.GetProperty("payload").GetProperty("released").GetBoolean(),
            "an explicitly different camera can run while the booth still displays");
        var release = await Command("release_camera", new { label = "合成 USB 摄像头" });
        Program.Expect(Is(release,"ack") && release.GetProperty("payload").GetProperty("released").GetBoolean()
            && await Script("window.__synthetic.getTracks().every(track=>track.readyState==='ended') && !document.getElementById('video').srcObject") == "true",
            "the booth releases its shared local camera before acknowledging the paper quiz");
        Program.Expect(Is(await Command("stop"),"ack"), "native stop is safe after the camera handoff");
        Program.Expect(Is(await Command("activate", placement), "ack"), "the booth can be recalled after the handoff");
        await Script("document.getElementById('openWorkshopEmpty').click()");
        await Event("open_workshop");
        Program.Expect(window.WindowState == FormWindowState.Minimized, "opening the workshop makes the topmost float yield first");
        Program.Expect(Is(await Command("exit"),"ack"), "managed exit acknowledges exact request after page stop");
        await Wait(() => Task.FromResult(window.IsDisposed));
        Program.Expect(window.IsDisposed, "managed exit disposes actual window");
        await DisconnectedWindow(owner);
    }

    private static async Task CheckSchoolContract(JsonElement frame, ReviewFrameContext options)
    {
        // Only the synthetic test page enters this local pipe. No recordings or temporary payload files.
        var body = new Dictionary<string, object>
        {
            ["mode"] = "single",
            ["answer"] = new[] { "width", "height", "capturedAt", "dataUrl" }.ToDictionary(k => k, k => frame.GetProperty(k))
        };
        options.AddTo(body, supported: true);
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("ICECLASS_PYTHON") ?? "python")
        {
            RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-B", "-X", "utf8", "scripts/check-video-booth-review.py" }
        };
        using var service = Process.Start(info) ?? throw new InvalidOperationException("Cannot start school input checks.");
        await JsonSerializer.SerializeAsync(service.StandardInput.BaseStream, body);
        service.StandardInput.Close();
        await service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Program.Expect(service.ExitCode == 0, "school parser and model request accept real WebView2 PNG/JPEGs in the right order");
    }

    private static bool MatchesAspect(Size size, double aspect) =>
        Math.Min(Math.Abs(size.Width - size.Height * aspect), Math.Abs(size.Height - size.Width / aspect)) <= 1;

    private static bool FitsWithin(Rectangle bounds, Rectangle selection, double aspect) =>
        selection.Contains(bounds) && MatchesAspect(bounds.Size, aspect) &&
        Math.Abs((bounds.Left + bounds.Right) - (selection.Left + selection.Right)) <= 2 &&
        Math.Abs((bounds.Top + bounds.Bottom) - (selection.Top + selection.Bottom)) <= 2;

    private static Task WaitForWebViewSize(WorkbenchForm window) => Wait(async () =>
        await window.Browser.CoreWebView2.ExecuteScriptAsync(
            $"Math.abs(visualViewport.width * devicePixelRatio - {window.ClientSize.Width}) <= 1 && " +
            $"Math.abs(visualViewport.height * devicePixelRatio - {window.ClientSize.Height}) <= 1") == "true");

    private static async Task CheckLivePictureEdges(WorkbenchForm window, bool quarterTurn = false)
    {
        var core = window.Browser.CoreWebView2;
        await Wait(() => Task.FromResult(MatchesAspect(window.Size, quarterTurn ? 9d / 16 : 16d / 9)));
        await WaitForWebViewSize(window);
        var savedCursor = Cursor.Position;
        try
        {
            Cursor.Position = new Point(window.Right + 8, window.Bottom + 8);
            await core.ExecuteScriptAsync("document.activeElement?.blur()");
            await Wait(async () => await core.ExecuteScriptAsync(
                "document.body.classList.contains('controls-collapsed') && document.getElementById('stage').classList.contains('fills-picture')") == "true");
            string edgeSample = "";
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (true)
            {
                using var pixels = new Bitmap(window.Width, window.Height);
                using (var graphics = Graphics.FromImage(pixels))
                    graphics.CopyFromScreen(window.Location, Point.Empty, window.Size);
                var left = pixels.GetPixel(0, quarterTurn ? pixels.Height / 4 : pixels.Height / 2);
                var right = pixels.GetPixel(pixels.Width - 1, quarterTurn ? pixels.Height * 3 / 4 : pixels.Height / 2);
                var top = pixels.GetPixel(pixels.Width / 4, 0);
                var bottom = pixels.GetPixel(pixels.Width * 3 / 4, pixels.Height - 1);
                edgeSample = $"{left}, {right}, {top}, {bottom}, center {pixels.GetPixel(pixels.Width / 4, pixels.Height / 2)}";
                if (left.R > 185 && right.B > 185 && top.R > 185 && bottom.B > 185 &&
                    Math.Max(Math.Max(left.B, right.R), Math.Max(top.B, bottom.R)) < 80) break;
                if (DateTime.UtcNow >= deadline)
                    throw new InvalidOperationException($"Composed Windows picture edges at {window.DeviceDpi} DPI (rotated={quarterTurn}) did not settle: {edgeSample}");
                await Task.Delay(80);
            }
            Program.Expect(true, $"actual composed Windows pixels reach all four client edges at {window.DeviceDpi} DPI (rotated={quarterTurn}): {edgeSample}");
        }
        finally { Cursor.Position = savedCursor; }
    }

    private static async Task CheckNativeResize(Form owner, WorkbenchForm window, double aspect)
    {
        var bounds = window.Bounds;
        var middleX = bounds.Left + bounds.Width / 2;
        var middleY = bounds.Top + bounds.Height / 2;
        (int Hit, string Name, int X, int Y)[] edges =
        [
            (10, "left edge", -1, 0), (11, "right edge", 1, 0),
            (12, "top edge", 0, -1), (15, "bottom edge", 0, 1),
            (13, "top-left corner", -1, -1), (14, "top-right corner", 1, -1),
            (16, "bottom-left corner", -1, 1), (17, "bottom-right corner", 1, 1),
        ];
        Point EdgePoint(int x, int y) => new(x < 0 ? bounds.Left : x > 0 ? bounds.Right - 1 : middleX,
            y < 0 ? bounds.Top : y > 0 ? bounds.Bottom - 1 : middleY);
        foreach (var (hit, _, x, y) in edges)
        {
            var point = EdgePoint(x, y);
            var packed = (point.Y << 16) | (point.X & 0xffff);
            Program.Expect(SendMessage(window.Handle, 0x84, 0, packed) == hit, $"native borderless hit test returns {hit}");
        }

        var screen = Screen.FromControl(window).Bounds;
        var scale = window.DeviceDpi / 96d;
        var minimum = new Size((int)Math.Round(360 * scale), (int)Math.Round(200 * scale));
        Rectangle Constrain(Rectangle value, int edge) => WorkbenchForm.ConstrainPictureResize(value, screen, minimum, edge, aspect);
        var constrained = Constrain(Rectangle.FromLTRB(screen.Left - 100, screen.Top - 80, bounds.Right, bounds.Bottom), 4);
        Program.Expect(screen.Contains(constrained) && constrained.Right == bounds.Right && constrained.Bottom == bounds.Bottom &&
            MatchesAspect(constrained.Size, aspect), "native picture resize clamps at monitor edges and holds the opposite corner");
        var floor = Constrain(new Rectangle(bounds.X, bounds.Y, 1, 1), 8);
        Program.Expect(floor.Width >= minimum.Width && floor.Height >= minimum.Height && MatchesAspect(floor.Size, aspect),
            "the picture resize enforces the DPI-scaled minimum");

        var savedCursor = Cursor.Position;
        using var native = new NativeResizeProbe(window.Handle);
        async Task Drag(string label, Point from, int dx, int dy, Rectangle expected, bool move = false, bool exact = false)
        {
            var before = window.Bounds;
            var handle = window.Handle;
            var foreground = GetForegroundWindow();
            var target = WindowFromPoint(from);
            if (GetAncestor(target, 2) != handle)
                throw new InvalidOperationException($"{label}: mouse starts outside the booth at {from}, hit 0x{target:X}.");
            native.Observe(new Point(from.X + dx, from.Y + dy), move);
            await Task.Run(async () =>
            {
                Cursor.Position = from;
                MouseEvent(2, 0, 0, 0, 0);
                try
                {
                    if (move)
                    {
                        // The caption move starts after crossing the Windows drag threshold.
                        await Task.Delay(100);
                        if (!native.Entered.Task.IsCompleted)
                        {
                            var threshold = SystemInformation.DragSize.Width + 2;
                            Cursor.Position = new Point(from.X + Math.Sign(dx) * threshold, from.Y);
                        }
                    }
                    await native.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    for (var index = 1; index <= 4; index++)
                    {
                        await Task.Delay(18);
                        Cursor.Position = new Point(from.X + dx * index / 4, from.Y + dy * index / 4);
                    }
                    await native.Changed.Task.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (TimeoutException) { }
                finally { MouseEvent(4, 0, 0, 0, 0); }
            });
            if (native.Entered.Task.IsCompletedSuccessfully)
                await native.Exited.Task.WaitAsync(TimeSpan.FromSeconds(2));
            // Win32 can round a moving edge by one physical pixel at fractional DPI.
            bool HitTarget(int actual, int targetEdge, int original) =>
                Math.Abs(actual - targetEdge) <= (exact || targetEdge == original ? 0 : 2);
            var after = window.Bounds;
            Program.Expect(native.Changed.Task.IsCompletedSuccessfully &&
                HitTarget(after.Left, expected.Left, before.Left) && HitTarget(after.Top, expected.Top, before.Top) &&
                HitTarget(after.Right, expected.Right, before.Right) && HitTarget(after.Bottom, expected.Bottom, before.Bottom),
                $"{label}: {before} -> {window.Bounds}; expected {expected}, started active={foreground == handle}, entered={native.Entered.Task.IsCompletedSuccessfully}" +
                (native.Changed.Task.IsCompletedSuccessfully && after == expected ? "" : $"; native input: {string.Join(" | ", native.Trace)}"));
        }
        try
        {
            var core = window.Browser.CoreWebView2;
            // Use one real click to bring the form forward, away from the picture's drag handler.
            // Wait for Chromium to process its release before injecting the first edge press.
            await WaitForWebViewSize(window);
            await core.ExecuteScriptAsync("""
                window.__resizeActivated = false;
                const target = document.createElement('button');
                target.style.cssText = 'position:fixed;left:50%;top:50%;transform:translate(-50%,-50%);width:44px;height:44px;z-index:2147483647;opacity:0';
                target.addEventListener('click', () => { target.remove(); window.__resizeActivated = true; }, { once: true });
                document.body.append(target);
                """);
            var activateAt = new Point(middleX, middleY);
            if (GetAncestor(WindowFromPoint(activateAt), 2) != window.Handle)
                throw new InvalidOperationException("The resize fixture is obscured at its activation point.");
            Cursor.Position = activateAt;
            MouseEvent(2, 0, 0, 0, 0);
            try { await Wait(() => Task.FromResult(GetForegroundWindow() == window.Handle)); }
            finally { MouseEvent(4, 0, 0, 0, 0); }
            await Wait(async () => await core.ExecuteScriptAsync("window.__resizeActivated") == "true");
            await Drag("active left edge resizes the native frame", EdgePoint(-1, 0), -20, 0,
                Constrain(Rectangle.FromLTRB(bounds.Left - 20, bounds.Top, bounds.Right, bounds.Bottom), 1));

            // Edge sizing must work even when Chromium never delivers the press to JavaScript.
            await core.ExecuteScriptAsync("""
                window.__blockEdgeResize = e => {
                    if (e.pointerType === 'mouse') { e.preventDefault(); e.stopImmediatePropagation(); }
                };
                window.addEventListener('pointerdown', window.__blockEdgeResize, true);
                """);
            foreach (var (hit, name, x, y) in edges)
            {
                window.Bounds = bounds;
                owner.Activate();
                await Wait(() => Task.FromResult(GetForegroundWindow() == owner.Handle));
                var dx = 16 * x;
                var dy = 12 * y;
                await Drag($"inactive {name} resizes on the first press", EdgePoint(x, y), dx, dy,
                    Constrain(Rectangle.FromLTRB(bounds.Left + Math.Min(0, dx), bounds.Top + Math.Min(0, dy),
                        bounds.Right + Math.Max(0, dx), bounds.Bottom + Math.Max(0, dy)), hit - 9));
                Program.Expect(MatchesAspect(window.Size, aspect), name + " maintains the picture proportion");
            }
            await core.ExecuteScriptAsync(
                "window.removeEventListener('pointerdown', window.__blockEdgeResize, true)");

            await core.ExecuteScriptAsync("""
                if (document.body.classList.contains('controls-collapsed')) document.getElementById('toggleControls').click();
                window.__moveHandlePoint = null;
                requestAnimationFrame(() => requestAnimationFrame(() => {
                    const box = document.getElementById('dragHandle').getBoundingClientRect();
                    const x = box.x + box.width / 2, y = box.y + box.height / 2;
                    if (document.elementFromPoint(x, y)?.closest('#dragHandle')) window.__moveHandlePoint = [x, y];
                }));
                """);
            await Wait(async () => await core.ExecuteScriptAsync("!!window.__moveHandlePoint") == "true");
            var anchor = JsonSerializer.Deserialize<double[]>(await core.ExecuteScriptAsync("window.__moveHandlePoint"))!;
            var beforeMove = window.Bounds;
            await Drag("move handle moves the native frame", new(beforeMove.Left + (int)Math.Round(anchor[0] * scale),
                beforeMove.Top + (int)Math.Round(anchor[1] * scale)), -22, -15,
                new Rectangle(beforeMove.Left - 22, beforeMove.Top - 15, beforeMove.Width, beforeMove.Height), move: true);

            // A second drag can start before Chromium has updated the grip layout to the new client size.
            await core.ExecuteScriptAsync("window.addEventListener('pointerdown', window.__blockEdgeResize, true)");
            var inset = (int)Math.Round(22 * scale);
            owner.Activate();
            await Wait(() => Task.FromResult(GetForegroundWindow() == owner.Handle));
            var beforeGrip = window.Bounds;
            await Drag("inactive WebView grip resizes on the first press", new(beforeGrip.Right - inset, beforeGrip.Bottom - inset), 24, 16,
                Constrain(new Rectangle(beforeGrip.Location, new Size(beforeGrip.Width + 24, beforeGrip.Height + 16)), 8));
            var enlarged = window.Bounds;
            await Drag("dragging past the minimum clamps the window", new(enlarged.Right - inset, enlarged.Bottom - inset),
                floor.Width - enlarged.Width - 32, floor.Height - enlarged.Height - 32,
                new Rectangle(enlarged.Location, floor.Size), exact: true);
            Program.Expect(window.ClientSize == floor.Size, "minimum picture size agrees with the borderless frame");

            await core.ExecuteScriptAsync("document.getElementById('moreButton').click();document.getElementById('sourceButton').click()");
            var freeMinimum = new Size(minimum.Width, (int)Math.Round(280 * scale));
            await Wait(() => Task.FromResult(window.MinimumSize == freeMinimum));
            await WaitForWebViewSize(window);
            Program.Expect(window.Width >= freeMinimum.Width && window.Height >= freeMinimum.Height &&
                !MatchesAspect(window.Size, aspect), "opening sources restores the free rectangle for the QR and camera controls");
            Program.Expect(await core.ExecuteScriptAsync("""
                (() => {
                    const stop = document.getElementById('stopVideo'), r = stop.getBoundingClientRect();
                    return r.width >= 44 && r.height >= 44 && stop.contains(document.elementFromPoint(r.x + r.width/2, r.y + r.height/2));
                })()
                """) == "true", "the normal device sheet leaves the stop button accessible at minimum size");

            var panel = await core.ExecuteScriptAsync("""
                (() => {
                    window.removeEventListener('pointerdown', window.__blockEdgeResize, true);
                    const point = [innerWidth - 26, innerHeight - 24];
                    const panel = document.getElementById('sourcePanel');
                    // Deliberately overlap the grip for this native hit-test only.
                    // In normal use the sheet clears the entire bottom toolbar.
                    panel.style.top = 'auto';
                    panel.style.bottom = '8px';
                    panel.style.height = 'calc(100% - 68px)';
                    if (!panel.contains(document.elementFromPoint(...point))) return null;
                    window.__sourcePanelHasPointer = false;
                    window.__sourcePanelReceivedPress = false;
                    panel.addEventListener('pointermove', () => window.__sourcePanelHasPointer = true, { once: true });
                    panel.addEventListener('pointerdown', () => { window.__sourcePanelReceivedPress = true; }, { once: true });
                    return point;
                })()
                """);
            var point = JsonSerializer.Deserialize<double[]>(panel) ?? throw new InvalidOperationException("Expected the source panel to cover the grip.");
            var insidePanel = window.PointToScreen(new Point((int)Math.Round(point[0] * scale), (int)Math.Round(point[1] * scale)));
            native.Observe(insidePanel, moving: false);
            Cursor.Position = insidePanel;
            await Wait(async () => await core.ExecuteScriptAsync("window.__sourcePanelHasPointer") == "true");
            MouseEvent(2, 0, 0, 0, 0);
            try { await Wait(async () => await core.ExecuteScriptAsync("window.__sourcePanelReceivedPress") == "true"); }
            finally { MouseEvent(4, 0, 0, 0, 0); }
            Program.Expect(!native.Entered.Task.IsCompletedSuccessfully, "the source panel receives the real press over the resize grip");
            await core.ExecuteScriptAsync("""
                Object.assign(document.getElementById('sourcePanel').style, { height: '', top: '', bottom: '' });
                document.getElementById('closeSource').click();
                """);
            await Wait(() => Task.FromResult(window.MinimumSize.IsEmpty && MatchesAspect(window.Size, aspect)));
        }
        finally { Cursor.Position = savedCursor; }
    }

    private sealed class NativeResizeProbe : NativeWindow, IDisposable
    {
        private Point destination;
        private int geometryMessage;
        internal List<string> Trace { get; } = [];
        internal TaskCompletionSource Entered { get; private set; } = null!;
        internal TaskCompletionSource Changed { get; private set; } = null!;
        internal TaskCompletionSource Exited { get; private set; } = null!;

        internal NativeResizeProbe(IntPtr handle) { Observe(default, false); AssignHandle(handle); }

        internal void Observe(Point end, bool moving)
        {
            destination = end;
            geometryMessage = moving ? 0x216 : 0x214; // WM_MOVING or WM_SIZING
            Trace.Clear();
            Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg is 0xA1 or 0x210 or 0x214 or 0x215 or 0x216 or 0x231 or 0x232 && Trace.Count < 40)
                Trace.Add($"{message.Msg:X}/{message.WParam:X}/{message.LParam:X} at {Cursor.Position}");
            base.WndProc(ref message);
            if (message.Msg == 0x231) // WM_ENTERSIZEMOVE
            {
                if (Exited.Task.IsCompleted) Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Entered.TrySetResult();
            }
            else if (message.Msg == geometryMessage && Cursor.Position == destination) Changed.TrySetResult();
            else if (message.Msg == 0x232) Exited.TrySetResult(); // WM_EXITSIZEMOVE
        }

        public void Dispose() => ReleaseHandle();
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "mouse_event")]
    private static extern void MouseEvent(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);

    private static async Task DisconnectedWindow(Form owner)
    {
        var pipeName = "ICeClass.VideoBooth.Disconnect." + Guid.NewGuid().ToString("N");
        using var host = new NamedPipeServerStream(pipeName,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        var accepting=host.WaitForConnectionAsync(); var connecting=IceClassPipeClient.Connect(pipeName); await accepting;
        _ = Task.Run(async () => { try { while (await IceClassProtocol.ReadAsync(host, default) is not null) { } } catch (Exception error) when (error is IOException or ObjectDisposedException) { } });
        using var client=await connecting;
        await using var server=await Task.Run(()=>BoothServer.Start(Path.Combine(DirectoryRoot,"disconnect-data")));
        using var window=new WorkbenchForm(server,client);window.Show(owner);await window.Initialized.WaitAsync(TimeSpan.FromSeconds(35));
        host.Dispose();
        await Wait(()=>Task.FromResult(window.IsDisposed));
        Program.Expect(window.IsDisposed,"ready window exits and releases browser when managed pipe disconnects");
    }

    private static async Task Wait(Func<Task<bool>> condition)
    {
        var deadline=DateTime.UtcNow.AddSeconds(15);
        while(!await condition()) { if(DateTime.UtcNow>=deadline) throw new TimeoutException("Native page did not reach expected state."); await Task.Delay(80); }
    }
}
