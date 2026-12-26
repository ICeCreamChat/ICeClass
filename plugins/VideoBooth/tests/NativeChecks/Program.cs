using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ICeClass.VideoBooth;
using ICeClass.VideoBooth.Transport;
using ICeClass.WebViews;
using Microsoft.Web.WebView2.Core;

internal static class Program
{
    private static int checks;
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            const string userDataFolder = "WEBVIEW2_USER_DATA_FOLDER";
            if (Environment.GetEnvironmentVariable(userDataFolder) == "")
                Environment.SetEnvironmentVariable(userDataFolder, null);
            if (args is ["--teacher-preview"]) return TeacherPreview.Run();
            if (args is ["--teacher-preview-check", var output]) return TeacherPreview.Run(Path.GetFullPath(output));
            var fix1 = args.Contains("--fix1");
            var cameraPermission = args.Contains("--camera-permission");
            var windowGestures = args.Contains("--window-gestures");
            var phoneExitSummary = args.Contains("--phone-exit-summary");
            if (!fix1 && !cameraPermission && !windowGestures && !phoneExitSummary)
            {
                ProtocolChecks();
                RoomChecks.Run(Expect).GetAwaiter().GetResult();
            }
            if (args.Contains("--ui") || fix1 || cameraPermission || windowGestures || phoneExitSummary)
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                using var owner = new Form { Text = "视频展台原生检查", Size = new Size(400, 160) };
                owner.Shown += async (_, _) =>
                {
                    try
                    {
                        if (cameraPermission) await CameraPermissionChecks.Run(owner);
                        else if (fix1) await PhoneRecoveryChecks.Run(owner);
                        else if (windowGestures) await WindowGestureChecks.Run(owner);
                        else if (phoneExitSummary) await NativeUiChecks.RunHostedWindows(owner);
                        else await NativeUiChecks.Run(owner);
                    }
                    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
                    finally { owner.Close(); }
                };
                Application.Run(owner);
            }
            Console.WriteLine($"{(windowGestures ? "Window gesture checks" : cameraPermission ? "Camera permission checks" :
                fix1 ? "Fix round1 focused checks" : phoneExitSummary ? "Hosted phone exit summary checks" : "Protocol/startup checks")}: {checks} passed.");
            return Environment.ExitCode;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static void ProtocolChecks()
    {
        var id = Guid.NewGuid().ToString("N");
        ReviewFrameChecks(id);
        var packet = IceClassProtocol.Encode("activate", new { }, id);
        Expect(BinaryPrimitives.ReadInt32LittleEndian(packet) == packet.Length - 4, "little endian length prefix");
        var decoded = IceClassProtocol.Decode(packet[4..]);
        Expect(decoded.GetProperty("requestId").GetString() == id, "request ID preserved");
        var prefix = "展台启动失败：";
        var status = prefix.PadRight(199, '相') + "📷 detailed text";
        foreach (var type in new[] { "state", "error" })
        {
            var bounded = IceClassProtocol.Encode(type, ICeClass.VideoBooth.Program.StatusPayload(status), id);
            var text = IceClassProtocol.Decode(bounded[4..]).GetProperty("payload").GetProperty("message").GetString();
            Expect(text == status[..199], $"{type} text keeps its prefix and omits a split Unicode character");
        }
        var summary = ProtocolValidation.PhoneSummary(JsonSerializer.SerializeToElement(new
        {
            @event = "periodic", route = "relay", width = 1920, height = 1080,
            averageFps = 24.5, minimumFps = 0, sourceFps = 30, senderFps = 25.1234, mbps = 2.5, freezeCount = 4, totalFreezesDuration = 2.125,
            qualityLimitationReason = "bandwidth", availKbps = 312.4567, recoveries = 2,
            address = "192.0.2.100", room = "private-room", qr = "private-qr", key = "private-key"
        }));
        Expect(summary == "VideoBooth phone periodic route=relay resolution=1920x1080 fpsAvg=24.5 fpsMin=0 sourceFps=30 senderFps=25.123 mbps=2.5 freezes=4 freezeSeconds=2.125 limit=bandwidth availKbps=312.457 recoveries=2",
            "phone report keeps only allowed fields in a fixed format");
        Expect(ProtocolValidation.PhoneSummary(JsonSerializer.SerializeToElement(new
        {
            @event = "stop", route = "192.0.2.100", width = 1920, height = -1, minimumFps = "20\r\nprivate", freezeCount = 1.5,
            qualityLimitationReason = "private-room", sourceFps = "15\r\nprivate", senderFps = -1,
            availKbps = "192.0.2.100", recoveries = 1.25
        })) == "VideoBooth phone stop route=- resolution=- fpsAvg=- fpsMin=- sourceFps=- senderFps=- mbps=- freezes=- freezeSeconds=- limit=-",
            "invalid phone values cannot appear in the status sent to the host");
        Expect(ProtocolValidation.PhoneSummary(JsonSerializer.SerializeToElement(new { @event = "private-key\r\nclose" })) is null,
            "unknown phone report events are discarded");
        Reject(() => IceClassProtocol.Decode(Encoding.UTF8.GetBytes("{\"protocolVersion\":1,\"protocolVersion\":1,\"requestId\":\"" + id + "\",\"type\":\"activate\",\"payload\":{}}")), "duplicate envelope fields rejected");
        Reject(() => IceClassProtocol.Decode(new byte[IceClassProtocol.MaximumMessageBytes + 1]), "6 MiB bound");
        var pcm = Convert.ToBase64String(new byte[LessonAudioPcm.BlockBytes]);
        Expect(LessonAudioPcm.Parse(JsonSerializer.SerializeToElement(new { epoch = 1, endedAt = 400, pcm })).Pcm == pcm,
            "local audio bridge accepts one 250 ms PCM block");
        Reject(() => LessonAudioPcm.Parse(JsonSerializer.SerializeToElement(new { epoch = 1, endedAt = 400, pcm = pcm + "a" })),
            "local audio bridge rejects overlong PCM");
        Expect(LessonAudioState.Parse(JsonSerializer.SerializeToElement(new { epoch = 1, source = "phone" })).Source == LessonAudioSource.Phone,
            "the phone audio state is recognized");
        Reject(() => LessonAudioState.Parse(JsonSerializer.SerializeToElement(new { epoch = 1, source = "phone", transcript = "untrusted" })),
            "audio source messages accept only known fields");
        using (var jpegStream = new MemoryStream())
        using (var jpegBitmap = new Bitmap(32, 24))
        {
            jpegBitmap.Save(jpegStream, System.Drawing.Imaging.ImageFormat.Jpeg);
            string dataUrl = "data:image/png;base64," + new string('+', 2796200);
            var jpeg = "data:image/jpeg;base64," + Convert.ToBase64String(jpegStream.ToArray());
            object Message(int width, params int[] times) => new
            {
                dataUrl, width = 32, height = 24, capturedAt = 13000, rotation = 0, mirrored = false, generation = 1, processEpoch = 2,
                process = new { durationMs = 9000, frames = times.Select(at => new { dataUrl = jpeg, width, height = 24, capturedAt = at }), pauses = Array.Empty<object>() }
            };
            var frame = ProtocolValidation.Frame(JsonSerializer.SerializeToElement(Message(32, 4000, 8000)));
            var processPacket = IceClassProtocol.Encode("frame", frame, id);
            Expect(IceClassProtocol.Decode(processPacket[4..]).GetProperty("payload").GetProperty("process").GetProperty("frames").GetArrayLength() == 2 &&
                processPacket.Length < IceClassProtocol.MaximumMessageBytes, "frozen frame plus validated JPEGs fits the IPC body");
            Reject(() => ProtocolValidation.Frame(JsonSerializer.SerializeToElement(Message(31, 4000, 8000))), "JPEG header must agree with dimensions");
            Reject(() => ProtocolValidation.Frame(JsonSerializer.SerializeToElement(Message(32, 8000, 4000))), "process timestamps must increase");
        }
        Reject(() => IceClassProtocol.Decode(Encoding.UTF8.GetBytes("{}")), "missing envelope fields");
        Reject(() => IceClassProtocol.ReadAsync(new MemoryStream([0xff,0xff,0xff,0x7f]), default).GetAwaiter().GetResult(), "length rejected before allocation");
        foreach (var value in new[] { "0", "1720000000000", "1.72e12", "9007199254740991" })
            Expect(ProtocolValidation.Integer(JsonSerializer.Deserialize<JsonElement>(value)) >= 0, "safe integer " + value);
        foreach (var value in new[] { "-1", "0.1", "9007199254740991.1", "9007199254740992", "\"1\"", "null", "1e100" })
            Reject(() => ProtocolValidation.Integer(JsonSerializer.Deserialize<JsonElement>(value)), "unsafe integer " + value);
        Expect(WritingProcess.ReadInteger(JsonSerializer.Deserialize<JsonElement>("""{"processEpoch":1.79714161949e+12}"""), "processEpoch") == 1797141619490L,
            "WebView2 exponent timestamps preserve the exact work item");
        foreach (var invalid in new[] { "1.7971416194905e+12", "0", "9007199254740992", "1e100" })
            Reject(() => WritingProcess.ReadInteger(JsonSerializer.Deserialize<JsonElement>("{\"epoch\":" + invalid + "}"), "epoch"),
                "reject fractional or out-of-range work item: " + invalid);
        var normalized = ProtocolValidation.EventPayload("review_requested", JsonSerializer.Deserialize<JsonElement>("{\"generation\":4e0,\"capturedAt\":1.72e12}"));
        Expect(normalized["generation"] is long && normalized["capturedAt"] is long, "event numeric fields normalized to long");
        Reject(() => ProtocolValidation.EventPayload("review_requested", JsonSerializer.Deserialize<JsonElement>("{}")), "review generation required");
        Reject(() => ProtocolValidation.EventPayload("review_requested", JsonSerializer.Deserialize<JsonElement>("{\"generation\":1,\"generation\":2}")), "duplicate event fields rejected");
        Expect(ProtocolValidation.EventPayload("compare_review_requested", JsonSerializer.Deserialize<JsonElement>("{\"generation\":1}"))["generation"] is 1L,
            "PPT comparison carries only the current review generation");
        foreach (var invalid in new[] { "{}", "{\"generation\":0}", "{\"generation\":1,\"consent\":true}" })
            Reject(() => ProtocolValidation.EventPayload("compare_review_requested", JsonSerializer.Deserialize<JsonElement>(invalid)), "comparison cannot supply consent or an invalid generation");
        var options = StartupOptions.Parse([]);
        Expect(options.DataDirectory.EndsWith(Path.Combine("ICeClass", "Receiver", "VideoBooth", "data"), StringComparison.Ordinal), "new independent default data directory");
        var browser = Path.Combine(Path.GetTempPath(), "shared runtime");
        var hosted = StartupOptions.Parse(["--data", ".", "--iceclass-pipe", "test", "--browser-folder", browser + "\\"]);
        Expect(hosted.DataDirectory == Path.GetFullPath(".") && hosted.BrowserFolder == browser, "explicit data and host browser directories");
        Expect(StartupOptions.Parse(["--preview", "--data", "."]).PipeName is null, "preview opens independent interface without managed AI");
        Expect(StartupOptions.Parse(["--iceclass-pipe", "test", "--browser-folder", browser, "--float-bounds", "-640,120,560,360"]).FloatingBounds == new Rectangle(-640, 120, 560, 360),
            "managed float accepts physical desktop coordinates on a secondary monitor");
        Reject(() => StartupOptions.Parse(["--float-bounds", "10,invalid"]), "incomplete float rectangle is rejected");
        Reject(() => StartupOptions.Parse(["--float-bounds", "10,10,0,380"]), "empty float rectangle is rejected");
        Expect(StartupOptions.Parse(["--iceclass-pipe", "test", "--browser-folder", browser, "--prepare"]).Prepare, "managed process can prepare without showing a window");
        Reject(() => StartupOptions.Parse(["--prepare"]), "independent process cannot prepare an invisible window");
        Reject(() => StartupOptions.Parse(["--preview", "--iceclass-pipe", "test", "--browser-folder", browser]), "preview cannot imply a managed host");
        Reject(() => StartupOptions.Parse(["--preview", "--browser-folder", browser]), "preview cannot specify a managed browser");
        Reject(() => StartupOptions.Parse(["--iceclass-pipe", "test"]), "managed startup requires a host-selected browser");
        Reject(() => StartupOptions.Parse(["--iceclass-pipe", "test", "--browser-folder", "browser"]), "relative browser path rejected");
        Expect(ClassroomWebViewBrowser.IsSuitableVersion("122.0.2365.46") && !ClassroomWebViewBrowser.IsSuitableVersion("122.0.2365.45") &&
            !ClassroomWebViewBrowser.IsSuitableVersion("109.0.1518.78"), "inclusive shared WebView2 version floor");
        foreach (var invalid in new[] { new[] { "--data" }, new[] { "--headless" }, new[] { "--data", "a", "--data", "b" }, new[] { "--data", "--iceclass-pipe" } })
            Reject(() => StartupOptions.Parse(invalid), "invalid/legacy startup options rejected");
        var directory = Path.Combine(Path.GetTempPath(), "ICeClass.VideoBooth.Checks", Guid.NewGuid().ToString("N"));
        using var lease = DataDirectoryLease.Acquire(directory);
        Reject(() => DataDirectoryLease.Acquire(directory + Path.DirectorySeparatorChar), "normalized data mutex rejects second instance");
        Expect(SiteAssets.Read("../Program.cs") is null && SiteAssets.Read("feedback-view.html") is null, "asset whitelist excludes paths and legacy feedback");
        foreach (var (name, description) in new[] { ("cfw-tap", "Ethernet"), ("Local Adapter", "Clash"), ("Meta", "Ethernet"), ("Local Adapter", "Meta Tunnel Network Adapter") })
        {
            var adapter = NetworkSelection.Describe("198.18.0.1", name, description, System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, true);
            Expect(adapter.Kind == "tunnel", $"{name} {description} is excluded from usable LAN addresses");
        }
        Expect(NetworkSelection.Describe("192.168.0.20", "Wi-Fi", "MediaTek Wi-Fi", System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211, true).Kind == "wifi",
            "physical MediaTek Wi-Fi remains eligible");
        var onlineService = new Uri("https://booth.example.test/videobooth-connect");
        var localProxy = new WebProxy("http://127.0.0.1:7890");
        var remoteProxy = new WebProxy("http://proxy.example.test:3128");
        foreach (var proxy in new[] { localProxy, new WebProxy("http://localhost:7890"), new WebProxy("http://[::1]:7890") })
            Expect(ConnectionChoice.UsesLoopbackProxy(onlineService, proxy), "detects a configured loopback proxy");
        Expect(!ConnectionChoice.UsesLoopbackProxy(onlineService, remoteProxy) &&
            !ConnectionChoice.UsesLoopbackProxy(onlineService, new WebProxy("http://127.0.0.1:7890", false, [@"booth\.example\.test"])),
            "remote proxies and system bypass rules remain available");
        var onlineSettings = Path.Combine(directory, ConnectionChoice.SettingsFileName);
        Expect(!ConnectionChoice.OnlineServiceUsesLoopbackProxy(directory, localProxy), "without a configured service the browser keeps the system proxy");
        var recovery = new BoothBrowserRecovery();
        Expect(recovery.OnFailure(CoreWebView2ProcessFailedKind.GpuProcessExited, 0) == BoothBrowserRecovery.Decision.Ignore &&
            recovery.OnFailure(CoreWebView2ProcessFailedKind.UtilityProcessExited, 1) == BoothBrowserRecovery.Decision.Ignore,
            "auxiliary process failures do not interrupt the lesson");
        Expect(recovery.OnFailure(CoreWebView2ProcessFailedKind.RenderProcessExited, 100) == BoothBrowserRecovery.Decision.Reload &&
            recovery.OnFailure(CoreWebView2ProcessFailedKind.RenderProcessUnresponsive, 200) == BoothBrowserRecovery.Decision.Reload &&
            recovery.OnFailure(CoreWebView2ProcessFailedKind.RenderProcessExited, 60099) == BoothBrowserRecovery.Decision.Exit &&
            recovery.OnFailure(CoreWebView2ProcessFailedKind.RenderProcessExited, 60100) == BoothBrowserRecovery.Decision.Reload &&
            recovery.OnFailure(CoreWebView2ProcessFailedKind.BrowserProcessExited, 120200) == BoothBrowserRecovery.Decision.Exit,
            "renderer reloads are bounded and browser process exit is fatal");
        const string numericIce = "--disable-features=WebRtcHideLocalIpsWithMdns --autoplay-policy=no-user-gesture-required";
        Expect(WorkbenchForm.CreateBrowserOptions(directory, localProxy).AdditionalBrowserArguments == numericIce,
            "workbench options always enable numeric ICE candidates");
        File.WriteAllText(onlineSettings, """{"url":"broken"}""");
        Expect(!ConnectionChoice.OnlineServiceUsesLoopbackProxy(directory, localProxy), "invalid online settings do not block browser startup");
        File.WriteAllText(onlineSettings, JsonSerializer.Serialize(new { url = onlineService.AbsoluteUri }));
        Expect(ConnectionChoice.OnlineServiceUsesLoopbackProxy(directory, localProxy) &&
            !ConnectionChoice.OnlineServiceUsesLoopbackProxy(directory, remoteProxy),
            "the hosted browser uses direct signaling only when the online service would use a loopback proxy");
        Expect(WorkbenchForm.CreateBrowserOptions(directory, localProxy).AdditionalBrowserArguments == numericIce + " --no-proxy-server" &&
            WorkbenchForm.CreateBrowserOptions(directory, remoteProxy).AdditionalBrowserArguments == numericIce,
            "workbench bypasses only a configured loopback proxy with either camera mode");
        WindowGestureChecks.CheckGeometry();
    }

    private static void ReviewFrameChecks(string id)
    {
        using var bitmap = new Bitmap(16, 32);
        using var pngBytes = new MemoryStream();
        using var jpgBytes = new MemoryStream();
        bitmap.Save(pngBytes, System.Drawing.Imaging.ImageFormat.Png);
        bitmap.Save(jpgBytes, System.Drawing.Imaging.ImageFormat.Jpeg);
        var jpeg = "data:image/jpeg;base64," + Convert.ToBase64String(jpgBytes.ToArray());
        var sample = new { dataUrl = jpeg, width = 16, height = 32 };
        using var detailBytes = new MemoryStream();
        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.White);
        bitmap.Save(detailBytes, System.Drawing.Imaging.ImageFormat.Jpeg);
        var detail = new { dataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(detailBytes.ToArray()), width = 16, height = 32 };
        var frame = JsonSerializer.SerializeToNode(new
        {
            dataUrl = "data:image/png;base64," + Convert.ToBase64String(pngBytes.ToArray()),
            width = 16, height = 32, rotation = 270, mirrored = true, generation = 2, capturedAt = 12000,
            processEpoch = 42, process = new { durationMs = 9000, pauses = Array.Empty<object>(),
                frames = new[] { new { dataUrl = jpeg, width = 16, height = 32, capturedAt = 5000 } } },
            focus = new { x = 15, y = 31, width = 1, height = 1 },
            comparisons = new[] { sample }, detail
        })!.AsObject();
        var checkedFrame = ProtocolValidation.Frame(JsonSerializer.SerializeToElement(frame));
        var packet = IceClassProtocol.Encode("frame", checkedFrame, id);
        var decoded = IceClassProtocol.Decode(packet[4..]).GetProperty("payload");
        Expect(decoded.GetProperty("focus").GetProperty("y").GetInt32() == 31 &&
            decoded.GetProperty("comparisons")[0].GetProperty("dataUrl").GetString() == jpeg &&
            decoded.GetProperty("detail").EnumerateObject().Count() == 3 &&
            decoded.GetProperty("process").GetProperty("frames").GetArrayLength() == 1,
            "upright pixel focus, anonymous JPEGs and writing process travel together over IPC");
        void Invalid(string reason, Action<JsonObject> edit)
        {
            var invalid = frame.DeepClone().AsObject();
            edit(invalid);
            Reject(() => ProtocolValidation.Frame(JsonSerializer.SerializeToElement(invalid)), reason);
        }
        Invalid("unknown frame property", f => f["teacher"] = "private");
        Invalid("missing epoch with process", f => f.Remove("processEpoch"));
        Invalid("no second rotation of focus rectangle", f => f["focus"]!["x"] = 16);
        Invalid("invalid PNG dimensions cannot widen the focus bounds", f => f["width"] = 17);
        Invalid("zero width", f => f["focus"]!["width"] = 0);
        Invalid("negative origin", f => f["focus"]!["y"] = -1);
        Invalid("no decimal focus", f => f["focus"]!["x"] = 0.5);
        Invalid("no implicit string conversion", f => f["focus"]!["x"] = "1");
        Invalid("no extra focus properties", f => f["focus"]!["extra"] = true);
        Invalid("empty comparison list", f => f["comparisons"] = new JsonArray());
        Invalid("a comparison cannot double as an enhanced view", f => f["detail"] = JsonSerializer.SerializeToNode(sample));
        Invalid("one sample cannot count twice", f => f["comparisons"] = JsonSerializer.SerializeToNode(new[] { sample, sample }));
        Invalid("no fourth comparison", f => f["comparisons"] = JsonSerializer.SerializeToNode(Enumerable.Repeat(sample, 4)));
        Invalid("no comparison timestamp", f => f["comparisons"]![0]!["capturedAt"] = 42);
        Invalid("no detail identity", f => f["detail"]!["name"] = "private");
        Invalid("detail must be a single image", f => f["detail"] = new JsonArray());
        Invalid("base64 cannot contain whitespace", f => f["detail"]!["dataUrl"] = jpeg + " ");
        Invalid("JPEG dimensions must agree", f => f["detail"]!["height"] = 31);
        Invalid("wrong JPEG MIME", f => f["detail"]!["dataUrl"] = jpeg.Replace("jpeg", "png"));
        Invalid("JPEG without scan data", f => f["detail"]!["dataUrl"] = "data:image/jpeg;base64,/9j/2Q==");
        Invalid("two concatenated JPEGs are not one view", f => f["detail"]!["dataUrl"] =
            "data:image/jpeg;base64," + Convert.ToBase64String([.. jpgBytes.ToArray(), .. jpgBytes.ToArray()]));
        var raw = detailBytes.ToArray();
        void ExtraSegment(string label, byte marker, byte[] body) => Invalid(label, f =>
            f["detail"]!["dataUrl"] = "data:image/jpeg;base64," + Convert.ToBase64String(
                [0xff, 0xd8, 0xff, marker, 0, (byte)(body.Length + 2), .. body, .. raw[2..]]));
        ExtraSegment("no EXIF metadata", 0xe1, "Exif\0\0private"u8.ToArray());
        ExtraSegment("no JPEG comments", 0xfe, "private"u8.ToArray());
        ExtraSegment("no hidden JFIF thumbnail", 0xe0, [.. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 1, 1, 0, 0, 0]);
        ExtraSegment("no invalid colour profile", 0xe2, [.. "ICC_PROFILE\0"u8, 1, 1, .. "private"u8]);
        var profile = new byte[132];
        BinaryPrimitives.WriteInt32BigEndian(profile, profile.Length);
        "acsp"u8.CopyTo(profile.AsSpan(36));
        byte[] Part(byte number, byte[] chunk) =>
            [0xff, 0xe2, 0, (byte)(chunk.Length + 16), .. "ICC_PROFILE\0"u8, number, 2, .. chunk];
        var first = Part(1, profile[..20]);
        var last = Part(2, profile[20..]);
        string Tagged(params byte[] segments) => "data:image/jpeg;base64," + Convert.ToBase64String(
            [0xff, 0xd8, .. segments, .. raw[2..]]);
        Invalid("missing colour profile fragment", f => f["detail"]!["dataUrl"] = Tagged(first));
        Invalid("out-of-order colour profile", f => f["detail"]!["dataUrl"] = Tagged([.. last, .. first]));
        var tagged = frame.DeepClone().AsObject();
        tagged["detail"]!["dataUrl"] = Tagged([.. first, .. last]);
        var cleaned = ProtocolValidation.Frame(JsonSerializer.SerializeToElement(tagged));
        Expect(JsonSerializer.SerializeToElement(cleaned).GetProperty("detail").GetProperty("dataUrl").GetString() == detail.dataUrl,
            "canvas colour profiles are removed before IPC without re-encoding the JPEG");
        string Padded(int length) => "data:image/jpeg;base64," + Convert.ToBase64String(
            [.. raw[..^2], .. Enumerable.Repeat((byte)0xff, length - raw.Length), 0xff, 0xd9]);
        var maximum = Padded(131072);
        var atLimit = frame.DeepClone().AsObject();
        atLimit["detail"]!["dataUrl"] = maximum;
        var atLimitFrame = ProtocolValidation.Frame(JsonSerializer.SerializeToElement(atLimit));
        Expect(JsonSerializer.SerializeToElement(atLimitFrame).GetProperty("detail").GetProperty("dataUrl").GetString() == maximum,
            "a genuine 128 KiB JPEG with legal fill bytes is preserved");
        Invalid("one byte beyond 128 KiB", f => f["detail"]!["dataUrl"] = Padded(131073));
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var alias = maximum[..^2] + alphabet[alphabet.IndexOf(maximum[^2]) + 1] + "=";
        Invalid("nonzero base64 padding bits", f => f["detail"]!["dataUrl"] = alias);
        var duplicate = frame.ToJsonString().Replace("\"x\":15", "\"x\":0,\"x\":15");
        Reject(() => ProtocolValidation.Frame(JsonSerializer.Deserialize<JsonElement>(duplicate)), "no repeated context coordinates");
        foreach (var name in new[] { "detail", "comparisons", "focus", "unknown" })
        {
            var request = new JsonObject { ["generation"] = 2, [name] = frame[name]?.DeepClone() };
            Reject(() => ProtocolValidation.EventPayload("review_requested", JsonSerializer.SerializeToElement(request)),
                "review events cannot bypass frame validation via " + name);
        }
        Reject(() => ProtocolValidation.EventPayload("review_requested", JsonSerializer.SerializeToElement(
            new { generation = 2, heldAnswer = new { capturedAt = 12000, selectedAt = 14000, detail = sample } })),
            "heldAnswer cannot contain image data");
        Reject(() => ProtocolValidation.EventPayload("review_requested", JsonSerializer.Deserialize<JsonElement>(
            "{\"generation\":2" + new string(' ', 32 * 1024) + "}")), "oversized review event");
        var heldEvent = ProtocolValidation.EventPayload("review_requested", JsonSerializer.Deserialize<JsonElement>(
            """{"generation":2,"reviewFormat":2,"heldAnswer":{"capturedAt":1.72e12,"selectedAt":1.720000001e12}}"""));
        Expect(JsonSerializer.SerializeToElement(heldEvent).GetProperty("heldAnswer").GetProperty("selectedAt").GetInt64() == 1720000001000,
            "WebView timestamps in a held request arrive as exact integers");
    }

    internal static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        checks++;
        Console.WriteLine("PASS " + message);
    }
    private static void Reject(Action action, string message)
    {
        try { action(); } catch (Exception error) when (error is InvalidDataException or ArgumentException or JsonException or IOException or InvalidOperationException) { Expect(true,message); return; }
        throw new InvalidOperationException("Expected rejection: " + message);
    }
}
