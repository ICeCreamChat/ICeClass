using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ICeClass.Receiver;
using ICeClass.Updates;

internal static class PortableChecks
{
    private static ReceiverConfig Fixture() => new()
    {
        Endpoint = new UriBuilder("http", "localhost", 1).Uri.GetLeftPart(UriPartial.Authority),
        ClassId = "portable-test-class", ClassName = "便携演练", DeviceId = "portable-test-device",
        DeviceToken = "fixture-only", StartWithWindows = true,
    };

    internal static async Task RunAsync(string root)
    {
        Environment.SetEnvironmentVariable("ICECLASS_ACCEPTANCE_PROFILE", "1");
        Check(ReceiverConfig.UsesAcceptanceProfile && !ReceiverConfig.UsesPortableMode, "existing acceptance profile still works");
        Check(!VoiceResourceFiles.CreateResources().ReadOnly, "acceptance profile can replenish voice resources");
        var installedRoot = ReceiverPaths.DataRoot;
        Check(installedRoot == ReceiverConfig.InstallationProfileDirectory(AppContext.BaseDirectory) &&
            BanbanVoiceModels.CacheDirectory("fixture") == Path.Combine(installedRoot, "Voice", "fixture"),
            "acceptance mode keeps local model caches under its own profile");
        ReceiverPaths.InitializePortable(root);
        Check(ReceiverConfig.UsesPortableMode && !ReceiverConfig.UsesAcceptanceProfile,
            "portable startup retains the real classroom service path even with the acceptance flag inherited");
        Check(VoiceResourceFiles.CreateResources().ReadOnly, "portable voice resources stay read-only");
        Check(!ReceiverConfig.AllowsInstallIntegration && !new ReceiverConfig().StartWithWindows,
            "portable disables shortcuts, startup registration and automatic/pending updates");
        Check(ReceiverPaths.DataRoot == root && ReceiverPaths.DataRoot != installedRoot &&
            ReceiverPaths.PluginDirectory(AppContext.BaseDirectory) == Path.Combine(root, "Receiver", "Plugins") &&
            ReceiverPaths.BoothData == Path.Combine(root, "Receiver", "VideoBooth", "data") &&
            ClassroomAgentPolicy.Root == Path.Combine(root, "ComputerControl") &&
            BanbanVoiceModels.CacheDirectory("fixture") == Path.Combine(root, "Voice", "fixture"),
            "settings, plugin, voice and computer control data resolve to the USB run directory");
        var binding = Fixture();
        Check(!ReceiverConfig.TryLoad(out _), "fresh portable mode never imports the machine binding");
        ReceiverConfig.Save(binding);
        Check(ReceiverConfig.TryLoad(out var loaded) && loaded.DeviceId == binding.DeviceId && !loaded.StartWithWindows &&
            File.Exists(Path.Combine(root, "Receiver", "config.json")),
            "portable binding round-trips in the isolated profile with startup disabled");
        Check(ClassroomIslandPreferencesStore.PathFor(binding) == Path.Combine(root, "Receiver", "island-settings.json"),
            "loopback portable testing also keeps timetable settings in the portable profile");
        var log = Path.Combine(root, "logs", "receiver.log");
        AppLog.Info("Portable fixture log");
        Check(File.Exists(log), "receiver logging uses the portable directory");

        var quizPath = Path.Combine(root, "CardQuiz", CardQuizService.BindingKey(binding), "sessions");
        try
        {
            CardQuizService.For(binding).Store.SaveCache("context", new JsonObject { ["classId"] = binding.ClassId });
            ReadingOfflineService.For(binding);
            Check(Directory.Exists(quizPath) && Directory.Exists(Path.Combine(root, "ReadingData")),
                "paper and reading offline services can create their live stores in portable mode");
        }
        finally { CardQuizService.Stop(); ReadingOfflineService.Stop(); }

        var updater = new ReceiverUpdateService();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var result = await updater.CheckAndDownloadAsync(binding, null, canceled.Token);
        Check(!result.UpdateAvailable && ReceiverUpdateService.PendingVersion() is null &&
            !updater.TryLaunchInstaller(new ReceiverUpdateResult(true, "99.0.0", null), out _),
            "portable mode does not check, download, or launch an update");

        var scope = InstanceActivation.PortableScope(root);
        Check(scope.StartsWith(".portable.", StringComparison.Ordinal) &&
            scope == InstanceActivation.PortableScope(root.ToUpperInvariant() + Path.DirectorySeparatorChar) &&
            scope != InstanceActivation.PortableScope(root + "1"), "portable instance scope is stable and independent");
        InstanceActivation.Scope = scope;
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            InstanceActivation.Listen(() => { }, requestExit: () => exit.TrySetResult());
            if (!InstanceActivation.RequestPortableExit()) throw new InvalidOperationException("Portable quit pipe did not respond.");
            await exit.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Console.WriteLine("PASS portable quit uses the current user's scoped activation pipe");
        }
        finally { InstanceActivation.Stop(); }
    }

    internal static void CheckAssets(string root, string classroom)
    {
        ReceiverPaths.InitializePortable(root);
        AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", Path.GetFullPath(classroom) + Path.DirectorySeparatorChar);
        Check(SenseVoiceRecognizer.CanOpenModelPath(AppContext.BaseDirectory),
            "the application manifest enables native inference from the removable-media path");
        ClassroomWebViewChecks.CheckLocalVoice();
        var voiceCache = Path.Combine(root, "Voice");
        var keywords = Path.Combine(voiceCache, "wenetspeech-kws-20240101", "banban-keywords.txt");
        Check(new FileInfo(keywords).Length < 1024 && Directory.EnumerateFiles(voiceCache, "*", SearchOption.AllDirectories)
            .All(path => path == keywords || Path.GetRelativePath(voiceCache, path).StartsWith("melo-", StringComparison.Ordinal)),
            "the local cache contains the unpacked TTS model and the small generated wake vocabulary only");
        var ui = new Thread(() => AppBuilder.Configure<IslandCheckHost>().UsePlatformDetect()
            .AfterSetup(_ => Dispatcher.UIThread.Post(async () =>
            {
                var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
                    await using var workshop = new ClassroomWorkshopService();
                    var owner = new Window();
                    var binding = Fixture();
                    var snapshot = JsonSerializer.SerializeToElement(workshop.Snapshot());
                    Check(snapshot.GetProperty("enabled").GetBoolean() && snapshot.GetProperty("version").GetString() == ClassroomPluginTrust.ReadEmbedded()?.Version,
                        "portable launch prepared and enabled signed VideoBooth matching the embedded receipt");
                    await workshop.HandleAsync("open", owner, binding, timeout.Token);
                    while (!JsonSerializer.SerializeToElement(workshop.Snapshot()).GetProperty("ready").GetBoolean())
                        await Task.Delay(100, timeout.Token);
                    Check(workshop.IsRunning, "signed portable VideoBooth starts in AppContainer and initializes the fixed WebView2 browser");
                    await workshop.StopAsync();
                    Check(!workshop.IsRunning, "portable VideoBooth quits through the host protocol");
                    desktop.Shutdown(0);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                    Environment.ExitCode = 1;
                    desktop.Shutdown(1);
                }
            }))
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown));
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
    }

    private static void Check(bool actual, string name)
    {
        if (!actual) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }
}
