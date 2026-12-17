using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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
using ICeClass.VideoBooth;
using ICeClass.VideoBooth.Transport;
using ICeClass.WebViews;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32.SafeHandles;

// Real Windows processes, AppContainer, named pipe and loopback sockets over isolated fixture data.
internal static partial class WorkshopLifecycleChecks
{
    internal static void Run(string? package = null, string? installedBrowserFolder = null) =>
        RunOnUiThread(() => package is null ? CheckAsync() : CheckPackageAsync(package, installedBrowserFolder));

    private static void RunOnUiThread(Func<Task> check)
    {
        var ui = new Thread(() => AppBuilder.Configure<IslandCheckHost>().UsePlatformDetect()
            .AfterSetup(builder => Dispatcher.UIThread.Post(() => _ = check()))
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown));
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
    }

    internal static async Task CheckOpeningAsync(Action<bool, string> check)
    {
        var binding = new ReceiverConfig { Endpoint = "https://school.invalid", ClassId = "class", DeviceId = "board" };
        var scope = ClassroomWorkshopService.Scope(binding);
        binding.BindingVersion++;
        check(scope != ClassroomWorkshopService.Scope(binding), "a new binding version invalidates the workshop even on the same device");

        var minimized = 0;
        object state = new { busy = true };
        var opening = new StudentVoiceWindow.WorkshopOpening(() => state, () => minimized++);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = opening.OpenAsync(1, CancellationToken.None, _ => failed.Task);
        var cancel = opening.CancelAsync(1);
        check(!cancel.IsCompleted, "cancel waits for the real opening outcome");
        state = new { busy = false, needsAttention = true };
        var failure = new InvalidOperationException("synthetic launch failure");
        failed.SetException(failure);
        try { await attempt; throw new Exception("original opening error lost"); }
        catch (InvalidOperationException error) when (ReferenceEquals(error, failure)) { }
        check(ReferenceEquals(await cancel, state) && minimized == 0, "only open reports failure; cancel returns the latest snapshot");

        static bool Placed(object result) => JsonSerializer.SerializeToElement(result).GetProperty("placed").GetBoolean();
        var early = opening.OpenAsync(2, CancellationToken.None, token => Task.Delay(TimeSpan.FromSeconds(5), token));
        await opening.CancelAsync(1);
        check(!early.IsCompleted, "a stale cancellation cannot interrupt a new opening");
        await opening.CancelAsync(2);
        check(!Placed(await early) && minimized == 0, "cancel before placement keeps the classroom visible");

        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken issued = default;
        var late = opening.OpenAsync(3, CancellationToken.None, token => { issued = token; return committed.Task; });
        var finishing = opening.CancelAsync(3);
        check(issued.IsCancellationRequested, "the matching request cancels preparation");
        state = new { busy = false, running = true };
        committed.SetResult(); // The native window was placed and the service succeeds despite the late cancellation.
        check(Placed(await late) && ReferenceEquals(await finishing, state) && minimized == 1,
            "a committed placement always minimizes exactly once and reports success");

        using var page = new CancellationTokenSource();
        var leaving = opening.OpenAsync(4, page.Token, token => Task.Delay(TimeSpan.FromSeconds(5), token));
        page.Cancel();
        try { await leaving; throw new Exception("page cancellation was ignored"); }
        catch (OperationCanceledException) { }
        check(minimized == 1, "leaving the page during preparation does not minimize a new classroom");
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
            await CheckOpeningAsync(Assert);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var transcript = new ClassroomLessonAudio.Episode();
            transcript.Add(now - 8000, now - 7000, "先列等式");
            transcript.Add(now - 4300, now - 2300, "再同时移项");
            Assert(transcript.Read(now - 5000, now) is [{ OffsetMs: 700, Text: "再同时移项" }],
                "lesson transcript excludes speech outside the frozen writing window and tolerance");
            transcript.Add(now - 6200, now - 4400, "刚放下题纸");
            Assert(transcript.Read(now - 5000, now) is [{ OffsetMs: 0, Text: "刚放下题纸" }, { OffsetMs: 700 }],
                "lesson transcript includes speech that started 1200 ms before the first stable frame");
            transcript.Add(now - 320, now + 120, "最后检验");
            Assert(transcript.Read(now - 5000, now)[^1] is { OffsetMs: 4680, Text: "最后检验" },
                "lesson transcript includes speech that ended 120 ms after freezing");
            transcript.Add(now - 580, now - 360, "再代回");
            transcript.Add(now - 5400, now - 4900, "整理已知条件");
            transcript.Add(now + 100, now + 450, "尾部片段");
            transcript.Add(now + 500, now + 900, "尾部重复偏移");
            var aligned = transcript.Read(now - 5000, now);
            Assert(aligned.Select(item => item.OffsetMs).SequenceEqual(new[] { 0, 1, 700, 4420, 4680, 5000 }),
                "clamped transcript offsets stay strictly increasing without exceeding the answer duration");
            transcript.Clear();
            transcript.Add(now, now + 500, "换纸前的迟到转写");
            Assert(transcript.Read(now - 5000, now + 1000).Length == 0, "page reset discards stored and late transcriptions");
            var explanation = new ClassroomLessonAudio.Episode();
            explanation.Advance(12000);
            explanation.Add(now, now + 1000, new string('题', 241), 0);
            explanation.Add(now + 5000, now + 7200, "定格后口述", 5000, frozen: true);
            Assert(explanation.Speech() is { Truncated: true, DurationMs: 12000,
                Segments: [{ Text.Length: 240, Frozen: false }, { OffsetMs: 5000, Frozen: true }] },
                "standalone speech retains 240 characters and marks the frozen phase");
            explanation.Advance(288000);
            Assert(explanation.Full, "five minutes of cumulative lesson audio stops further capture");
            explanation.Clear();
            explanation.Add(now, now + 5, "旧题");
            Assert(explanation.Speech() is null, "a late transcript cannot enter a new work item");
            var longLesson = new ClassroomLessonAudio.Episode();
            longLesson.Advance(30000);
            for (var n = 0; n < 25; n++) longLesson.Add(now + n, now + n + 1, "题", n, frozen: true);
            Assert(longLesson.Speech() is { Truncated: true, Segments: { Length: 24 } parts } && parts[0].OffsetMs == 1,
                "standalone explanation keeps the latest 24 segments");
            for (var n = 25; n < 31; n++) longLesson.Add(now + n, now + n + 1, new string('题', 240), n, frozen: true);
            Assert(longLesson.Speech() is { Segments: { Length: 5 } recent } && recent[0].OffsetMs == 26,
                "the 1200-character limit retains the most recent complete speech segments");
            using (var audio = new ClassroomLessonAudio(() => false, modelsReady: () => false))
            {
                audio.SetState(new(now, LessonAudioSource.Local));
                Assert(audio.RequestedSource == LessonAudioSource.Local && !audio.HasInput, "no model leaves the local mic unopened");
                audio.SetState(new(now, LessonAudioSource.Phone));
                Assert(audio.RequestedSource == LessonAudioSource.Phone && !audio.HasInput, "remote audio suppresses local capture without requiring a model");
                audio.SetState(new(now - 1, LessonAudioSource.Off));
                Assert(audio.RequestedSource == LessonAudioSource.Phone, "a stale audio state cannot disable the active source");
                audio.SetState(new(now, LessonAudioSource.Local));
                Assert(audio.RequestedSource == LessonAudioSource.Local && !audio.HasInput, "closing phone audio returns to the requested local source");
                Assert((await audio.SnapshotAsync(now, now - 10000, now, default)).Length == 0, "an unavailable model cannot block visual review");
            }
            const string oldSummary = "VideoBooth phone close route=relay resolution=1920x1080 fpsAvg=25 fpsMin=10 mbps=2.5 freezes=2 freezeSeconds=1.4 limit=bandwidth";
            const string newSummary = "VideoBooth phone close route=relay resolution=1920x1080 fpsAvg=25 fpsMin=10 sourceFps=30 senderFps=28 mbps=2.5 freezes=2 freezeSeconds=1.4 limit=bandwidth";
            Assert(ClassroomWorkshopService.IsPhoneSummary(oldSummary) &&
                ClassroomWorkshopService.IsPhoneSummary(newSummary) &&
                ClassroomWorkshopService.IsPhoneSummary(newSummary + " availKbps=350.125") &&
                ClassroomWorkshopService.IsPhoneSummary(newSummary + " recoveries=2") &&
                ClassroomWorkshopService.IsPhoneSummary(newSummary + " availKbps=350.125 recoveries=2"),
                "receiver accepts legacy and extended phone exit summaries");
            Assert(!ClassroomWorkshopService.IsPhoneSummary(newSummary + " availKbps=192.0.2.100 recoveries=2") &&
                !ClassroomWorkshopService.IsPhoneSummary(newSummary + " recoveries=2.5") &&
                !ClassroomWorkshopService.IsPhoneSummary(newSummary + " recoveries=2 room=private-room") &&
                !ClassroomWorkshopService.IsPhoneSummary(newSummary + "\r\nprivate"),
                "receiver rejects private or invalid values in phone exit summaries");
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
            var bundled = new ClassroomPluginPackage(Path.Combine(root, "BundledPlugins"), "win-x64", trust, archivePath);
            var bundledData = Directory.CreateDirectory(Path.Combine(root, "BundledData")).FullName;
            File.WriteAllText(Path.Combine(bundledData, "scenario.txt"), "quick");
            await using (var initial = new ClassroomWorkshopService(bundled, bundledData))
            {
                initial.SetBinding(binding);
                bool Flag(string key) => JsonSerializer.SerializeToElement(initial.Snapshot()).GetProperty(key).GetBoolean();
                Task<object> Open(CancellationToken token = default) => initial.HandleAsync("open", owner, binding, token);
                Assert(Flag("preparing"), "a new bundled installation reports pending preparation");
                using var leave = new CancellationTokenSource();
                var pending = Open(leave.Token);
                try { await Open(); throw new Exception("accepted a second pending open"); }
                catch (InvalidOperationException) { }
                leave.Cancel();
                try { await pending; throw new Exception("ignored cancelled open"); }
                catch (OperationCanceledException) { }
                await Wait(() => !Flag("preparing"), 20);
                Assert(bundled.Read() is not null && !initial.IsRunning, "leaving the workshop cancels only the open, not installation");
                await Open();
                await Wait(() => Flag("ready"));
                Assert(initial.IsRunning && Flag("enabled"), "one open starts the newly prepared booth");
                await initial.StopAsync();
            }
            var retryPackage = new ClassroomPluginPackage(Path.Combine(root, "RetryPlugins"), "win-x64", trust, archivePath);
            await using (var retry = new ClassroomWorkshopService(retryPackage, bundledData))
            {
                retry.SetBinding(binding);
                using (File.Open(archivePath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    try { await retry.HandleAsync("open", owner, binding, default); throw new Exception("opened locked archive"); }
                    catch (InvalidOperationException) { }
                    Assert(JsonSerializer.SerializeToElement(retry.Snapshot()).GetProperty("retryPreparation").GetBoolean() &&
                        !retry.IsRunning, "a locked bundled ZIP reports retry, not a manual import");
                }
                await retry.HandleAsync("open", owner, binding, default);
                await Wait(() => JsonSerializer.SerializeToElement(retry.Snapshot()).GetProperty("ready").GetBoolean());
                Assert(retry.IsRunning, "one retry finishes provisioning and opens without another click");
            }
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
            string Message() => Status().GetProperty("message").GetString()!;
            Task<object> Operation(string operation) => service.HandleAsync(operation, owner, binding, CancellationToken.None);

            var installer = Path.Combine(root, "InstallFixture");
            Directory.CreateDirectory(installer);
            var transaction = Guid.NewGuid().ToString("N");
            var previousExitCode = Environment.ExitCode;
            var previousError = Console.Error;
            using (var errors = new StringWriter())
            {
                try
                {
                    Console.SetError(errors);
                    Environment.ExitCode = 0;
                    Assert(ClassroomBoothInstall.TryRun(["--install-classroom-booth", "rollback", installer, transaction, "preview"]) &&
                        Environment.ExitCode == 1 && errors.ToString().Contains("有效的本机绑定", StringComparison.Ordinal),
                        "the installer rejects preview scope without a local binding");
                    var profile = Directory.CreateDirectory(ReceiverConfig.InstallationProfileDirectory(installer));
                    File.WriteAllText(Path.Combine(profile.FullName, "config.json"), JsonSerializer.Serialize(binding));
                    Environment.ExitCode = 0;
                    Assert(ClassroomBoothInstall.TryRun(["--install-classroom-booth", "rollback", installer, transaction, "profile"]) &&
                        Environment.ExitCode == 1 && errors.ToString().Contains("必须使用预览安装范围", StringComparison.Ordinal),
                        "the installer rejects profile scope for an isolated preview binding");
                    Environment.ExitCode = 0;
                    Assert(ClassroomBoothInstall.TryRun(["--install-classroom-booth", "rollback", installer, transaction, "preview"]) &&
                        Environment.ExitCode == 0, "matching preview scope handles a rollback with no transaction");
                }
                finally { Console.SetError(previousError); Environment.ExitCode = previousExitCode; }
            }

            const string localOffer = "v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\nc=IN IP4 0.0.0.0\r\na=recvonly\r\n" +
                "a=candidate:1 1 udp 1 127.0.0.1 9000 typ host\r\n";
            Assert(VideoBoothCamera.LocalOffer(localOffer) == localOffer, "host camera accepts a receive-only local video offer");
            var scopedAddress = NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(entry => entry.Address).FirstOrDefault(address => address.IsIPv6LinkLocal && address.ScopeId > 0);
            if (scopedAddress is not null)
            {
                var scoped = localOffer.Replace("127.0.0.1", scopedAddress.ToString());
                var unscoped = localOffer.Replace("127.0.0.1", new IPAddress(scopedAddress.GetAddressBytes()).ToString());
                Assert(VideoBoothCamera.LocalOffer(scoped) == scoped && VideoBoothCamera.LocalOffer(unscoped) == unscoped,
                    "host camera accepts its assigned IPv6 link-local address with or without the zone");
            }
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

            var releaseCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasing = service.AuthorizeCameraOpenAsync(booth, "release-pending", async cancellation =>
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); return true; }
                    finally { releaseCancelled.SetResult(); }
                }, (_, _) => throw new InvalidOperationException("A cancelled release granted capture."), cameraDeadline.Token);
            service.FinishCameraOpen(booth, "release-pending");
            await releaseCancelled.Task.WaitAsync(cameraDeadline.Token);
            await releasing;
            var captureCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var capturing = service.AuthorizeCameraOpenAsync(booth, "capture-pending", _ => Task.FromResult(false), async (_, cancellation) =>
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); }
                finally { captureCancelled.SetResult(); }
            }, cameraDeadline.Token);
            service.FinishCameraOpen(booth, "capture-pending");
            await captureCancelled.Task.WaitAsync(cameraDeadline.Token);
            await capturing;
            Assert(true, "the opening token interrupts both release and capture before relinquishing the handoff");

            var extra = Path.Combine(installed, "unapproved-fixture.txt");
            File.WriteAllText(extra, "synthetic data");
            try { await Operation("open"); throw new Exception("opened with an extra file"); }
            catch (InvalidDataException) { Assert(!service.IsRunning && !Status().GetProperty("enabled").GetBoolean(),
                "host rejects additional files before creating a process and blocks the unverified installation"); }
            File.Delete(extra);
            await Operation("enable");
            var manifestPath = Path.Combine(installed, "plugin.json");
            using (File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try { await Operation("open"); throw new Exception("opened with a temporarily locked manifest"); }
                catch (IOException) { Assert(!service.IsRunning && Status().GetProperty("enabled").GetBoolean(),
                    "a transient file sharing violation leaves the installation enabled for retry"); }
            }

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

            File.WriteAllText(scenarioPath, "close-before-placement");
            var pendingBounds = new TaskCompletionSource<PixelRect?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hidden = service.HandleAsync("open", owner, binding, CancellationToken.None, pendingBounds.Task);
            await Wait(() => hidden.IsCompleted || Message() == "close-before-placement", 15);
            if (hidden.IsCompleted) await hidden;
            File.WriteAllText(Path.Combine(data, "close-before-placement.txt"), "close");
            try { await hidden.WaitAsync(TimeSpan.FromSeconds(8)); throw new Exception("a closed hidden booth returned successfully"); }
            catch (OperationCanceledException)
            {
                using var entry = File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.None);
                Assert(!service.IsRunning && !Ready() && !Status().GetProperty("busy").GetBoolean(),
                    "pipe loss during placement unwinds the launch and releases its files without waiting for a selection");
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

            File.WriteAllText(scenarioPath, "self-close");
            await Operation("open"); await Wait(Ready);
            try { using var locked = File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.None); throw new Exception("the running plugin lost its verification lock"); }
            catch (IOException) { }
            File.WriteAllText(Path.Combine(data, "self-close.txt"), "close");
            await Wait(() => Message().Contains("已关闭", StringComparison.Ordinal), 8);
            using (File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert(!service.IsRunning && !Ready() && !Status().GetProperty("needsAttention").GetBoolean(),
                    "normal self-close releases the verification locks and reports a clean exit");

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

            File.WriteAllText(scenarioPath, "cancel-float");
            await Operation("open");
            Assert(package.Read() is { Enabled: true }, "opening a disabled booth verifies and enables it without a separate action");
            await Wait(() => Message().Contains("启动超时", StringComparison.Ordinal), 50);
            using (File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert(!service.IsRunning && !Ready() && !Status().GetProperty("starting").GetBoolean() &&
                    Status().GetProperty("enabled").GetBoolean() && Status().GetProperty("needsAttention").GetBoolean(),
                    "workshop readiness watchdog ends a stalled launch, releases locks and allows retry");

            File.WriteAllText(scenarioPath, "wrong-hello");
            try { await Operation("open"); throw new Exception("accepted mismatched hello PID"); }
            catch (InvalidOperationException) { checks++; Console.WriteLine("PASS mismatched hello PID is rejected"); }
            await Wait(() => !service.IsRunning);

            File.WriteAllText(scenarioPath, "disconnect");
            await Operation("open"); await Wait(Ready);
            bool? invalidatedOnUi = null;
            void RecordInvalidation() => invalidatedOnUi = Dispatcher.UIThread.CheckAccess();
            service.ReviewInvalidated += RecordInvalidation;
            try { await Operation("open").WaitAsync(TimeSpan.FromSeconds(4)); throw new Exception("accepted disconnected activation"); }
            catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException) { checks++; }
            await Wait(() => !Ready() && !service.IsRunning && Message().Contains("连接中断", StringComparison.Ordinal));
            service.ReviewInvalidated -= RecordInvalidation;
            Assert(Status().GetProperty("needsAttention").GetBoolean(), "unexpected pipe loss invalidates ready and reports a failure");
            Assert(invalidatedOnUi == true, "activation pipe loss releases the workshop operation and invalidates review on the UI thread");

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
            await CheckBuiltInAsync(root, archivePath, trust, owner, binding, Assert, predicate => Wait(predicate, 12));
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

    private static async Task CheckBuiltInAsync(string root, string archive, ClassroomPluginTrust trust, Window owner, ReceiverConfig binding,
        Action<bool, string> assert, Func<Func<bool>, Task> wait)
    {
        var package = new ClassroomPluginPackage(Path.Combine(root, "BuiltInPlugins"), "win-x64", trust);
        using (var candidate = ClassroomPluginPackage.Open(archive)) await package.InstallAsync(candidate, CancellationToken.None);
        package.SetEnabled(true);
        var data = Path.Combine(root, "BuiltInBooth");
        var attempts = 0;
        var policyError = 4551;
        ClassroomPluginProcess RejectLaunch(ClassroomPluginLaunchFiles files, string pipeName, string directory,
            out NamedPipeServerStream pipe, bool prepare)
        {
            attempts++;
            throw ClassroomPluginProcess.ProcessCreationError(policyError);
        }
        await using var service = new ClassroomWorkshopService(package, data)
        {
            LaunchPlugin = RejectLaunch,
            CameraEnvironmentOptions = new CoreWebView2EnvironmentOptions(
                "--disable-features=WebRtcHideLocalIpsWithMdns --use-fake-device-for-media-stream")
        };
        using var opening = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var bounds = Task.FromResult<PixelRect?>(new PixelRect(80, 80, 480, 270));
        var exitCode = Environment.ExitCode;
        var browserFolder = Environment.GetEnvironmentVariable(ClassroomWebViewBrowser.FolderVariable);
        var profileFolder = Environment.GetEnvironmentVariable(ClassroomWebViewBrowser.ProfileVariable);
        var receiverThread = Environment.CurrentManagedThreadId;
        var tokenCheck = JsonSerializer.Serialize(binding.DeviceToken);
        async Task OpenAsync(ReceiverConfig current)
        {
            await service.HandleAsync("open", owner, current, opening.Token, bounds);
            var snapshot = JsonSerializer.SerializeToElement(service.Snapshot());
            assert(service.IsRunning && snapshot.GetProperty("ready").GetBoolean() && !snapshot.GetProperty("needsAttention").GetBoolean(),
                $"simulated CreateProcess {policyError} completes hello, ready and activation without a launch error");
        }
        bool Released()
        {
            if (service.IsRunning) return false;
            try { using var lease = DataDirectoryLease.Acquire(data); return true; }
            catch (IOException) { return false; }
        }
        foreach (var code in new[] { 4551, 1260 })
        {
            policyError = code;
            await OpenAsync(binding);
            var form = System.Windows.Forms.Application.OpenForms.OfType<WorkbenchForm>().Single();
            var check = (Task<(bool, string, int)>)form.Invoke((Func<Task<(bool, string, int)>>)(async () =>
            {
                var core = form.Browser.CoreWebView2;
                await core.ExecuteScriptAsync($$"""
                    (async () => {
                      const response = await fetch('/api/desktop' + location.search);
                      const config = await response.text();
                      const visible = [document.documentElement.outerHTML, config, JSON.stringify(window.nativeBooth),
                        JSON.stringify(localStorage), JSON.stringify(sessionStorage)].join('\n');
                      window.workshopCredentialCheck = response.ok && !visible.includes({{tokenCheck}}) && !/deviceToken|apiKey/i.test(config)
                        && window.nativeBooth.hostCamera === true;
                    })().catch(() => { window.workshopCredentialCheck = false; });
                    """);
                var safe = await core.ExecuteScriptAsync("window.workshopCredentialCheck ?? null");
                for (var attempt = 0; safe == "null" && attempt < 60; attempt++)
                {
                    await Task.Delay(50, opening.Token);
                    safe = await core.ExecuteScriptAsync("window.workshopCredentialCheck ?? null");
                }
                var ready = form.TopMost && form.Visible && Environment.CurrentManagedThreadId != receiverThread &&
                    Thread.CurrentThread.GetApartmentState() == ApartmentState.STA &&
                    string.Equals(core.Environment.UserDataFolder, Path.Combine(data, "browser-profile"), StringComparison.OrdinalIgnoreCase);
                return (ready, safe, form.DeviceDpi);
            }));
            var (topmost, safe, dpi) = await check.WaitAsync(opening.Token);
            assert(topmost && safe == "true", $"built-in STA WebView is visible and topmost at {dpi} DPI, desktop state stays scoped");
            var portFile = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(Path.Combine(data, "ports.json")));
            if (code == 4551)
            {
                // The fallback has no child process. Exercise the real host camera and the release command over its pipe.
                var video = (Task<bool>)form.Invoke((Func<Task<bool>>)(async () =>
                {
                    var core = form.Browser.CoreWebView2;
                    await core.ExecuteScriptAsync("document.getElementById('startCamera').click()");
                    for (var attempt = 0; attempt < 200; attempt++)
                    {
                        if (await core.ExecuteScriptAsync("!!document.querySelector('#stage.has-video video')?.videoWidth") == "true")
                            return true;
                        await Task.Delay(100, opening.Token);
                    }
                    return false;
                }));
                assert(await video.WaitAsync(opening.Token), "4551 fallback displays synthetic camera frames before handoff");
                assert(await service.ReleaseBoothCameraAsync("", opening.Token),
                    "paper collection reclaims the live camera from the 4551 fallback");
                assert(!await service.ReleaseBoothCameraAsync("", opening.Token) && service.IsRunning,
                    "the built-in window stays ready and cannot release the same camera twice");
                form.BeginInvoke((Action)form.Close);
                await wait(() => Released() && JsonSerializer.SerializeToElement(service.Snapshot()).GetProperty("message").GetString()!
                    .Contains("可以重新打开", StringComparison.Ordinal));
            }
            else await service.StopAsync();
            assert(Released() && !System.Windows.Forms.Application.OpenForms.OfType<WorkbenchForm>().Any(),
                "built-in teardown releases its window and data lease");
            using var http = new TcpListener(IPAddress.Any, portFile.GetProperty("http").GetInt32());
            using var https = new TcpListener(IPAddress.Any, portFile.GetProperty("https").GetInt32());
            using var stun = new UdpClient(portFile.GetProperty("stun").GetInt32());
            http.Start(); https.Start();
            assert(true, "built-in HTTP, HTTPS and STUN ports can be rebound after close");
        }
        await OpenAsync(binding);
        var rebound = new ReceiverConfig
        {
            Endpoint = binding.Endpoint, DeviceId = binding.DeviceId,
            ClassId = "another-fixture-class", DeviceToken = binding.DeviceToken
        };
        service.SetBinding(rebound);
        await wait(Released);
        await service.StopAsync();
        assert(attempts == 3 && Environment.ExitCode == exitCode &&
            Environment.GetEnvironmentVariable(ClassroomWebViewBrowser.FolderVariable) == browserFolder &&
            Environment.GetEnvironmentVariable(ClassroomWebViewBrowser.ProfileVariable) == profileFolder,
            "reopen and rebinding release the built-in booth without changing host WebView or exit state");
        await OpenAsync(rebound);
        await service.DisposeAsync();
        assert(Released() && !System.Windows.Forms.Application.OpenForms.OfType<WorkbenchForm>().Any(),
            "disposing the classroom service with the built-in booth open completes shutdown");
    }

    private static async Task CheckPackageAsync(string archivePath, string? installedBrowserFolder)
    {
        var root = Path.Combine(Path.GetTempPath(), "ICeClass-workshop-package-" + Guid.NewGuid().ToString("N"));
        ClassroomWorkshopService? service = null;
        BanbanVoiceWindow? voice = null;
        StudentVoiceWindow? home = null;
        CardQuizHost? quiz = null;
        Window? quizWindow = null;
        try
        {
            // Supply synthetic devices explicitly in both hosts, including when the CI runner is elevated.
            const string fakeCamera = "--use-fake-device-for-media-stream";
            var trust = ClassroomPluginTrust.ReadEmbedded() ?? throw new InvalidOperationException("A signed VideoBooth receipt must be embedded.");
            ClassroomPluginPackage Bundled() => new(Path.Combine(root, "Plugins"), trust.Runtime ?? "win-x64", trust, archivePath);
            var installed = Bundled();
            if (!await installed.ProvisionBundledAsync(CancellationToken.None)) throw new Exception("bundled installation failed");
            installed.SetEnabled(false);
            // Reopen as on a fresh host launch: no manual-import ZIP copy or in-memory hash index.
            var package = Bundled();
            if (package.Read() is not { Enabled: false }) throw new Exception("disabled state did not survive restart");
            Console.WriteLine("PASS signed bundle installs and preserves disabled state until opened");
            var data = Path.Combine(root, "BoothData");
            service = new ClassroomWorkshopService(package, data, installedBrowserFolder: installedBrowserFolder)
            {
                CameraEnvironmentOptions = new CoreWebView2EnvironmentOptions($"--disable-features=WebRtcHideLocalIpsWithMdns {fakeCamera}")
            };
            var binding = new ReceiverConfig { Endpoint = "http://127.0.0.1:1", DeviceId = Guid.NewGuid().ToString(),
                ClassId = Guid.NewGuid().ToString(), ClassName = "展台交接测试", DeviceToken = "synthetic-token", BindingVersion = 1 };
            service.SetBinding(binding);
            await ReadingLocalAssets.EnsureAsync(Path.Combine(root, "ReadingAssets"), CancellationToken.None);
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

            JsonElement Status() => JsonSerializer.SerializeToElement(service.Snapshot());
            var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
            static async Task WaitForAsync(Func<Task<bool>> condition, string message, int seconds = 30)
            {
                var timer = Stopwatch.StartNew();
                while (!await condition())
                {
                    if (timer.Elapsed >= TimeSpan.FromSeconds(seconds)) throw new InvalidOperationException(message);
                    await Task.Delay(40);
                }
            }
            home = new StudentVoiceWindow(binding, (_, _) => Task.CompletedTask, workshop: service) { ShowInTaskbar = false };
            var homeBrowser = ((Control)home.Content!).GetVisualDescendants().OfType<ClassroomBrowser>().Single();
            homeBrowser.InstalledBrowserFolder = installedBrowserFolder;
            service.Changed += () => Dispatcher.UIThread.Post(() => home.SetWorkshopState(service.Snapshot()));
            async Task<bool> HomePage(string condition) => homeBrowser.Core is { } core && await core.ExecuteScriptAsync(condition) == "true";
            const string cardReady = "document.getElementById('detail-dialog')?.open && document.getElementById('workshop-primary')?.getAttribute('aria-disabled') === 'false'";
            async Task<PixelRect> OpenFromWorkshop()
            {
                var capturing = paper.CameraRunning;
                home.OpenWorkshop();
                await WaitForAsync(() => HomePage(cardReady), "The video booth card did not become available.");
                var display = home.Screens.ScreenFromWindow(home) ?? home.Screens.Primary!;
                var bounds = VideoBoothPlacementWindow.DefaultBounds(display.WorkingArea, display.Scaling);
                await homeBrowser.Core!.ExecuteScriptAsync("document.getElementById('workshop-primary').click()");
                await WaitForAsync(async () =>
                {
                    if (desktop.Windows.OfType<VideoBoothPlacementWindow>().Any()) throw new Exception("Workshop still requires a selection mask.");
                    return Status().GetProperty("ready").GetBoolean() && !home.IsVisible && await HomePage("!document.getElementById('detail-dialog').open");
                }, "One workshop click did not complete launch and hide the home window.", 80);
                if (package.Read() is not { Enabled: true } || paper.CameraRunning != capturing || paper.Lesson?.Number != question)
                    throw new InvalidOperationException("Workshop did not enable the booth or disrupted paper capture.");
                return bounds;
            }

            await OpenFromWorkshop();
            Console.WriteLine("PASS one workshop click enables and opens the signed booth without selection or interrupting paper capture");
            await service.StopAsync();

            // Use the real voice-window handoff: constructing a pet directly masks lost binding versions.
            voice = new BanbanVoiceWindow(binding, () => { }, enabled: false, petPreferencePath: Path.Combine(root, "pet.json"), workshop: service);
            voice.ShowPet();
            var pet = desktop.Windows.OfType<BanbanPetWindow>().Single();
            VideoBoothPlacementWindow OpenPlacement()
            {
                pet.PetMenu.ShowPage(pet, size: false, classroom: false, opener: null);
                pet.PetMenu.Actions.Single(action => action.ActionId == "打开视频展台").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return desktop.Windows.OfType<VideoBoothPlacementWindow>().Single();
            }
            var cancelled = OpenPlacement();
            cancelled.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            await WaitForAsync(() => Task.FromResult(!service.IsRunning && pet.PetMenu.Actions.Single(action => action.ActionId == "打开视频展台").IsEnabled),
                "The ring did not finish cancelling the pending booth.");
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
            await placeholderClosed.Task.WaitAsync(TimeSpan.FromSeconds(80));
            if (await overlay.Result != expected || overlay.IsVisible)
                throw new InvalidOperationException("A reverse touch drag did not place the booth at the selected physical bounds.");
            if (!Status().GetProperty("ready").GetBoolean())
                throw new InvalidOperationException("The touch placement did not open a ready booth window.");
            var readyMilliseconds = placementTime.ElapsedMilliseconds;
            if (ReceiverConfig.FieldTrial)
            {
                var form = System.Windows.Forms.Application.OpenForms.OfType<WorkbenchForm>().Single();
                var trialPorts = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(Path.Combine(data, "ports.json")));
                var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
                foreach (var key in new[] { "http", "https" })
                {
                    var port = trialPorts.GetProperty(key).GetInt32();
                    if (!listeners.Any(p => p.Port == port && IPAddress.IsLoopback(p.Address)) ||
                        listeners.Any(p => p.Port == port && !IPAddress.IsLoopback(p.Address)))
                        throw new InvalidOperationException("The trial booth must only listen on loopback.");
                }
                if (trialPorts.GetProperty("stun").GetInt32() != 0 || !paper.CameraRunning)
                    throw new InvalidOperationException("Unexpected trial listener or camera transfer.");
                Task<bool> BoothPage(string script) => (Task<bool>)form.Invoke((Func<Task<bool>>)(async () =>
                    await form.Browser.CoreWebView2.ExecuteScriptAsync(script) == "true"));
                await BoothPage("document.getElementById('startCamera').click(); true");
                await WaitForPaper(state => !state.CameraRunning && state.Lesson.Phase == "paused" && state.Lesson.Number == question,
                    "Hosted booth did not pause paper capture.");
                await WaitForAsync(() => BoothPage("!!document.querySelector('#stage.has-video video')?.videoWidth"), "No synthetic booth frames.");
                await service.StopAsync();
                if (service.IsRunning || System.Windows.Forms.Application.OpenForms.OfType<WorkbenchForm>().Any())
                    throw new InvalidOperationException("Hosted booth remained open after stop.");
                quiz.ActivateCompanionAction(new("collect", Key: paper.Lesson.Key));
                await WaitForPaper(state => state.CameraRunning && state.Lesson.Number == question, "Paper capture failed after booth closed.");
                Console.WriteLine($"PASS trial: signed bundle, Esc, placement ({readyMilliseconds} ms), loopback only, synthetic camera handoff and return.");
                return;
            }
            var expectedExe = Path.Combine(root, "Plugins", ClassroomPluginPackage.PluginId, "ICeClass.VideoBooth.exe");
            Task<IntPtr> WaitForPlacedBooth(Func<AutomationElement, bool> ready) => Task.Run(async () =>
            {
                var waiting = Stopwatch.StartNew();
                while (waiting.Elapsed < TimeSpan.FromSeconds(15))
                {
                    foreach (var process in Process.GetProcessesByName("ICeClass.VideoBooth"))
                    {
                        using (process)
                        {
                            if (!string.Equals(process.MainModule?.FileName, expectedExe, StringComparison.OrdinalIgnoreCase)) continue;
                            var handle = process.MainWindowHandle;
                            if (handle == IntPtr.Zero) continue;
                            var window = AutomationElement.FromHandle(handle);
                            if (!ready(window)) continue;
                            const int captionStyle = 0x00C00000, topmostStyle = 0x8;
                            if (!GetWindowRect(handle, out var bounds)) throw new InvalidOperationException("Cannot read the placed booth window.");
                            var actual = (bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                            var wanted = (expected.X, expected.Y, expected.Right, expected.Bottom);
                            var style = GetWindowLong(handle, -16);
                            var extendedStyle = GetWindowLong(handle, -20);
                            var borderless = (style & captionStyle) == 0 && GetClientRect(handle, out var client) &&
                                client.Right == expected.Width && client.Bottom == expected.Height;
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
            var boothHandle = await WaitForPlacedBooth(window => FindButton(window, "打开摄像头")?.Current.IsEnabled == true);
            string? fixedRuntimeMarker = null;
            if (installedBrowserFolder is not null)
            {
                GetWindowThreadProcessId(boothHandle, out var boothPid);
                var fixedFolder = Path.Combine(ClassroomWebViewPackage.CacheRoot, "WebView2", ClassroomWebViewRuntime.BundledVersion);
                if (boothPid == 0 || !UsesBrowserExecutable(boothPid, fixedFolder))
                    throw new InvalidOperationException("The managed booth did not start a browser from the classroom's fixed runtime.");
                if (Directory.Exists(Path.Combine(Path.GetDirectoryName(expectedExe)!, "browser")))
                    throw new InvalidOperationException("The managed booth still has its own browser directory.");
                Console.WriteLine("PASS the managed booth and classroom reused the same fixed WebView2: " + fixedFolder);
                fixedRuntimeMarker = Path.Combine(fixedFolder, ".iceclass-cab-sha256");
                try
                {
                    using var marker = File.Open(fixedRuntimeMarker, FileMode.Open, FileAccess.Read, FileShare.None);
                    throw new InvalidOperationException("The running booth did not hold the prepared runtime marker.");
                }
                catch (IOException error) when ((error.HResult & 0xFFFF) == 32)
                { Console.WriteLine("PASS the shared fixed runtime stays locked for the booth process"); }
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
            if (fixedRuntimeMarker is not null)
            {
                using var marker = File.Open(fixedRuntimeMarker, FileMode.Open, FileAccess.Read, FileShare.None);
                Console.WriteLine("PASS stopping the booth releases the fixed runtime verification locks");
            }
            var portsPath = Path.Combine(data, "ports.json");
            var ports = File.ReadAllText(portsPath);
            var reopening = Stopwatch.StartNew();
            expected = await OpenFromWorkshop();
            Console.WriteLine("PASS workshop reopens at default size in one step and keeps home hidden");
            reopening.Stop();
            if (File.ReadAllText(portsPath) != ports) throw new Exception("the isolated plugin did not reuse existing offline ports");
            var reopenedHandle = await WaitForPlacedBooth(window => window.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)).Cast<AutomationElement>()
                .Any(button => button.Current.IsEnabled && button.Current.Name.StartsWith("打开 ", StringComparison.Ordinal)));
            if (await Task.Run(() => FindButton(AutomationElement.FromHandle(reopenedHandle), "定格画面")?.Current.IsEnabled == true))
                throw new InvalidOperationException("Restoring the saved camera opened capture on the signed booth.");
            Console.WriteLine("PASS the reopened signed booth prefills the saved camera and waits for manual capture");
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
            voice?.Shutdown();
            home?.Close();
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out NativeBounds bounds);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", ExactSpelling = true)]
    private static extern int GetWindowLong(IntPtr window, int index);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBounds { public int Left, Top, Right, Bottom; }
}
