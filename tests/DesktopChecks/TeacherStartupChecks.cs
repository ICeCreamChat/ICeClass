using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ICeClass.Desktop;
using ICeClass.Updates;

internal static class TeacherStartupChecks
{
    private const string Executable = "ICeClass.Desktop.exe";
    private const string ProfileCookie = "update_fixture";

    internal static async Task RunAsync(string healthyClient, string brokenClient, string root)
    {
        var data = Path.Combine(root, "existing teacher data 教师");
        var profile = LaunchOptions.Parse(["--data-dir", data]);
        if (Mutex.TryOpenExisting(@"Local\" + profile.InstanceName, out var existing))
        {
            existing.Dispose();
            throw new InvalidOperationException("The teacher startup test profile is already in use.");
        }

        var install = Path.Combine(root, "installed");
        var updates = Path.Combine(install, ".updates");
        var settings = Path.Combine(data, "settings.json");
        var executable = Path.Combine(install, Executable);
        Directory.CreateDirectory(updates);
        File.Copy(healthyClient, executable);
        var healthyHash = Digest(executable);

        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var endpoint = "http://127.0.0.1:" + ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        new DesktopSettings { Endpoint = endpoint, CloseToTray = false }.Save(data);
        var originalSettings = File.ReadAllText(settings);
        using var school = new HttpListener();
        using var initialSchool = new CancellationTokenSource();
        using var restoredSchool = new CancellationTokenSource();
        school.Prefixes.Add(endpoint + "/");
        var restoredSessions = 0;

        Process StartClient(params string[] updateArguments) =>
            Start(executable, ["--data-dir", data, .. updateArguments]);

        async Task ServeSchool(bool seedCookie, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                HttpListenerContext request;
                try { request = await school.GetContextAsync(); }
                catch (HttpListenerException) when (token.IsCancellationRequested) { return; }
                using var response = request.Response;
                if (request.Request.Url?.AbsolutePath == "/ready")
                {
                    if (request.Request.Cookies[ProfileCookie]?.Value == "old-session")
                        Interlocked.Increment(ref restoredSessions);
                    response.StatusCode = 204;
                    continue;
                }
                if (request.Request.Url?.AbsolutePath != "/") { response.StatusCode = 404; continue; }
                if (seedCookie)
                    response.Headers.Add("Set-Cookie", ProfileCookie + "=old-session; Max-Age=3600; Path=/; HttpOnly");
                response.ContentType = "text/html; charset=utf-8";
                response.Headers.Add("Cache-Control", "no-store");
                await response.OutputStream.WriteAsync("""
                    <!doctype html><title>ICeClass update fixture</title><main>Teacher startup check</main>
                    <script>if (window.ICeClassTeacherHost?.workbenchHeader) fetch('/ready');</script>
                    """u8.ToArray());
            }
        }

        try
        {
            school.Start();
            var serve = ServeSchool(seedCookie: true, initialSchool.Token);
            using (var original = StartClient())
            {
                await Until(() => Volatile.Read(ref restoredSessions) > 0, "The old profile must reach the school page and save its cookie");
                await CloseAsync(original);
            }
            initialSchool.Cancel();
            school.Stop();
            await serve;

            var legacyMarker = Path.Combine(updates, "desktop-started.ok");
            using (var offline = StartClient("--update-marker", legacyMarker))
            {
                await Until(() => ReadText(legacyMarker) == "started", "The older updater must be confirmed with the school offline");
                await Until(() => ReadText(Path.Combine(data, "desktop-activity.jsonl")).Contains("加载失败", StringComparison.Ordinal),
                    "The school connection must reach its normal recoverable failure state");
                Assert(!offline.HasExited, "A healthy offline client must keep running");
                await CloseAsync(offline);
            }
            Console.WriteLine("PASS teacher startup: local readiness confirms with the school offline, including the legacy marker");

            school.Start();
            serve = ServeSchool(seedCookie: false, restoredSchool.Token);
            var previousSessions = Volatile.Read(ref restoredSessions);
            var attempt = Guid.NewGuid().ToString("N");
            int exitedClient;
            using (var recovered = StartClient("--incremental-update-started", "--update-marker=incremental-" + attempt))
            {
                exitedClient = recovered.Id;
                var marker = Path.Combine(updates, "incremental-started.ok");
                await Until(() => ReadText(marker) == $"{attempt}:{recovered.Id}", "The new marker must identify the current attempt and process");
                await Until(() => Volatile.Read(ref restoredSessions) > previousSessions, "The school page must recover with its saved cookie");
                await Until(() => ReadText(Path.Combine(updates, "incremental-healthy.ok")) == $"{attempt}:{recovered.Id}",
                    "The teacher window must confirm local health after the initial readiness check");
                await CloseAsync(recovered);
            }
            Console.WriteLine("PASS teacher startup: the same profile reconnects to the school and uses the current attempt marker");

            var staged = Path.Combine(updates, "9.0.0-0123456789abcdef", "files", Executable);
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            File.Copy(brokenClient, staged);
            using var signer = new UpdateSigningFixture();
            var pending = signer.Pending("teacher", "9.0.0", Executable, [new(Executable, staged, new FileInfo(staged).Length, Digest(staged))]);
            UpdateInstaller.SavePending(install, pending, DesktopUpdates.CurrentVersion, signer.Trust);
            var script = Path.Combine(updates, "apply-incremental-update.ps1");
            File.WriteAllText(script, UpdateInstaller.ApplyScript, new UTF8Encoding(true));
            var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var resume = "b64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(new LaunchOptions(data, null, true).RestartArguments()));
            previousSessions = Volatile.Read(ref restoredSessions);
            using var helper = Start(powershell, ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                exitedClient.ToString(), install, Executable, Digest(Path.Combine(updates, "pending.json")), resume], windowsPowerShell: true);
            try { await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(70)); }
            catch (TimeoutException)
            {
                if (!helper.HasExited) helper.Kill();
                await helper.WaitForExitAsync();
                throw;
            }
            var errorLog = Path.Combine(updates, "last-error.txt");
            Assert(helper.ExitCode == 0 && Digest(executable) == healthyHash &&
                File.Exists(errorLog) && File.ReadAllText(errorLog).Contains("did not confirm startup", StringComparison.Ordinal),
                "A newer executable with a broken bundled bridge must fail confirmation and restore the previous executable");
            Assert(!File.Exists(Path.Combine(updates, "applying.json")) && !File.Exists(Path.Combine(updates, "install-journal.json")),
                "The completed rollback must clear its recovery journal");
            Assert(ReadText(Path.Combine(data, "desktop.log")).Contains("教师端内置操作桥未能完成本机就绪检查", StringComparison.Ordinal),
                "The replacement must have reached the local bridge check and reported the fault before rollback");
            await Until(() => Volatile.Read(ref restoredSessions) > previousSessions, "The restored client must open with the previous WebView2 profile");
            Assert(File.ReadAllText(settings) == originalSettings, "Confirmation and rollback must preserve existing teacher settings");
            Console.WriteLine("PASS teacher startup: a signed executable with a broken local bridge rolls back and reopens with the old settings and session");
            restoredSchool.Cancel();
            school.Stop();
            await serve;
        }
        finally
        {
            // The installer starts a new process. Limit cleanup to the executable in this test installation.
            foreach (var candidate in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Executable)))
            {
                using var process = candidate;
                string? path;
                try { path = process.MainModule?.FileName; }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { continue; }
                if (string.Equals(path, executable, StringComparison.OrdinalIgnoreCase)) await CloseAsync(process);
            }
        }
    }

    private static Process Start(string executable, string[] arguments, bool windowsPowerShell = false)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        if (windowsPowerShell) start.Environment.Remove("PSModulePath");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Cannot start " + executable);
    }

    private static async Task CloseAsync(Process process)
    {
        if (process.HasExited) return;
        if (process.CloseMainWindow()) await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(5000));
        if (process.HasExited) return;
        process.Kill();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static string ReadText(string path)
    {
        try { return File.ReadAllText(path); }
        catch (IOException) { return ""; }
    }

    private static string Digest(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static async Task Until(Func<bool> condition, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert(watch.Elapsed < TimeSpan.FromSeconds(25), message);
            await Task.Delay(100);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
