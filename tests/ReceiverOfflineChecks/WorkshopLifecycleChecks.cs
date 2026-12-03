using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ICeClass.Receiver;
using Microsoft.Win32.SafeHandles;

// Real Windows processes, AppContainer, named pipe and loopback sockets over isolated fixture data.
internal static class WorkshopLifecycleChecks
{
    private const string Png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWQ0AAAAASUVORK5CYII=";
    private const string IdleChild = "ICeClass.WorkshopCheck.IdleChild";
    internal static void Run(string? package = null) => AppBuilder.Configure<IslandCheckHost>().UsePlatformDetect()
        .AfterSetup(builder => Dispatcher.UIThread.Post(() => _ = package is null ? CheckAsync() : CheckPackageAsync(package)))
        .StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);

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
                foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(AppContext.BaseDirectory, file);
                    if (relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase))
                        zip.CreateEntryFromFile(file, relative.Replace('\\', '/'), CompressionLevel.Fastest);
                }
                zip.CreateEntryFromFile(Path.Combine(AppContext.BaseDirectory, "ICeClass.ReceiverOfflineChecks.exe"), "ICeClass.VideoBooth.exe", CompressionLevel.Fastest);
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
            bool Ready() => JsonSerializer.SerializeToElement(service.Snapshot()).GetProperty("ready").GetBoolean();
            Task<object> Operation(string operation) => service.HandleAsync(operation, owner, binding, CancellationToken.None);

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

    private static async Task CheckPackageAsync(string archivePath)
    {
        var root = Path.Combine(Path.GetTempPath(), "ICeClass-workshop-package-" + Guid.NewGuid().ToString("N"));
        ClassroomWorkshopService? service = null;
        try
        {
            var package = new ClassroomPluginPackage(Path.Combine(root, "Plugins"), "win-x64", ClassroomPluginTrust.ReadEmbedded());
            using (var candidate = ClassroomPluginPackage.Open(archivePath)) await package.InstallAsync(candidate, CancellationToken.None);
            if (package.Read() is not { Enabled: false }) throw new Exception("fresh package was enabled");
            Console.WriteLine("PASS real package validates and starts disabled");
            package.SetEnabled(true);
            var data = Path.Combine(root, "BoothData");
            service = new ClassroomWorkshopService(package, data);
            var binding = new ReceiverConfig { Endpoint = "http://127.0.0.1:1", DeviceId = "synthetic-device", ClassId = "synthetic-class", DeviceToken = "synthetic-token" };
            service.SetBinding(binding);
            async Task OpenAndWait()
            {
                await service.HandleAsync("open", new Window(), binding, CancellationToken.None);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                while (!JsonSerializer.SerializeToElement(service.Snapshot()).GetProperty("ready").GetBoolean())
                {
                    if (!service.IsRunning) throw new Exception("real plugin exited before ready");
                    await Task.Delay(50, deadline.Token);
                }
            }
            await OpenAndWait();
            Console.WriteLine("PASS real plugin hello and WebView2 ready authenticate over the host pipe");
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
            await OpenAndWait();
            if (File.ReadAllText(portsPath) != ports) throw new Exception("the isolated plugin did not reuse existing offline ports");
            await service.StopAsync();
            Console.WriteLine("PASS previous booth data and browser profile allow a clean reopen");
            Console.WriteLine("PASS real plugin package lifecycle; isolated fixture: " + root);
        }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        finally
        {
            if (service is not null) try { await service.DisposeAsync(); } catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            ((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!).Shutdown(Environment.ExitCode);
        }
    }

    internal static async Task FakePluginAsync(string pipeName)
    {
        if (pipeName == IdleChild) { await Task.Delay(TimeSpan.FromSeconds(50)); return; }
        // The managed launch passes the isolated fixture's writable data directory.
        var data = Path.GetFullPath(Environment.GetCommandLineArgs()[^1]);
        var root = Path.GetDirectoryName(data)!;
        if (!Path.GetFileName(root).StartsWith("ICeClass-workshop-lifecycle-", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected fixture folder");
        var scenario = File.ReadAllText(Path.Combine(data, "scenario.txt"));
        if (!IsProcessInJob(Process.GetCurrentProcess().Handle, IntPtr.Zero, out var inJob) || !inJob ||
            Environment.GetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER") is not null ||
            Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS") is not null)
            throw new InvalidOperationException("Fixture launch did not enforce Windows job or environment checks");
        CheckAppContainerToken();
        File.WriteAllText(Path.Combine(data, "launch-check.txt"), "appcontainer-job");
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            var owner = identity.Owner;
            var ownerIsAdministrator = owner?.IsWellKnown(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid);
            File.WriteAllText(Path.Combine(data, "fixture-token.txt"), $"Same user and owner: {identity.User == owner}. Administrator owner: {ownerIsAdministrator}.");
        }
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var saidHello = false;
        try
        {
            await pipe.ConnectAsync(lifetime.Token);
            Task Send(string type, string id, object payload) => ClassroomPluginProtocol.WriteAsync(pipe, type, id, payload, lifetime.Token);
            await Send("hello", Guid.NewGuid().ToString("N"), new { pluginId = ClassroomPluginPackage.PluginId, processId = Environment.ProcessId + (scenario == "wrong-hello" ? 1 : 0) });
            saidHello = true;
            if (scenario == "slow-ready") await Task.Delay(16000, lifetime.Token);
            if (scenario == "normal")
            {
                var result = Path.Combine(data, "isolation-check.txt");
                try
                {
                    var config = Path.Combine(root, "ReceiverData", "config.json");
                    AssertDenied(() => File.OpenRead(config));
                    AssertDenied(() => File.Open(config, FileMode.Open, FileAccess.Write));
                    AssertDenied(() => File.Open(Path.Combine(Environment.CurrentDirectory, "unexpected.txt"), FileMode.CreateNew));
                    if (File.ReadAllText(Path.Combine(data, "existing-profile", "settings.txt")) != "old fixture settings")
                        throw new InvalidOperationException("The fixture could not reuse pre-isolation data");
                    var temp = Path.GetFullPath(Path.GetTempPath());
                    var localProfile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!temp.StartsWith(data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                        !temp.StartsWith(localProfile + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"The fixture did not receive a scoped temporary directory. Temp={temp} Profile={localProfile}");
                    File.WriteAllText(Path.Combine(temp, "temp-write.txt"), "fixture only");
                    await VerifyLoopbackAsync(lifetime.Token);
                    File.WriteAllText(result, "scoped-file-access-and-loopback");
                }
                catch (Exception error) { File.WriteAllText(result, error.ToString()); throw; }
            }
            if (scenario == "stubborn-exit")
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                foreach (var value in new[] { "--iceclass-pipe", IdleChild, "--data", data })
                    start.ArgumentList.Add(value);
                using var child = Process.Start(start) ?? throw new Exception("Could not launch harmless idle fixture");
                File.WriteAllText(Path.Combine(data, "child-id.txt"), child.Id.ToString());
            }
            await Send("ready", Guid.NewGuid().ToString("N"), new { });
            while (true)
            {
                var command = await ClassroomPluginProtocol.ReadAsync(pipe, lifetime.Token);
                if (scenario == "disconnect") return;
                if (command.Type == "freeze_frame")
                {
                    if (scenario == "late-frame") await Task.Delay(300, lifetime.Token);
                    await Send("frame", command.RequestId, new { dataUrl = Png, width = 1, height = 1, capturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                }
                else
                {
                    await Send("ack", command.RequestId, new { });
                    if (command.Type != "exit") continue;
                    if (scenario == "stubborn-exit")
                        await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token);
                    return;
                }
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            if (!saidHello) File.WriteAllText(Path.Combine(data, "fixture-before-hello.txt"), error.ToString());
        }
    }

    private static void AssertDenied(Func<FileStream> open)
    {
        try { using var file = open(); }
        catch (UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("AppContainer had access to a protected fixture file");
    }

    private static async Task VerifyLoopbackAsync(CancellationToken token)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            using var client = new TcpClient();
            await client.ConnectAsync(endpoint.Address, endpoint.Port, token);
            using var accepted = await listener.AcceptTcpClientAsync(token);
        }
        finally { listener.Stop(); }

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var packet = new byte[] { 42 };
        await udp.SendAsync(packet, (IPEndPoint)udp.Client.LocalEndPoint!, token);
        var received = await udp.ReceiveAsync(token);
        if (!packet.AsSpan().SequenceEqual(received.Buffer)) throw new InvalidOperationException("UDP loopback data mismatched");
    }

    private static void CheckAppContainerToken()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var token = identity.AccessToken;
        const int capacity = 256;
        var buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            void Query(int informationClass, int size)
            {
                if (!GetTokenInformation(token, informationClass, buffer, size, out _))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            Query(29, sizeof(uint)); // TokenIsAppContainer
            if (Marshal.ReadInt32(buffer) == 0) throw new InvalidOperationException("The child was not in an AppContainer");
            Query(25, capacity); // TokenIntegrityLevel
            var integrity = new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value;
            if (integrity != "S-1-16-4096") throw new InvalidOperationException("The AppContainer lacked low integrity");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, IntPtr information, int size, out int requiredSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [MarshalAs(UnmanagedType.Bool)] out bool inJob);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr securityAttributes);
}
