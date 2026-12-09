using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using ICeClass.Receiver;
using Microsoft.Win32.SafeHandles;

internal static partial class WorkshopLifecycleChecks
{
    private const string Png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWQ0AAAAASUVORK5CYII=";
    private const string IdleChild = "ICeClass.WorkshopCheck.IdleChild";
    private const int EarlyExitCode = 42;
    private const string FloatHelloState = "fixture-float-hello ";

    internal static async Task FakePluginAsync(string pipeName)
    {
        if (pipeName == IdleChild) { await Task.Delay(TimeSpan.FromSeconds(50)); return; }
        // The managed launch passes the isolated fixture's writable data directory.
        var data = Path.GetFullPath(Environment.GetCommandLineArgs()[4]);
        var root = Path.GetDirectoryName(data)!;
        if (!Path.GetFileName(root).StartsWith("ICeClass-workshop-lifecycle-", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected fixture folder");
        var scenario = File.ReadAllText(Path.Combine(data, "scenario.txt"));
        if (!IsProcessInJob(Process.GetCurrentProcess().Handle, IntPtr.Zero, out var inJob) || !inJob ||
            Environment.GetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER") is not null ||
            Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS") is not null)
            throw new InvalidOperationException("Fixture launch did not enforce Windows job or environment checks");
        CheckAppContainerToken();
        if (scenario == "exit-before-connect")
        {
            Environment.ExitCode = EarlyExitCode;
            return;
        }
        File.WriteAllText(Path.Combine(data, "launch-check.txt"), "appcontainer-job");
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        try
        {
            await pipe.ConnectAsync(lifetime.Token);
            Task Send(string type, string id, object payload) => ClassroomPluginProtocol.WriteAsync(pipe, type, id, payload, lifetime.Token);
            await Send("hello", Guid.NewGuid().ToString("N"), new { pluginId = "iceclass.video-booth", processId = Environment.ProcessId + (scenario == "wrong-hello" ? 1 : 0) });
            if (scenario == "cancel-float")
            {
                await Send("state", Guid.NewGuid().ToString("N"), new { message = FloatHelloState + Environment.ProcessId });
                await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token);
                return;
            }
            if (scenario == "slow-ready") await Task.Delay(16000, lifetime.Token);
            if (scenario == "normal")
            {
                var result = Path.Combine(data, "isolation-check.txt");
                try
                {
                    var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
                    if (!string.Equals(runtime, Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The fixture did not load its packaged .NET runtime.");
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
            if (scenario is "self-close" or "close-before-placement")
            {
                if (scenario == "close-before-placement")
                    await Send("state", Guid.NewGuid().ToString("N"), new { message = scenario });
                while (!File.Exists(Path.Combine(data, scenario + ".txt"))) await Task.Delay(30, lifetime.Token);
                return;
            }
            while (true)
            {
                var command = await ClassroomPluginProtocol.ReadAsync(pipe, lifetime.Token);
                if (scenario == "disconnect") { Environment.ExitCode = EarlyExitCode; return; }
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
        catch (Exception error) when (error is IOException or OperationCanceledException) { }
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
}
