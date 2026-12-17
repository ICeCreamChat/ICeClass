using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ICeClass.Receiver;
using ICeClass.Updates;
using Microsoft.Web.WebView2.Core;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

internal static class ClassroomWebViewChecks
{
    internal static async Task UpgradeAsync(string endpoint, string previousVersion, string bindingFile)
    {
        if (!ReceiverConfig.TryRead(bindingFile, out var binding) || binding.Endpoint != endpoint || !ReceiverConfig.IsPreview(binding))
            throw new InvalidOperationException("Use an isolated loopback binding for release checks.");
        var installation = AppContext.BaseDirectory;
        var program = Path.Combine(installation, "ICeClass.exe");
        if (new Version(FileVersionInfo.GetVersionInfo(program).FileVersion!).ToString(3) != previousVersion)
            throw new InvalidOperationException("The baseline executable does not match the previous release.");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var origin = new Uri(endpoint);
        var planUrl = $"api/receiver/update/plan?deviceId={Uri.EscapeDataString(binding.DeviceId)}&currentVersion={previousVersion}";
        var plan = await IncrementalUpdates.FetchPlanAsync(origin, planUrl, "ICeClass.exe", previousVersion, client, binding.DeviceToken, timeout.Token)
            ?? throw new InvalidOperationException("The packaged server did not offer the update.");
        var target = plan.Files.Single(file => file.Path == "ICeClass.exe");
        var runtime = plan.Files.Single(file => file.Path == ClassroomWebViewPackage.UpdatePath);
        var before = await IncrementalUpdates.HashAsync(program, timeout.Token);
        var prepared = await IncrementalUpdates.PrepareAsync(origin, plan, installation, "ICeClass.exe",
            previousVersion, client, binding.DeviceToken, null, null, timeout.Token);
        if (target.Sha256 == before || await IncrementalUpdates.HashAsync(program, timeout.Token) != before ||
            !prepared.Files.Any(file => file.Path == runtime.Path))
            throw new InvalidOperationException("Downloading the update changed the old installation or omitted WebView2.");
        if (!UpdateInstaller.TryLaunchPending(installation, "ICeClass.exe",
                UpdateInstaller.QuoteArguments([ICeClass.Receiver.Program.PaperClassroom, bindingFile]), previousVersion))
            throw new InvalidOperationException("The pending update did not start the installation helper.");
    }

    internal static void Run(string expected, string? installed, string cardVideo)
    {
        if (expected is not ("bundled" or "installed" or "recovery") || !File.Exists(cardVideo))
            throw new ArgumentException("Expected bundled, installed or recovery and a two-card Y4M file.");
        var thread = new Thread(() => AppBuilder.Configure<IslandCheckHost>().UsePlatformDetect()
            .AfterSetup(_ => Dispatcher.UIThread.Post(async () =>
            {
                try { await CheckAsync(expected, installed, cardVideo); }
                catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
                finally { ((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!).Shutdown(Environment.ExitCode); }
            })).StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown));
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
    }

    private static async Task Until(Func<bool> condition, string description)
    {
        var wait = Stopwatch.StartNew();
        while (!condition())
        {
            if (wait.Elapsed > TimeSpan.FromSeconds(35)) throw new TimeoutException(description);
            await Task.Delay(50);
        }
    }

    internal static void VerifyRuntime(CoreWebView2 core, string expected, string? installed)
    {
        using var process = Process.GetProcessById((int)core.BrowserProcessId);
        var actual = process.MainModule!.FileName!;
        var bundled = Path.Combine(ClassroomWebViewPackage.CacheRoot, "WebView2", ClassroomWebViewRuntime.BundledVersion, "msedgewebview2.exe");
        var version = core.Environment.BrowserVersionString;
        Console.WriteLine($"{core.Source} | {version} | {actual}");
        var fromBundle = actual.Equals(bundled, StringComparison.OrdinalIgnoreCase);
        if (expected == "bundled" ? !fromBundle || version != ClassroomWebViewRuntime.BundledVersion :
            fromBundle || version != CoreWebView2Environment.GetAvailableBrowserVersionString(installed))
            throw new InvalidOperationException("Unexpected WebView2 executable or version.");
    }

    private static bool IsRecovery(string? message) => message?.Contains("ICeClass.exe") == true &&
        message.Contains("无需重新绑定") && !message.Contains("HRESULT") && !message.Contains("ICoreWebView2");

    private static async Task CheckHomeNavigation(CoreWebView2 core)
    {
        var source = core.Source;
        const string frameQuery = "?releaseCheck=frame";
        const string popupQuery = "?releaseCheck=popup";
        var topLevelTarget = new Uri(new Uri(source), "/reading/index.html").AbsoluteUri;
        bool? topLevelCancelled = null;
        bool? frameCancelled = null, popupHandled = null;
        void TopLevel(object? _, CoreWebView2NavigationStartingEventArgs e)
        {
            if (e.Uri == topLevelTarget) topLevelCancelled = e.Cancel;
        }
        void Frame(object? _, CoreWebView2NavigationStartingEventArgs e) { if (e.Uri == source + frameQuery) frameCancelled = e.Cancel; }
        void Popup(object? _, CoreWebView2NewWindowRequestedEventArgs e) { if (e.Uri == source + popupQuery) popupHandled = e.Handled; }
        core.NavigationStarting += TopLevel;
        core.FrameNavigationStarting += Frame;
        core.NewWindowRequested += Popup;
        try
        {
            var scriptTimeout = TimeSpan.FromSeconds(8);
            // Schedule the frame and popup after the script call returns so WebView2 can dispatch both events.
            await core.ExecuteScriptAsync("""
                setTimeout(() => {
                    const frame = document.createElement('iframe');
                    frame.src = location.pathname + '?releaseCheck=frame';
                    document.body.append(frame);
                    window.open(location.pathname + '?releaseCheck=popup', '_blank');
                }, 0);
                true;
                """).WaitAsync(scriptTimeout);
            await Until(() => frameCancelled.HasValue && popupHandled.HasValue, "Home frame and popup not observed");
            if (frameCancelled != true || popupHandled != true)
                throw new InvalidOperationException("Home allowed a frame or popup.");
            Console.WriteLine("Home rejected a same-origin frame and popup.");
            // Let the page's first request settle. While it is busy, beforeunload can stop the probe before the host sees it.
            var readiness = Stopwatch.StartNew();
            while (await core.ExecuteScriptAsync("document.readyState === 'complete' && !document.querySelector('[data-action=homework]').disabled")
                       .WaitAsync(scriptTimeout) != "true")
            {
                if (readiness.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("Home did not settle before the navigation check.");
                await Task.Delay(50);
                if (core.Source != source) throw new InvalidOperationException("Home closed during setup for the navigation check.");
            }
            core.Navigate(topLevelTarget);
            await Until(() => topLevelCancelled.HasValue, "Home top-level navigation not observed");
            if (topLevelCancelled != true || core.Source != source)
                throw new InvalidOperationException("Home did not cancel navigation outside the allowed page.");
            Console.WriteLine("Home rejected top-level navigation outside the allowed page.");
        }
        finally
        {
            core.NavigationStarting -= TopLevel;
            core.FrameNavigationStarting -= Frame;
            core.NewWindowRequested -= Popup;
        }
    }

    private static async Task CheckReadingFrame(ReceiverConfig config, string expected, string? installed)
    {
        var reading = new ReadingCompanionWindow(config) { Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            var browser = ((Control)reading.Content!).GetVisualDescendants().OfType<ClassroomBrowser>().Single();
            browser.InstalledBrowserFolder = installed;
            reading.Show(); await reading.LoadAsync();
            if (!browser.IsVisible || browser.Core is not { } core) throw new InvalidOperationException("Reading home did not open.");
            VerifyRuntime(core, expected, installed);
            await core.ExecuteScriptAsync("""
                window.releaseReadingClips = ['rocket-final', 'rabbit', 'rocket', 'rabbit-final'].map(name => {
                    const video = document.createElement('video');
                    video.muted = true;
                    video.preload = 'auto';
                    video.src = './早读陪伴素材/' + name + '.mp4';
                    video.load();
                    return video;
                });
                """);
            var mediaDeadline = Stopwatch.StartNew();
            while (await core.ExecuteScriptAsync("releaseReadingClips.every(video => video.readyState >= 2 && video.videoWidth > 0)") != "true")
            {
                if (mediaDeadline.Elapsed > TimeSpan.FromSeconds(20))
                    throw new TimeoutException("The four packaged reading videos did not decode locally.");
                await Task.Delay(50);
            }
            await core.ExecuteScriptAsync("delete window.releaseReadingClips;");
            Console.WriteLine("All four packaged reading videos decoded in the local WebView2.");
            await core.ExecuteScriptAsync("document.getElementById('open-classic').click()");
            var deadline = Stopwatch.StartNew();
            while (await core.ExecuteScriptAsync("!!document.querySelector('#classic-frame-holder iframe')?.contentDocument?.documentElement.classList.contains('reading-game')") != "true")
            {
                if (deadline.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Bundled reading game frame");
                await Task.Delay(50);
            }
            Console.WriteLine("The bundled reading game opened in its srcdoc frame.");
        }
        finally { await reading.ReturnHomeAsync(false); ReadingOfflineService.Stop(); }
    }

    private static async Task CheckAsync(string expected, string? installed, string cardVideo)
    {
        try { Console.WriteLine("Installed candidate: " + CoreWebView2Environment.GetAvailableBrowserVersionString(installed)); }
        catch (WebView2RuntimeNotFoundException) { Console.WriteLine("Installed candidate missing."); }
        var config = new ReceiverConfig { Endpoint = "http://127.0.0.1:9", ClassId = Guid.NewGuid().ToString(),
            DeviceId = Guid.NewGuid().ToString(), DeviceToken = "isolated", ClassName = "兼容性测试" };
        var home = new StudentVoiceWindow(config, (_, _) => Task.CompletedTask) { Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        var homeBrowser = ((Control)home.Content!).GetVisualDescendants().OfType<ClassroomBrowser>().Single();
        homeBrowser.InstalledBrowserFolder = installed;
        var quizWindow = new Window { Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        var quiz = new CardQuizHost(config);
        try
        {
            var started = Stopwatch.StartNew();
            home.Show();
            bool HomeRecovery() => home.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && IsRecovery(t.Text));
            await Until(() => homeBrowser.IsVisible || HomeRecovery(), "Classroom home handshake or recovery");
            Console.WriteLine($"Home handshake or recovery after Show: {started.ElapsedMilliseconds} ms");
            if (expected == "recovery")
            {
                if (!HomeRecovery() || homeBrowser.Core is not null) throw new InvalidOperationException("Home loaded an unsuitable runtime.");
            }
            else
            {
                if (homeBrowser.Core is not { } homeCore || !homeCore.Source.EndsWith("/homework/classroom/index.html"))
                    throw new InvalidOperationException("Classroom home did not open.");
                VerifyRuntime(homeCore, expected, installed);
                if (await homeCore.ExecuteScriptAsync("""
                    new URL(document.querySelector('.brand img').src).pathname.endsWith('/assets/classroom-icon.webp')
                    """) != "true")
                    throw new InvalidOperationException("The locally packaged classroom icon path is invalid.");
                await CheckHomeNavigation(homeCore);
            }
            home.Close();

            CardQuizService.For(config).Store.SaveCache("context", new JsonObject { ["classId"] = config.ClassId,
                ["deviceId"] = config.DeviceId, ["className"] = config.ClassName, ["students"] = new JsonArray(), ["publications"] = new JsonArray() });
            CardQuizWheelState? state = null;
            string? failure = null;
            quiz.CompanionStateChanged += update => state = update;
            quiz.FailedToLoad += message => failure = message;
            quiz.Browser.InstalledBrowserFolder = installed;
            // Elevated WebView2 honors explicit options. Keep the real host permission callback active.
            quiz.Browser.EnvironmentOptions = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = $"--use-fake-device-for-media-stream --use-file-for-fake-video-capture=\"{Path.GetFullPath(cardVideo)}\""
            };
            quizWindow.Content = quiz.Browser; quizWindow.Show();
            quiz.SetVisible(true);
            await quiz.InitializeAsync();
            if (expected == "recovery")
            {
                if (quiz.Browser.Core is not null || !IsRecovery(failure)) throw new InvalidOperationException("Paper recovery: " + failure);
                Console.WriteLine("Home and paper stopped before navigation. " + failure);
                return;
            }
            if (failure is not null) throw new InvalidOperationException(failure);
            await Until(() => state?.Lesson is { Phase: "home", Enabled: true }, "Paper home handshake");
            var core = quiz.Browser.Core!;
            VerifyRuntime(core, expected, installed);
            var cameraDecisions = new List<(CoreWebView2PermissionState State, bool Saved)>();
            core.PermissionRequested += (_, e) =>
            {
                if (e.PermissionKind == CoreWebView2PermissionKind.Camera) cameraDecisions.Add((e.State, e.SavesInProfile));
            };
            quiz.ActivateCompanionAction(new("setup-start", state!.Setup!.Selection, Key: state.Lesson.Key));
            await Until(() => state.Lesson is { Phase: "ready", Enabled: true }, "Open lesson");
            quiz.ActivateCompanionAction(new("collect", Key: state.Lesson.Key));
            try
            {
                await Until(() => state is { CameraRunning: true, Preview: not null, Lesson.Received: 2, Lesson.Busy: false }, "Collect two cards");
            }
            catch (TimeoutException error)
            {
                var feedback = await core.ExecuteScriptAsync("document.getElementById('feedback').textContent");
                throw new InvalidOperationException($"Paper camera received {state.Lesson.Received} cards after {cameraDecisions.Count} permission requests. {feedback}", error);
            }
            var firstRequests = cameraDecisions.Count;
            quiz.ActivateCompanionAction(new("preview-stop", Key: state.Preview!.Key));
            await Until(() => state is { CameraRunning: false, Lesson.Primary: "open-camera", Lesson.Enabled: true }, "Release camera");
            quiz.ActivateCompanionAction(new("open-camera", Key: state.Lesson.Key));
            await Until(() => state.CameraRunning, "Reopen camera");
            if (firstRequests == 0 || cameraDecisions.Count <= firstRequests ||
                cameraDecisions.Any(d => d != (CoreWebView2PermissionState.Allow, false)))
                throw new InvalidOperationException("Camera authorization was not requested separately on reopen.");
            Console.WriteLine($"Collected two cards. Camera authorizations before and after reopen: {firstRequests}, {cameraDecisions.Count}; none saved.");
            quiz.ActivateCompanionAction(new("pause", Key: state.Lesson.Key));
            await Until(() => state.Lesson is { Phase: "paused", Enabled: true, Primary: "collect" }, "Pause synthetic capture");
            await core.ExecuteScriptAsync("""
                const originalCamera = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
                navigator.mediaDevices.getUserMedia = async () => { throw new DOMException('synthetic', 'NotFoundError'); };
                """);
            quiz.ActivateCompanionAction(new("collect", Key: state.Lesson.Key));
            await Until(() => state is { CameraRunning: false, Preview: null, Feedback: "未找到相机",
                Lesson: { Phase: "paused", Primary: "source", Enabled: true, Received: 2 } }, "Offer phone on missing camera");
            var wheel = new BanbanClassroomWheel { IsVisible = true };
            var host = new Window { Content = wheel, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
            try
            {
                host.Show();
                wheel.ActionRequested += quiz.ActivateCompanionAction;
                wheel.Update(state);
                static void Click(Button button)
                {
                    if (!button.IsEnabled || !button.IsEffectivelyVisible) throw new InvalidOperationException("Unavailable camera action.");
                    button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                }
                Button Find(string name) => wheel.GetVisualDescendants().OfType<Button>().Single(b =>
                    b.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(b) == name);
                if (Find("手机扫码") != wheel.ActivePrimary) throw new InvalidOperationException("Phone not primary.");
                Click(wheel.ActivePrimary);
                await Until(() => state.Panel == "pair-dialog", "Open invite from native wheel");
                quiz.ActivateCompanionAction(new("back", Key: state.Lesson.Key));
                await Until(() => state.Panel == "" && state.Lesson.Enabled, "Dismiss phone invite");
                wheel.Update(state);
                Click(Find("课堂工具"));
                await core.ExecuteScriptAsync("navigator.mediaDevices.getUserMedia = originalCamera;");
                Click(Find("重试相机"));
                await Until(() => state is { CameraRunning: true, Lesson: { Phase: "collect", Busy: false, Received: 2 } }, "Retry saved round");
                Console.WriteLine("PASS native wheel: missing camera, phone invitation, cancel, camera retry with both cards preserved.");
            }
            finally { host.Close(); }
            quiz.SetVisible(false);
            await CheckReadingFrame(config, expected, installed);
        }
        finally
        {
            if (home.IsVisible) home.Close();
            quiz.Dispose(); quizWindow.Close(); CardQuizService.Stop();
        }
    }

    internal static void CheckLocalVoice()
    {
        if (!VoiceResourceFiles.Resources.IsReadyAsync(CancellationToken.None).GetAwaiter().GetResult())
            throw new InvalidOperationException("The installed offline voice files failed verification.");
        if (SenseVoiceRecognizer.CanOpenModelPath(AppContext.BaseDirectory))
        {
            foreach (var (group, version) in new[] { ("", "wenetspeech-kws-20240101"), ("Asr", "sensevoice-small-int8-2365baea"),
                ("Vad", "silero-vad-v5-20261025"), ("Speaker", "campplus-zh-en-20261027") })
            {
                var prefix = group.Length == 0 ? "ICeClass.Voice." : $"ICeClass.Voice.{group}.";
                var installed = Path.TrimEndingDirectorySeparator(Path.Combine(IncrementalUpdates.ResourceRoot(AppContext.BaseDirectory), "VoiceResources", group));
                if (!string.Equals(BanbanVoiceModels.Resolve(prefix, version), installed, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"The installed offline models were copied to the user cache ({group}).");
            }
            Console.WriteLine("PASS installed wake, ASR, VAD and speaker models open in place.");
        }
        using var speaker = new BanbanNeuralSynthesizer();
        using var recognizer = new BanbanSpeechRecognizer();
        using var vad = new BanbanVoiceActivity();
        using var wake = new BanbanWakeDetector();
        using var focus = new BanbanSpeakerFocus();
        var samples = speaker.Generate("你好班班");
        if (samples.Length < speaker.SampleRate / 3 || samples.Any(sample => !float.IsFinite(sample)) ||
            samples.Max(Math.Abs) < .02f)
            throw new InvalidOperationException("Installed offline TTS did not generate usable speech.");
        // The bundled VITS model varies each generated utterance. Keep the recognition input fixed.
        using var wakePhrase = typeof(ClassroomWebViewChecks).Assembly.GetManifestResourceStream("ICeClass.ReceiverOfflineChecks.WakePhrase.wav")
            ?? throw new InvalidOperationException("The synthetic wake phrase fixture is missing.");
        using var source = new WaveFileReader(wakePhrase);
        var speechInput = source.ToSampleProvider();
        var frame = new float[512];
        var utterance = new List<float>();
        var speech = false;
        string? keyword = null;
        for (int read; (read = speechInput.Read(frame, 0, frame.Length)) > 0;)
        {
            Array.Clear(frame, read, frame.Length - read);
            speech |= vad.Accept(frame);
            keyword = wake.Accept(frame) ?? keyword;
            utterance.AddRange(frame.AsSpan(0, read).ToArray());
        }
        Array.Clear(frame);
        for (var index = 0; index < 32; index++) keyword = wake.Accept(frame) ?? keyword;
        var text = recognizer.Recognize(utterance.ToArray()).Text;
        if (!speech || !BanbanVoiceService.Normalize(text).StartsWith("你好", StringComparison.Ordinal) ||
            BanbanVoiceService.WakeRemainder(keyword ?? "") is null)
            throw new InvalidOperationException($"Offline VAD, ASR or wake detection failed (VAD={speech}, ASR={text}, keyword={keyword}).");
        Console.WriteLine($"PASS the installed offline TTS, VAD, ASR ({text}) and keyword spotting ({keyword})");
    }
}
