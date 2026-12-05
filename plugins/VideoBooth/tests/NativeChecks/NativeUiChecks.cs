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
        await PreparedHostedWindow(owner);
        await ManagedWindow(owner);
        Console.WriteLine("Isolated native UI artifacts: " + Path.GetFullPath(DirectoryRoot));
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
        Program.Expect(window.IsFloating && window.TopMost && window.FormBorderStyle == FormBorderStyle.None && window.Bounds == selection,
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

    private static async Task PreparedHostedWindow(Form owner)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var token = deadline.Token;
        var pipeName = "ICeClass.VideoBooth.Placement." + Guid.NewGuid().ToString("N");
        using var host = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var accepting = host.WaitForConnectionAsync(token);
        var connecting = IceClassPipeClient.Connect(pipeName);
        await accepting;
        async Task<JsonElement> Read(string type, string? request = null)
        {
            while (await IceClassProtocol.ReadAsync(host, token) is { } message)
            {
                var incoming = message.GetProperty("type").GetString();
                if (incoming == "camera_requested" && type != incoming)
                    throw new InvalidOperationException("The placed window requested capture before the teacher started.");
                if (incoming == type && (request is null || message.GetProperty("requestId").GetString() == request))
                    return message.GetProperty("payload");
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
        var directory = Path.Combine(DirectoryRoot, "prepared-data");
        await using var server = await Task.Run(() => BoothServer.Start(directory));
        using var window = new WorkbenchForm(directory, Task.FromResult(server), client, null, hostCamera: true, prepareFloat: true);
        var ready = Read("ready");
        await window.InitializeBrowser();
        await ready;
        Program.Expect(!window.Visible, "hosted preparation readies the WebView before placement without showing it");

        var work = Screen.FromControl(owner).WorkingArea;
        await Command("activate", new { x = work.X + 8, y = work.Y + 8, width = work.Width / 2, height = work.Height * 3 / 4 });
        Task<string> Script(string code) => window.Browser.CoreWebView2.ExecuteScriptAsync(code);
        Program.Expect(window.Visible && window.TopMost && window.FormBorderStyle == FormBorderStyle.None &&
            await Script("document.activeElement.id === 'startCamera' && !document.activeElement.disabled && !document.getElementById('video').srcObject") == "true",
            "hosted placement focuses the camera action and waits before requesting capture");
        var devices = new[] { new { id = "front", label = "内置摄像头" }, new { id = "usb", label = "USB 高拍仪" } };
        await Script("document.getElementById('chooseCamera').click()");
        var listing = await Read("list_cameras");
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
        await Command("exit", new { });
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
        await Script("""
            (()=>{
              const canvas=document.createElement('canvas');canvas.width=320;canvas.height=180;
              const context=canvas.getContext('2d');let count=0;
              function draw(){context.fillStyle='#ee2020';context.fillRect(0,0,160,180);context.fillStyle='#2020ee';context.fillRect(160,0,160,180);context.fillStyle='white';context.font='15px sans-serif';context.fillText('SYNTHETIC VIDEO',25,32);context.fillRect(20+(count++%80),50,5,5);}
              draw();const stream=canvas.captureStream(24);const timer=setInterval(draw,40);
              const track=stream.getVideoTracks()[0];const stop=track.stop.bind(track);track.stop=()=>{clearInterval(timer);stop();};
              Object.defineProperty(track, 'label', { value: '合成 USB 摄像头' });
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
        await Script("document.getElementById('requestReview').click()");
        await Event("review_requested");
        var frame = await Command("freeze_frame");
        Program.Expect(Is(frame,"frame"), "real synchronous WebView2 freeze returns frame instead of Promise empty object");
        var payload = frame.GetProperty("payload"); var firstGeneration = payload.GetProperty("generation").GetInt64();
        Program.Expect(payload.GetProperty("width").GetInt64() == 320 && payload.GetProperty("height").GetInt64() == 180
            && payload.GetProperty("capturedAt").GetInt64() > 0 && firstGeneration == generation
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
        var normal = window.Bounds;
        var area = Screen.FromControl(owner).WorkingArea;
        var placement = new { x = area.Left + 32, y = area.Top + 56, width = area.Width / 2, height = area.Height * 2 / 3 };
        Program.Expect(Is(await Command("activate", placement), "ack"), "the host can open a live booth as a float from the ring");
        await Wait(async () => window.IsFloating && await Script("document.body.classList.contains('floating')") == "true");
        Program.Expect(window.Bounds == new Rectangle(placement.x, placement.y, placement.width, placement.height),
            "a running booth moves and resizes to the selected rectangle");
        await Script("document.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape'}))");
        await Wait(() => Task.FromResult(window.WindowState == FormWindowState.Minimized));
        // Stay minimized past the visible frame-stall threshold.
        await Task.Delay(TimeSpan.FromSeconds(3));
        var resized = new { x = placement.x + 12, y = placement.y, width = placement.width + 30, height = placement.height - 24 };
        Program.Expect(Is(await Command("activate", resized), "ack") && window.WindowState == FormWindowState.Normal && window.TopMost
            && window.Bounds == new Rectangle(resized.x, resized.y, resized.width, resized.height)
            && await Script("document.getElementById('video').srcObject === window.__synthetic && window.__synthetic.active && !document.getElementById('frozenFrame').hidden") == "true",
            "the ring recalls the same minimized window, camera and review frame");
        Program.Expect(Is(await Command("activate"), "ack") && !window.IsFloating && window.Bounds == normal,
            "the workshop still recalls the workbench and its original bounds");
        await Script("document.getElementById('floatWindow').click()");
        await Wait(() => Task.FromResult(window.IsFloating));
        var dpiScale = window.DeviceDpi / 96d;
        Program.Expect(window.TopMost && window.ClientSize.Width == (int)Math.Round(580*dpiScale) && window.MinimumSize == new Size((int)Math.Round(360*dpiScale),(int)Math.Round(280*dpiScale)), "page window message creates actual topmost float with DPI-aware minimum client area");
        var widthBeforeResize = window.Width;
        await Script("document.getElementById('resizeGrip').dispatchEvent(new KeyboardEvent('keydown',{key:'ArrowLeft'}))");
        await Wait(() => Task.FromResult(window.Width == widthBeforeResize - (int)Math.Round(16 * dpiScale)));
        Program.Expect(window.Width < widthBeforeResize, "the WebView resize handle changes the native window size");
        window.ClientSize = window.MinimumSize;
        await Wait(async () => await Script("innerWidth === 360 && innerHeight === 280") == "true");
        Console.WriteLine("DPI/layout: " + window.DeviceDpi + ", " + window.ClientSize + ", " + await Script("({width:innerWidth,height:innerHeight,dpr:devicePixelRatio})"));
        Program.Expect(await Script("""
            (() => {
                const stage = document.getElementById('stage'), bounds = stage.getBoundingClientRect();
                const style = getComputedStyle(stage);
                return bounds.x === 0 && bounds.y === 0 && bounds.width === innerWidth && bounds.height === innerHeight
                    && style.borderWidth === '0px' && style.borderRadius === '0px'
                    && ['restoreWindow', 'minimizeWindow', 'closeWindow', 'resumeReview', 'stopVideo', 'resizeGrip'].every(id => {
                        const control = document.getElementById(id), rect = control.getBoundingClientRect();
                        return !control.hidden && rect.width >= 44 && rect.height >= 44 &&
                            rect.left >= 0 && rect.right <= innerWidth && rect.top >= 0 && rect.bottom <= innerHeight;
                    });
            })()
            """) == "true", "360x280 native WebView stays borderless and keeps 44px window, resume, stop and resize targets");
        await Script("document.getElementById('restoreWindow').click()");
        await Wait(async () => !window.IsFloating && await Script("!document.body.classList.contains('floating')") == "true");
        Console.WriteLine("Restore bounds: before=" + normal + ", after=" + window.Bounds + ", minimum=" + window.MinimumSize);
        Program.Expect(!window.TopMost && window.Bounds == normal && await Script("!document.body.classList.contains('floating')") == "true", "native restore returns prior workbench bounds and DOM state");
        await Script("document.getElementById('resumeReview').click()"); await Event("resume_requested");
        Program.Expect(Is(await Command("resume"),"ack"), "native host resume after teacher resume is idempotent");
        await Script("document.getElementById('floatWindow').click()");
        await Wait(async () => window.IsFloating && await Script("document.body.classList.contains('controls-collapsed')") == "true");
        Program.Expect(await Script("""
            (() => {
                const toggle = document.getElementById('toggleControls'), rect = toggle.getBoundingClientRect();
                const hint = getComputedStyle(toggle, '::before');
                return rect.width >= 44 && rect.height >= 44 && rect.x + rect.width / 2 === innerWidth / 2
                    && hint.width === '36px' && hint.height === '4px'
                    && toggle.getAttribute('aria-label') === '显示展台工具栏'
                    && document.getElementById('toolbar').inert;
            })()
            """) == "true", "live native float starts clean with a centered, accessible 44px wake target");
        await Script("document.getElementById('video').click()");
        Program.Expect(await Script("!document.body.classList.contains('controls-collapsed') && !document.getElementById('toolbar').inert") == "true",
            "tapping the native canvas restores the full tool layer");
        await Script("document.getElementById('restoreWindow').click()");
        await Wait(async () => !window.IsFloating && await Script("!document.body.classList.contains('floating')") == "true");
        await Script("document.getElementById('requestReview').click()"); await Event("review_requested");
        Program.Expect(Is(await Command("freeze_frame",new { generation=firstGeneration }),"error")
            && Is(await Command("review_state",new { generation=firstGeneration,state="complete",verdict="correct",strength="旧结论",knowledgePoints=new[]{"定义域"} }),"error")
            && Is(await Command("resume",new { generation=firstGeneration }),"error"), "native commands reject old generation freeze/result/resume against actual page");
        Program.Expect(Is(await Command("freeze_frame"),"frame"), "current generation still freezes after stale commands rejected");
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
