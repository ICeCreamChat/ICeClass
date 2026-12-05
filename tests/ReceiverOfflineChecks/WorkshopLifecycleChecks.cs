using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Threading;
using ICeClass.Receiver;
using ICeClass.WebViews;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32.SafeHandles;

// Real Windows processes, AppContainer, named pipe and loopback sockets over isolated fixture data.
internal static partial class WorkshopLifecycleChecks
{
    internal static void Run(string? package = null, string? installedBrowserFolder = null)
    {
        var ui = new Thread(() => AppBuilder.Configure<IslandCheckHost>().UsePlatformDetect()
            .AfterSetup(builder => Dispatcher.UIThread.Post(() => _ = package is null ? CheckAsync() : CheckPackageAsync(package, installedBrowserFolder)))
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown));
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
    }

    private static async Task CheckAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "ICeClass-workshop-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        ClassroomWorkshopService? service = null;
        var checks = 0;
        void Assert(bool value, string label) { if (!value) throw new Exception(label); checks++; Console.WriteLine("PASS " + label); }
        static async Task Wait(Func<bool> predicate, int seconds = 5)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            while (!predicate()) await Task.Delay(30, limit.Token);
        }
        var installed = Path.Combine(root, "Plugins", ClassroomPluginPackage.PluginId);
        var data = Path.Combine(root, "BoothData");
        var scenarioPath = Path.Combine(data, "scenario.txt");
        var childIdPath = Path.Combine(data, "child-id.txt");
        var receiverData = Path.Combine(root, "ReceiverData");
        const string syntheticConfig = """{"DeviceToken":"fixture-only"}""";
        const string loaderOverride = "WEBVIEW2_BROWSER_EXECUTABLE_FOLDER";
        var previousOverride = Environment.GetEnvironmentVariable(loaderOverride);
        try
        {
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(receiverData);
            var hostConfig = Path.Combine(receiverData, "config.json");
            File.WriteAllText(hostConfig, syntheticConfig);
            var archivePath = Path.Combine(root, "fixture.zip");
            using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(zip.CreateEntry("plugin.json").Open()))
                    writer.Write(JsonSerializer.Serialize(new { schemaVersion = 1, id = ClassroomPluginPackage.PluginId, name = "视频展台", version = "1.0.0", hostApiVersion = 1, runtime = "win-x64", entryPoint = "ICeClass.VideoBooth.exe" }));
                var fixture = Path.Combine(AppContext.BaseDirectory, "WorkshopFixture");
                foreach (var file in Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(fixture, file);
                    zip.CreateEntryFromFile(file, relative.Replace('\\', '/'), CompressionLevel.Fastest);
                }
            }
            ClassroomPluginTrust trust;
            using (var file = File.OpenRead(archivePath)) trust = new("1.0.0", file.Length, Convert.ToHexString(SHA256.HashData(file)));
            var package = new ClassroomPluginPackage(Path.Combine(root, "Plugins"), "win-x64", trust);
            using (var candidate = ClassroomPluginPackage.Open(archivePath)) await package.InstallAsync(candidate, CancellationToken.None);
            package.SetEnabled(true);
            var binding = new ReceiverConfig { Endpoint = "http://127.0.0.1:1", DeviceId = "synthetic-device", ClassId = "synthetic-class", DeviceToken = "synthetic-token" };
            var owner = new Window();
            await using (var denied = new ClassroomWorkshopService(new ClassroomPluginPackage(Path.Combine(root, "Plugins"), "win-x64"), Path.Combine(root, "BoothData")))
            {
                try { await denied.HandleAsync("open", owner, binding, CancellationToken.None); throw new Exception("opened without an embedded receipt"); }
                catch (InvalidDataException) { }
                Assert(!denied.IsRunning && package.Read() is { Enabled: true } && Directory.Exists(installed),
                    "legacy enabled state and files are preserved while the host rejects launch without approval");
            }
            service = new ClassroomWorkshopService(package, data);
            service.SetBinding(binding);
            JsonElement Status() => JsonSerializer.SerializeToElement(service.Snapshot());
            bool Ready() => Status().GetProperty("ready").GetBoolean();
            Task<object> Operation(string operation) => service.HandleAsync(operation, owner, binding, CancellationToken.None);

            const string localOffer = "v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\nc=IN IP4 0.0.0.0\r\na=recvonly\r\n" +
                "a=candidate:1 1 udp 1 127.0.0.1 9000 typ host\r\n";
            Assert(VideoBoothCamera.LocalOffer(localOffer) == localOffer, "host camera accepts a receive-only local video offer");
            foreach (var invalidOffer in new[] {
                localOffer.Replace("127.0.0.1", "192.0.2.1"),
                localOffer.Replace("c=IN IP4 0.0.0.0", "c=IN IP4 192.0.2.1"),
                localOffer.Replace("a=recvonly", "a=sendrecv"),
                localOffer + "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\n"
            })
            {
                try { VideoBoothCamera.LocalOffer(invalidOffer); throw new Exception("Accepted an unsupported camera offer."); }
                catch (InvalidDataException) { }
            }
            Assert(true, "host camera rejects remote, two-way and audio offers");

            var board = new object();
            var booth = new object();
            var boardGranted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var boothGranted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cameraDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var openingBoard = service.AuthorizeCameraOpenAsync(board, "board", () => Task.FromResult(false),
                _ => { boardGranted.SetResult(); return Task.CompletedTask; }, cameraDeadline.Token);
            await boardGranted.Task.WaitAsync(cameraDeadline.Token);
            var cancelledStarted = false;
            var cancelledBooth = service.AuthorizeCameraOpenAsync(booth, "cancelled",
                () => { cancelledStarted = true; return Task.FromResult(false); },
                _ => throw new InvalidOperationException("A cancelled camera open was granted."), cameraDeadline.Token);
            service.FinishCameraOpen(booth, "cancelled");
            await cancelledBooth;
            Assert(!cancelledStarted, "cancelling a queued camera start does not interrupt paper capture");
            var openingBooth = service.AuthorizeCameraOpenAsync(booth, "booth", () => Task.FromResult(true),
                released => { if (released) boothGranted.SetResult(); return Task.CompletedTask; }, cameraDeadline.Token);
            service.FinishCameraOpen(board, "old");
            Assert(!boothGranted.Task.IsCompleted, "a stale completion cannot release another camera start");
            service.FinishCameraOpen(board, "board");
            await boothGranted.Task.WaitAsync(cameraDeadline.Token);
            service.FinishCameraOpen(booth, "booth");
            await Task.WhenAll(openingBoard, openingBooth);
            Assert(boothGranted.Task.IsCompletedSuccessfully, "the next camera waits for the exact open to settle and receives the release result");

            var extra = Path.Combine(installed, "unapproved-fixture.txt");
            File.WriteAllText(extra, "synthetic data");
            try { await Operation("open"); throw new Exception("opened with an extra file"); }
            catch (InvalidDataException) { Assert(!service.IsRunning, "host rejects additional files before creating a process"); }
            File.Delete(extra);

            var alias = Path.Combine(data, "linked-fixture.json");
            if (!CreateHardLink(alias, hostConfig, IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                try { await Operation("open"); throw new Exception("opened with a linked data file"); }
                catch (InvalidDataException error) when (error.Message.Contains("硬链接", StringComparison.Ordinal))
                { Assert(!service.IsRunning, "host refuses first-time ACL propagation through a hard-linked fixture file"); }
            }
            finally { File.Delete(alias); }

            File.WriteAllText(scenarioPath, "exit-before-connect");
            try { await Operation("open"); throw new Exception("opened a fixture that exited before connecting"); }
            catch (InvalidOperationException error) when (error.Message.Contains($"0x{EarlyExitCode:X8}", StringComparison.Ordinal))
            { Assert(!service.IsRunning && !Ready(), "a child exit before connection reports its exit code and clears the run"); }

            File.WriteAllText(scenarioPath, "cancel-float");
            using (var cancelFloat = new CancellationTokenSource())
            {
                var openingFloat = service.HandleAsync("open", owner, binding, cancelFloat.Token,
                    Task.FromResult<PixelRect?>(new PixelRect(20, 20, 480, 360)));
                string Message() => Status().GetProperty("message").GetString()!;
                await Wait(() => openingFloat.IsCompleted || Message().StartsWith(FloatHelloState, StringComparison.Ordinal), 15);
                if (openingFloat.IsCompleted) await openingFloat;
                Assert(!openingFloat.IsCompleted && service.IsRunning && !Ready(), "a floating open waits for ready after accepting hello");
                using var floatingChild = Process.GetProcessById(int.Parse(Message()[FloatHelloState.Length..]));
                cancelFloat.Cancel();
                try { await openingFloat.WaitAsync(TimeSpan.FromSeconds(8)); throw new Exception("a cancelled floating open returned successfully"); }
                catch (OperationCanceledException)
                {
                    using var entry = File.Open(Path.Combine(installed, "ICeClass.VideoBooth.exe"), FileMode.Open, FileAccess.Read, FileShare.None);
                    Assert(floatingChild.HasExited && !service.IsRunning && !Ready() && !Status().GetProperty("busy").GetBoolean(),
                        "cancelling a floating open stops its child and releases the operation and launch files");
                }
            }

            Directory.CreateDirectory(Path.Combine(data, "existing-profile"));
            File.WriteAllText(Path.Combine(data, "existing-profile", "settings.txt"), "old fixture settings");
            File.WriteAllText(scenarioPath, "normal");
            Environment.SetEnvironmentVariable(loaderOverride, Path.Combine(root, "unused-browser-override"));
            await Operation("open"); await Wait(() => Ready() || !service.IsRunning);
            Environment.SetEnvironmentVariable(loaderOverride, previousOverride);
            var isolationResult = File.ReadAllText(Path.Combine(data, "isolation-check.txt"));
            if (!Ready()) throw new InvalidOperationException("The isolation fixture did not become ready. " + isolationResult);
            Assert(service.IsRunning, "hello authenticates the launched child process");
            Assert(File.ReadAllText(Path.Combine(data, "launch-check.txt")) == "appcontainer-job",
                "the child runs in a low-integrity AppContainer and job with a clean environment");
            Assert(isolationResult == "scoped-file-access-and-loopback" &&
                File.ReadAllText(hostConfig) == syntheticConfig,
                "Windows denies sibling config access and package writes; existing booth data, temp writes and TCP/UDP loopback work");
            var frame = await service.CommandAsync("freeze_frame", new { }, CancellationToken.None);
            Assert(ClassroomMathImage.FromPayload(frame.Payload).Width == 1, "freeze command returns a bounded PNG over the real pipe");
            var invalidations = 0; service.ReviewInvalidated += () => invalidations++;
            await service.StopDisplayAsync();
            Assert(service.IsRunning && invalidations > 0, "stop display cancels review while retaining the controlled process");
            await Operation("stop");
            Assert(!service.IsRunning && !Ready(), "stop waits for real child exit");

            File.WriteAllText(scenarioPath, "late-frame");
            await Operation("open"); await Wait(Ready);
            using (var cancelled = new CancellationTokenSource(50))
            {
                try { await service.CommandAsync("freeze_frame", new { }, cancelled.Token); throw new Exception("accepted cancelled frame"); }
                catch (OperationCanceledException) { checks++; Console.WriteLine("PASS cancellation rejects the pending frame"); }
            }
            var activated = await service.CommandAsync("activate", new { }, CancellationToken.None);
            Assert(activated.Type == "ack", "late cancelled frame cannot satisfy the next command");
            await Operation("stop");

            File.WriteAllText(scenarioPath, "slow-ready");
            var opening = Stopwatch.StartNew(); await Operation("open");
            Assert(opening.Elapsed.TotalSeconds < 8 && service.IsRunning && !Ready(), "early hello succeeds before browser preparation");
            await Wait(Ready, 19);
            Assert(Ready(), "ready may arrive after the 15 second handshake deadline");
            await Operation("disable");
            Assert(!service.IsRunning && package.Read() is { Enabled: false }, "disable persists and closes the process");
            await Operation("enable");

            File.WriteAllText(scenarioPath, "wrong-hello");
            try { await Operation("open"); throw new Exception("accepted mismatched hello PID"); }
            catch (InvalidOperationException) { checks++; Console.WriteLine("PASS mismatched hello PID is rejected"); }
            await Wait(() => !service.IsRunning);

            File.WriteAllText(scenarioPath, "disconnect");
            await Operation("open"); await Wait(Ready);
            try { await service.CommandAsync("activate", new { }, CancellationToken.None); throw new Exception("accepted disconnected command"); }
            catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException) { checks++; }
            await Wait(() => !Ready() && !service.IsRunning);
            Assert(!Ready(), "pipe loss invalidates ready state");

            File.WriteAllText(scenarioPath, "stubborn-exit");
            await Operation("open"); await Wait(Ready);
            using var descendant = Process.GetProcessById(int.Parse(File.ReadAllText(childIdPath)));
            Assert(!descendant.HasExited, "the benign descendant is running before stop");
            var personal = Path.Combine(root, "BoothData", "synthetic-settings.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(personal)!);
            File.WriteAllText(personal, "keep synthetic settings");
            await Operation("uninstall");
            await descendant.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert(!service.IsRunning && descendant.HasExited, "the job stops a nonresponsive plugin and its descendant");
            Assert(!Directory.Exists(installed) && package.Read() is null && File.ReadAllText(personal) == "keep synthetic settings",
                "uninstall removes the stopped runtime and preserves separate booth settings");
            Console.WriteLine($"PASS {checks} real-process workshop lifecycle checks; fixture root: {root}");
        }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        finally
        {
            Environment.SetEnvironmentVariable(loaderOverride, previousOverride);
            if (service is not null) try { await service.DisposeAsync(); } catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            ((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!).Shutdown(Environment.ExitCode);
        }
    }

    private static async Task CheckPackageAsync(string archivePath, string? installedBrowserFolder)
    {
        var root = Path.Combine(Path.GetTempPath(), "ICeClass-workshop-package-" + Guid.NewGuid().ToString("N"));
        ClassroomWorkshopService? service = null;
        BanbanPetWindow? pet = null;
        CardQuizHost? quiz = null;
        Window? quizWindow = null;
        try
        {
            // Supply synthetic devices explicitly in both hosts, including when the CI runner is elevated.
            const string fakeCamera = "--use-fake-device-for-media-stream";
            var trust = ClassroomPluginTrust.ReadEmbedded() ?? throw new InvalidOperationException("A signed VideoBooth receipt must be embedded.");
            var package = new ClassroomPluginPackage(Path.Combine(root, "Plugins"), trust.Runtime ?? "win-x64", trust);
            using (var candidate = ClassroomPluginPackage.Open(archivePath)) await package.InstallAsync(candidate, CancellationToken.None);
            if (package.Read() is not { Enabled: false }) throw new Exception("fresh package was enabled");
            Console.WriteLine("PASS real package validates and starts disabled");
            package.SetEnabled(true);
            var data = Path.Combine(root, "BoothData");
            service = new ClassroomWorkshopService(package, data, installedBrowserFolder: installedBrowserFolder)
            {
                CameraEnvironmentOptions = new CoreWebView2EnvironmentOptions($"--disable-features=WebRtcHideLocalIpsWithMdns {fakeCamera}")
            };
            var binding = new ReceiverConfig { Endpoint = "http://127.0.0.1:1", DeviceId = Guid.NewGuid().ToString(),
                ClassId = Guid.NewGuid().ToString(), ClassName = "展台交接测试", DeviceToken = "synthetic-token" };
            service.SetBinding(binding);
            CardQuizService.For(binding).Store.SaveCache("context", new JsonObject { ["classId"] = binding.ClassId,
                ["deviceId"] = binding.DeviceId, ["className"] = binding.ClassName, ["students"] = new JsonArray(), ["publications"] = new JsonArray() });
            CardQuizWheelState? paper = null;
            quiz = new CardQuizHost(binding, service);
            quiz.Browser.InstalledBrowserFolder = installedBrowserFolder;
            quiz.Browser.EnvironmentOptions = new CoreWebView2EnvironmentOptions(fakeCamera);
            quiz.CompanionStateChanged += update => paper = update;
            quizWindow = new Window { Content = quiz.Browser, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
            quizWindow.Show();
            quiz.SetVisible(true);
            await quiz.InitializeAsync();
            async Task WaitForPaper(Func<CardQuizWheelState, bool> check, string message)
            {
                var waiting = Stopwatch.StartNew();
                while (paper is null || !check(paper))
                {
                    if (waiting.Elapsed > TimeSpan.FromSeconds(20)) throw new InvalidOperationException(message + " " + paper?.Feedback);
                    await Task.Delay(50);
                }
            }
            await WaitForPaper(state => state.Lesson is { Phase: "home", Enabled: true }, "Paper card classroom did not open.");
            if (installedBrowserFolder is not null)
                ClassroomWebViewChecks.VerifyRuntime(quiz.Browser.Core!, "bundled", installedBrowserFolder);
            quiz.ActivateCompanionAction(new("setup-start", paper!.Setup!.Selection, Key: paper.Lesson.Key));
            await WaitForPaper(state => state.Lesson is { Phase: "ready", Enabled: true }, "Paper card lesson did not start.");
            quiz.ActivateCompanionAction(new("collect", Key: paper.Lesson.Key));
            await WaitForPaper(state => state is { CameraRunning: true, Lesson.Phase: "collect" }, "Paper card camera did not start.");
            var question = paper.Lesson.Number;

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelledOpening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PixelRect? selected = null;
            JsonElement Status() => JsonSerializer.SerializeToElement(service.Snapshot());
            pet = new BanbanPetWindow(() => { }, () => { }, () => { }, _ => { }, Path.Combine(root, "pet.json"), binding,
                async (owner, placement, token) =>
                {
                    try
                    {
                        await service.HandleAsync("open", owner, binding, token, placement);
                        selected = await placement;
                        opened.TrySetResult();
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { cancelledOpening.TrySetResult(); throw; }
                    catch (Exception error) { opened.TrySetException(error); throw; }
                }, service);
            pet.ShowPet(false);
            var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
            VideoBoothPlacementWindow OpenPlacement()
            {
                pet.PetMenu.ShowPage(pet, size: false, classroom: false, opener: null);
                pet.PetMenu.Actions.Single(action => action.ActionId == "打开视频展台").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return desktop.Windows.OfType<VideoBoothPlacementWindow>().Single();
            }
            var cancelled = OpenPlacement();
            cancelled.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            await cancelledOpening.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (await cancelled.Result is not null || service.IsRunning)
                throw new InvalidOperationException("Canceling placement opened the booth.");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            var overlay = OpenPlacement();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var surface = overlay.GetVisualDescendants().OfType<Control>().Single(control => control.Name == "VideoBoothPlacementSurface");
            var screen = overlay.Screens.ScreenFromWindow(overlay)!;
            if (overlay.Position != screen.Bounds.Position ||
                Math.Abs(surface.Bounds.Height * screen.Scaling - screen.Bounds.Height) > 1)
                throw new InvalidOperationException("The placement mask does not cover the entire selected display.");
            if (Status().GetProperty("ready").GetBoolean() || pet.PetMenu.IsOpen)
                throw new InvalidOperationException("The ring should open only the selection mask before the user drags.");
            var press = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
            var release = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased);
            var finger = new Pointer(90, PointerType.Touch, true);
            void Press(Point where) => surface.RaiseEvent(new PointerPressedEventArgs(surface, finger, overlay, where, 1, press, KeyModifiers.None));
            void Move(Point where) => surface.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, surface, finger,
                overlay, where, 2, press, KeyModifiers.None));
            void Release(Point where) => surface.RaiseEvent(new PointerReleasedEventArgs(surface, finger, overlay, where, 3, release, KeyModifiers.None, MouseButton.Left));
            var first = new Point(surface.Bounds.Width * .75, surface.Bounds.Height * .8);
            Press(first);
            Release(first + new Vector(24, 30));
            if (overlay.Result.IsCompleted || Status().GetProperty("ready").GetBoolean())
                throw new InvalidOperationException("A small drag left the selection mask.");
            var last = new Point(surface.Bounds.Width * .12, surface.Bounds.Height * .15);
            var expected = new PixelRect(surface.PointToScreen(last), surface.PointToScreen(first));
            Press(first);
            Move(last);
            await Task.Delay(750); // Model the duration of the touch gesture for the startup measurement.
            if (overlay.Result.IsCompleted || Status().GetProperty("ready").GetBoolean() || finger.Captured != surface || !paper.CameraRunning)
                throw new InvalidOperationException("The selection committed or paper capture paused before touch release.");
            var placeholderClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            overlay.Closed += (_, _) => placeholderClosed.TrySetResult();
            var placementTime = Stopwatch.StartNew();
            Release(last);
            if (!overlay.IsVisible || overlay.GetVisualDescendants().OfType<Control>().Any(control => control.Name == surface.Name))
                throw new InvalidOperationException("The selection did not become a loading surface while the booth started.");
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(80));
            await placeholderClosed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (selected != expected || await overlay.Result != expected || overlay.IsVisible)
                throw new InvalidOperationException("A reverse touch drag did not place the booth at the selected physical bounds.");
            if (!Status().GetProperty("ready").GetBoolean())
                throw new InvalidOperationException("The touch placement did not open a ready booth window.");
            var readyMilliseconds = placementTime.ElapsedMilliseconds;
            var expectedExe = Path.Combine(root, "Plugins", ClassroomPluginPackage.PluginId, "ICeClass.VideoBooth.exe");
            var boothHandle = await Task.Run(async () =>
            {
                var deadline = placementTime.Elapsed + TimeSpan.FromSeconds(12);
                while (placementTime.Elapsed < deadline)
                {
                    foreach (var process in Process.GetProcessesByName("ICeClass.VideoBooth"))
                    {
                        using (process)
                        {
                            if (!string.Equals(process.MainModule?.FileName, expectedExe, StringComparison.OrdinalIgnoreCase)) continue;
                            var handle = process.MainWindowHandle;
                            if (handle == IntPtr.Zero) continue;
                            var window = AutomationElement.FromHandle(handle);
                            if (FindButton(window, "打开摄像头")?.Current.IsEnabled != true) continue;
                            const int frameStyles = 0x00C40000, topmostStyle = 0x8;
                            if (!GetWindowRect(handle, out var bounds)) throw new InvalidOperationException("Cannot read the placed booth window.");
                            var actual = (bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                            var wanted = (expected.X, expected.Y, expected.Right, expected.Bottom);
                            var style = GetWindowLong(handle, -16);
                            var extendedStyle = GetWindowLong(handle, -20);
                            var borderless = (style & frameStyles) == 0;
                            var topmost = (extendedStyle & topmostStyle) != 0;
                            if (actual != wanted || !borderless || !topmost)
                                throw new InvalidOperationException($"Booth window expected {wanted}, got {actual}, styles=0x{style:X}/0x{extendedStyle:X}, borderless={borderless}, topmost={topmost}.");
                            return handle;
                        }
                    }
                    await Task.Delay(50);
                }
                throw new InvalidOperationException("The placed booth did not show the camera start button.");
            });
            if (installedBrowserFolder is not null)
            {
                GetWindowThreadProcessId(boothHandle, out var boothPid);
                var fixedFolder = Path.Combine(AppContext.BaseDirectory, "WebView2", ClassroomWebViewRuntime.BundledVersion);
                if (boothPid == 0 || !UsesBrowserExecutable(boothPid, fixedFolder))
                    throw new InvalidOperationException("The managed booth did not start a browser from the classroom's fixed runtime.");
                if (Directory.Exists(Path.Combine(Path.GetDirectoryName(expectedExe)!, "browser")))
                    throw new InvalidOperationException("The managed booth still has its own browser directory.");
                Console.WriteLine("PASS the managed booth and classroom reused the same fixed WebView2: " + fixedFolder);
            }
            static AutomationElement? FindButton(AutomationElement? window, string name) => window?.FindFirst(TreeScope.Descendants,
                new AndCondition(new PropertyCondition(AutomationElement.NameProperty, name),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)));
            Task WaitForButton(string name, bool invoke = false) => Task.Run(async () =>
            {
                var waiting = Stopwatch.StartNew();
                while (waiting.Elapsed < TimeSpan.FromSeconds(15))
                {
                    var button = FindButton(AutomationElement.FromHandle(boothHandle), name);
                    if (button?.Current.IsEnabled == true)
                    {
                        if (!invoke) return;
                        if (button.TryGetCurrentPattern(InvokePattern.Pattern, out var action)) ((InvokePattern)action).Invoke();
                        else if (button.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var popup)) ((ExpandCollapsePattern)popup).Expand();
                        else throw new InvalidOperationException("The booth button has no supported action: " + name);
                        return;
                    }
                    await Task.Delay(50);
                }
                throw new InvalidOperationException("Unavailable booth button: " + name);
            });
            await WaitForButton("选择摄像头", invoke: true);
            await WaitForButton("刷新摄像头列表", invoke: true);
            // The old automatic request could arrive late while gathering ICE.
            await Task.Delay(2200);
            if (paper is not { CameraRunning: true, Lesson.Phase: "collect" } || paper.Lesson.Number != question ||
                await Task.Run(() => FindButton(AutomationElement.FromHandle(boothHandle), "定格画面")?.Current.IsEnabled == true))
                throw new InvalidOperationException("Placement or device refresh opened the camera and interrupted the paper round.");
            Console.WriteLine($"PASS the signed float opened at the selected bounds in {readyMilliseconds} ms; placement and refresh kept paper capture running");
            var manualStart = Stopwatch.StartNew();
            await WaitForButton("开始展示", invoke: true);
            await WaitForPaper(state => state is { CameraRunning: false, Lesson.Phase: "paused" } && state.Lesson.Number == question,
                "Manual booth start did not hand off the paper camera in the same round.");
            await WaitForButton("显示展台工具栏", invoke: true);
            await WaitForButton("定格画面");
            Console.WriteLine($"PASS only manual start paused the paper camera and displayed synthetic frames in {manualStart.ElapsedMilliseconds} ms");
            var leasePath = Path.Combine(data, ".booth.lock");
            try
            {
                using var conflicting = File.Open(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                throw new Exception("desktop process acquired the same data lease as the AppContainer");
            }
            catch (IOException error) when ((error.HResult & 0xFFFF) == 32)
            { Console.WriteLine("PASS desktop and AppContainer cannot acquire the same booth data lock"); }
            var separateData = Directory.CreateDirectory(Path.Combine(root, "PreviewData"));
            using (File.Open(Path.Combine(separateData.FullName, ".booth.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                Console.WriteLine("PASS an independent directory can be locked while the managed booth is running");
            await service.CommandAsync("activate", new { }, CancellationToken.None);
            try { await service.CommandAsync("freeze_frame", new { }, CancellationToken.None); throw new Exception("unexpected camera frame without user capture"); }
            catch (InvalidOperationException) { Console.WriteLine("PASS freeze without a current review is rejected"); }
            await service.StopDisplayAsync();
            await service.StopAsync();
            if (service.IsRunning) throw new Exception("real plugin is still running");
            Console.WriteLine("PASS real plugin stops and exits before host reports completion");
            using (File.Open(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            var portsPath = Path.Combine(data, "ports.json");
            var ports = File.ReadAllText(portsPath);
            var nextBounds = new TaskCompletionSource<PixelRect?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var nextOpen = service.HandleAsync("open", pet, binding, CancellationToken.None, nextBounds.Task);
            await Task.Delay(750);
            if (Status().GetProperty("ready").GetBoolean()) throw new Exception("the booth accepted input before the new selection");
            var reopening = Stopwatch.StartNew();
            nextBounds.SetResult(expected);
            var reopened = JsonSerializer.SerializeToElement(await nextOpen);
            if (!reopened.GetProperty("ready").GetBoolean()) throw new Exception("the reopened float did not report ready");
            reopening.Stop();
            if (File.ReadAllText(portsPath) != ports) throw new Exception("the isolated plugin did not reuse existing offline ports");
            await service.StopAsync();
            Console.WriteLine($"PASS previous booth data and browser profile allow a clean float reopen in {reopening.ElapsedMilliseconds} ms");
            Console.WriteLine("PASS real plugin package lifecycle; isolated fixture: " + root);
        }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        finally
        {
            quiz?.Dispose();
            quizWindow?.Close();
            CardQuizService.Stop();
            pet?.Shutdown();
            if (service is not null) try { await service.DisposeAsync(); } catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            ((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!).Shutdown(Environment.ExitCode);
        }
    }

    private static bool UsesBrowserExecutable(uint parentId, string folder)
    {
        const uint snapshotProcesses = 2;
        using var snapshot = CreateToolhelp32Snapshot(snapshotProcesses, 0);
        if (snapshot.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), Image = "" };
        if (!Process32First(snapshot, ref entry)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        do
        {
            if (entry.ParentId == parentId && ClassroomWebViewBrowser.IsBrowserProcess(entry.Id, folder)) return true;
        }
        while (Process32Next(snapshot, ref entry));
        return false;
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public UIntPtr Heap;
        public uint Module, Threads, ParentId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Image;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr securityAttributes);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeBounds bounds);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", ExactSpelling = true)]
    private static extern int GetWindowLong(IntPtr window, int index);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBounds { public int Left, Top, Right, Bottom; }
}
