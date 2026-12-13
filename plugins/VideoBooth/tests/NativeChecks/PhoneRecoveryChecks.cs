using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ICeClass.VideoBooth;
using ICeClass.VideoBooth.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class PhoneRecoveryChecks
{
    internal static async Task Run(Form owner)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ICeClass.VideoBooth.Fix1", Guid.NewGuid().ToString("N"));
        var configurationDirectory = Path.Combine(directory, "application");
        var dataDirectory = Path.Combine(directory, "data");
        var keyDirectory = Path.Combine(dataDirectory, "managed-preparation");
        Directory.CreateDirectory(configurationDirectory);
        Directory.CreateDirectory(keyDirectory);
        await File.WriteAllTextAsync(Path.Combine(configurationDirectory, "preparation-service.json"),
            JsonSerializer.Serialize(new { url = "http://127.0.0.1:9/", cameraDomain = "camera.invalid" }));
        var originalBaseDirectory = AppContext.BaseDirectory;
        Exception? unhandled = null;
        ThreadExceptionEventHandler onUnhandled = (_, args) => unhandled = args.Exception;
        Application.ThreadException += onUnhandled;
        AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", configurationDirectory);
        try
        {
            Program.Expect(AppContext.BaseDirectory == configurationDirectory, "phone preparation configuration isolated from installed application");

            var relayReady = false;
            var roomReady = false;
            var slowProbe = false;
            var probeCount = 0;
            var registeredRooms = new ConcurrentQueue<string>();
            var deletedRooms = new ConcurrentQueue<string>();
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = configurationDirectory });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            await using var relay = builder.Build();
            relay.MapGet("/availability", async (CancellationToken cancellation) =>
            {
                Interlocked.Increment(ref probeCount);
                if (Volatile.Read(ref slowProbe)) await Task.Delay(TimeSpan.FromMilliseconds(3300), cancellation);
                return Results.Json(new { product = "VideoBooth Online", ready = Volatile.Read(ref relayReady) });
            });
            relay.MapPost("/api/rooms", (RoomRegistration room) =>
            {
                if (!Volatile.Read(ref roomReady)) return Results.StatusCode(503);
                registeredRooms.Enqueue(room.Id);
                return Results.Json(new { requireApproval = true, iceServers = Array.Empty<object>() });
            });
            relay.MapDelete("/api/rooms/{id}", (string id) =>
            {
                deletedRooms.Enqueue(id);
                return Results.NoContent();
            });
            await relay.StartAsync();
            var relayUrl = relay.Urls.Single();

            await using var server = await Task.Run(() => BoothServer.Start(dataDirectory, managed: true));
            using var window = new WorkbenchForm(server);
            window.Show(owner);
            await window.Initialized.WaitAsync(TimeSpan.FromSeconds(30));
            async Task<string> Script(string code) => await window.Browser.CoreWebView2.ExecuteScriptAsync(code);
            const string readyStatus = "微信或相机扫码";
            const string failedStatus = "手机连接准备失败：";
            const string statusText = "document.getElementById('phoneStatus').textContent";
            async Task PrepareAndWait(string status, string operation, string? previousRoom = null)
            {
                unhandled = null;
                await Script("document.getElementById(document.getElementById('phonePanel').hidden ? 'choosePhone' : 'preparePhone').click()");
                var elapsed = Stopwatch.StartNew();
                var statusMatches = statusText + ".startsWith(" + JsonSerializer.Serialize(status) + ")";
                while (elapsed.Elapsed < TimeSpan.FromSeconds(8) && !window.IsDisposed)
                {
                    if (unhandled is not null) throw new InvalidOperationException(operation + " escaped the async web message boundary.", unhandled);
                    if ((previousRoom is null || server.Registration.Id != previousRoom) && await Script(statusMatches) == "true") return;
                    await Task.Delay(40);
                }
                throw new InvalidOperationException(operation + " did not reach the expected status and room.");
            }

            var keyFile = Path.Combine(keyDirectory, "device-key.pem");
            foreach (var (name, pem) in new[]
            {
                ("blank", "   \r\n"),
                ("truncated", "-----BEGIN PRIVATE KEY-----\nMII"),
                ("invalid DER", "-----BEGIN PRIVATE KEY-----\nAQID\n-----END PRIVATE KEY-----")
            })
            {
                var bytes = Encoding.UTF8.GetBytes(pem);
                await File.WriteAllBytesAsync(keyFile, bytes);
                await PrepareAndWait(failedStatus, name + " PEM recovery");
                Program.Expect(!window.IsDisposed && unhandled is null, name + " PEM displays recoverable error and keeps actual window alive");
                Program.Expect((await File.ReadAllBytesAsync(keyFile)).SequenceEqual(bytes), name + " persisted PEM is preserved for recovery");
                Program.Expect(await Script("window.booth.ready && document.getElementById('phoneStatus').classList.contains('error') && !document.getElementById('status').classList.contains('error')") == "true",
                    name + " error leaves the page ready and is shown only in the phone panel");
            }
            var legacyError = await Script(statusText);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var profile = await http.GetByteArrayAsync($"http://127.0.0.1:{server.HttpPort}/certificate.mobileconfig");
            var text = Encoding.UTF8.GetString(profile);
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            var xml = XDocument.Load(reader);
            string[] Values(string key) => xml.Descendants("key").Where(element => element.Value == key)
                .Select(element => ((XElement)element.NextNode!).Value).ToArray();
            Program.Expect(Values("PayloadDisplayName").SequenceEqual(new[] { "视频展台证书", "视频展台" }) && !text.Contains("善忠", StringComparison.Ordinal), "real mobileconfig route contains only new product display names");
            Program.Expect(Values("PayloadDescription").All(value => value.Contains("视频展台", StringComparison.Ordinal)), "both generated profile descriptions name 视频展台");
            Program.Expect(Convert.FromBase64String(xml.Descendants("data").Single().Value).SequenceEqual(server.Certificates.PublicCertificate), "profile still embeds this isolated server certificate");

            await File.WriteAllTextAsync(Path.Combine(configurationDirectory, "online-service.json"), JsonSerializer.Serialize(new { url = relayUrl }));
            var localRoom = server.Registration;
            var localHttp = $"http://127.0.0.1:{server.HttpPort}";
            await PrepareAndWait(failedStatus, "unavailable online service");
            const string retryMessage = "当前电脑无法连接在线展台服务。请检查网络后点重试。本地 USB 摄像头仍可使用。";
            Program.Expect((await Script(statusText)).Contains(retryMessage) && await Script(statusText) != legacyError,
                "online failure shows an actionable network message instead of the legacy PEM error");
            Program.Expect(server.RelayUrl is null && server.PhonePreparation is null && server.Registration == localRoom && server.JoinUrl() is null,
                "online failure offers neither preparation service nor a local /setup URL");
            var pending = JsonSerializer.SerializeToElement(server.Configuration());
            Program.Expect(new[] { "joinUrl", "qrUrl", "wifiQrUrl", "helpUrl" }.All(name => pending.GetProperty(name).ValueKind == JsonValueKind.Null),
                "online configuration exposes no local QR or help URL");
            using var qr = await http.GetAsync(localHttp + "/api/qr?key=" + server.DesktopKey);
            using var staleSetup = await http.GetAsync(localHttp + "/setup?room=" + localRoom.Id + "&join=" + localRoom.JoinKey);
            Program.Expect(qr.StatusCode == HttpStatusCode.Conflict && staleSetup.StatusCode == HttpStatusCode.NotFound,
                "actual local endpoints refuse the certificate QR and stale setup link");
            Program.Expect(await Script("document.getElementById('cameraFigure').hidden && document.getElementById('wifiFigure').hidden && document.getElementById('preparePhone').textContent === '重试'") == "true",
                "actual window offers retry without rendering any QR");

            Volatile.Write(ref relayReady, true);
            await PrepareAndWait(failedStatus, "online room creation rejected");
            Program.Expect((await Script(statusText)).Contains(retryMessage) && server.JoinUrl() is null && server.PhonePreparation is null,
                "room creation failure also stays online-only");

            await server.Configure(new ConnectionSettings(Address: IPAddress.Loopback.ToString()), persist: false);
            Volatile.Write(ref slowProbe, true);
            Volatile.Write(ref roomReady, true);
            await PrepareAndWait(readyStatus, "initial online preparation", server.Registration.Id);
            Volatile.Write(ref slowProbe, false);
            var first = server.Registration;
            var firstJoinUrl = server.JoinUrl();
            Program.Expect(server.RelayUrl == relayUrl && server.PhonePreparation is null, "ready online service bypasses the broken legacy PEM");
            Program.Expect(firstJoinUrl?.StartsWith(relayUrl + "/phone?", StringComparison.Ordinal) == true,
                "retry tolerates a probe above three seconds and the QR targets the online phone page");
            Program.Expect(server.Address == IPAddress.Loopback.ToString() &&
                JsonSerializer.SerializeToElement(server.Configuration()).GetProperty("networkAvailable").GetBoolean(),
                "online connection is available with only a loopback address selected");

            Volatile.Write(ref relayReady, false);
            await PrepareAndWait(failedStatus, "online refresh fails");
            Program.Expect(server.RelayUrl == relayUrl && server.Registration == first && server.PhonePreparation is null &&
                await Script("document.getElementById('cameraFigure').hidden && document.getElementById('wifiFigure').hidden") == "true",
                "failed refresh preserves the online session and hides all codes until retry");
            Volatile.Write(ref relayReady, true);
            await PrepareAndWait(readyStatus, "online room regeneration", first.Id);
            var renewed = server.Registration;
            Program.Expect(renewed.JoinKey != first.JoinKey && server.JoinUrl() != firstJoinUrl, "reprepare creates a new online QR");
            Program.Expect(Volatile.Read(ref probeCount) == 5 &&
                registeredRooms.SequenceEqual([first.Id, renewed.Id]) && deletedRooms.SequenceEqual([first.Id]),
                "reprepare registers the new room and removes the old online registration");

            window.Close();
            var closeDeadline = DateTime.UtcNow.AddSeconds(5);
            while (!window.IsDisposed && DateTime.UtcNow < closeDeadline) await Task.Delay(40);
            Program.Expect(window.IsDisposed, "phone failure recovery window closes normally");
            Console.WriteLine("Fix round1 isolated artifacts: " + directory);
        }
        finally
        {
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", originalBaseDirectory);
            Application.ThreadException -= onUnhandled;
        }
    }
}
