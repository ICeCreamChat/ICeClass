using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ICeClass.Receiver;
using ICeClass.Updates;

internal static class UpdateChecks
{
    public static async Task<int> Run()
    {
        var portProbe = new TcpListener(IPAddress.Loopback, 0); portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port; portProbe.Stop();
        using var listener = new HttpListener(); listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
        using var stop = new CancellationTokenSource();
        using var signer = new UpdateSigningFixture();
        var bytes = new byte[512 * 1024]; new Random(17).NextBytes(bytes);
        var version = "99.0.1"; var mode = "interrupt"; string? observedRange = null; var downloadCount = 0;
        long? declaredSize = null; string? declaredHash = null;
        var sha = () => declaredHash ?? Convert.ToHexString(SHA256.HashData(bytes));
        UpdatePlan SignOffer() => signer.Sign("classroom", new()
        {
            Available = true, Version = version, Files = [new UpdateFile
            {
                Path = "ICeClass.exe", Size = declaredSize ?? bytes.Length, Sha256 = sha(), DownloadUrl = "/file",
            }],
        });
        var serving = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync().WaitAsync(stop.Token); } catch { break; }
                var response = context.Response;
                try
                {
                    if (context.Request.Headers["Authorization"] != "Bearer fixture") { response.StatusCode = 401; response.Close(); continue; }
                    if (context.Request.Url!.AbsolutePath == "/api/receiver/update/plan")
                    {
                        if (mode == "legacy") { response.StatusCode = 404; response.Close(); continue; }
                        var plan = SignOffer();
                        if (mode == "unsigned") plan = plan with { Signature = null };
                        var manifest = JsonSerializer.SerializeToUtf8Bytes(plan, IncrementalUpdates.Json);
                        response.ContentLength64 = manifest.Length; response.ContentType = "application/json";
                        await response.OutputStream.WriteAsync(manifest); response.Close(); continue;
                    }
                    if (context.Request.Url.AbsolutePath == "/api/receiver/update")
                    {
                        var legacy = JsonSerializer.SerializeToUtf8Bytes(new { available = true, version, size = bytes.Length, sha256 = sha(), downloadUrl = "/file" });
                        response.ContentLength64 = legacy.Length;
                        await response.OutputStream.WriteAsync(legacy); response.Close(); continue;
                    }
                    if (context.Request.Url.AbsolutePath != "/file") { response.StatusCode = 404; response.Close(); continue; }
                    ++downloadCount; observedRange = context.Request.Headers["Range"];
                    if (mode == "large")
                    {
                        response.ContentLength64 = declaredSize!.Value;
                        for (long written = 0; written < declaredSize; written += bytes.Length)
                            await response.OutputStream.WriteAsync(bytes.AsMemory(0, (int)Math.Min(bytes.Length, declaredSize.Value - written)));
                        response.Close(); continue;
                    }
                    var offset = observedRange is null ? 0 : int.Parse(observedRange.Split('=')[1].TrimEnd('-'));
                    if (mode == "ignore-range") offset = 0;
                    if (offset > 0)
                    {
                        response.StatusCode = 206;
                        response.Headers["Content-Range"] = $"bytes {offset}-{bytes.Length - 1}/{bytes.Length}";
                    }
                    response.ContentLength64 = bytes.Length - offset;
                    if (mode == "interrupt")
                    {
                        await response.OutputStream.WriteAsync(bytes.AsMemory(offset, 128 * 1024));
                        await response.OutputStream.FlushAsync(); await Task.Delay(100); response.Abort();
                    }
                    else
                    {
                        if (mode == "bad-range") response.Headers["Content-Range"] = $"bytes 0-{bytes.Length - 1}/{bytes.Length}";
                        var output = bytes.AsMemory(offset).ToArray();
                        if (mode == "bad-hash") output[0] ^= 0xff;
                        await response.OutputStream.WriteAsync(output); response.Close();
                    }
                }
                catch { response.Abort(); }
            }
        });
        var checks = 0;
        void Check(bool condition, string text) { if (!condition) throw new Exception(text); ++checks; Console.WriteLine("PASS " + text); }
        var config = new ReceiverConfig { Endpoint = $"http://127.0.0.1:{port}", DeviceId = "fixture", DeviceToken = "fixture" };
        var install = Path.Combine(Path.GetTempPath(), "ICeClass-ReceiverUpdate-" + Guid.NewGuid().ToString("N"));
        var updates = new ReceiverUpdateService(install, signer.Trust);
        var directory = Path.Combine(install, ".updates");
        Directory.CreateDirectory(directory);
        var pendingPath = Path.Combine(directory, "pending.json");
        string Partial()
        {
            var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SignOffer().SignedManifest!))).ToLowerInvariant()[..16];
            return Path.Combine(directory, version + "-" + identity, sha().ToLowerInvariant() + ".download");
        }
        async Task Interrupted(IProgress<UpdateProgress>? progress = null)
        {
            try { await updates.CheckAndDownloadAsync(config, progress, default); throw new Exception("Interrupted transfer completed"); }
            catch (Exception error) when (error is HttpRequestException or IOException) { }
        }
        try
        {
            File.WriteAllText(pendingPath, "{invalid pending metadata");
            Check(!updates.TryLaunchInstaller(new(true, "99.0.1", null), out var installError) && !string.IsNullOrWhiteSpace(installError),
                "a rejected prepared update provides an actionable installation error");
            foreach (var unsignedMode in new[] { "legacy", "unsigned" })
            {
                mode = unsignedMode;
                try { await updates.CheckAndDownloadAsync(config, null, default); throw new Exception("Unsigned classroom update offered"); }
                catch (UpdateTrustException error) { Check(error.Message == UpdateTrust.Unsigned && downloadCount == 0, "unsigned classroom offer stops at the signature check: " + mode); }
            }
            mode = "interrupt";
            var progress = new List<UpdateProgress>();
            await Interrupted(new ImmediateProgress(progress.Add));
            Check(File.Exists(Partial()) && new FileInfo(Partial()).Length is > 0 and < 524288, "interrupted update retains downloaded bytes");
            Check(progress.Any(p => p.Stage == UpdateStage.Downloading && p.Percentage is > 0 and < 100) &&
                  progress.Last(p => p.Stage == UpdateStage.Downloading).DownloadedBytes == new FileInfo(Partial()).Length,
                "signed updates report real progress before an interruption");
            var saved = new FileInfo(Partial()).Length;
            mode = "complete";
            progress.Clear();
            var ready = await updates.CheckAndDownloadAsync(config, new ImmediateProgress(progress.Add), default);
            Check(observedRange == $"bytes={saved}-" && File.ReadAllBytes(ready.DownloadedPath!).SequenceEqual(bytes), "retry resumes at the saved offset and verifies the complete executable");
            Check(progress.First(p => p.Stage == UpdateStage.Downloading).DownloadedBytes == saved &&
                  progress.Last().Stage == UpdateStage.Verifying,
                "signed update resumption displays saved bytes and a distinct verification stage");
            var before = downloadCount;
            await updates.CheckAndDownloadAsync(config, null, default);
            Check(downloadCount == before, "a verified ready update is reused without downloading again");
            version = "99.0.2"; mode = "interrupt"; await Interrupted(); saved = new FileInfo(Partial()).Length; mode = "ignore-range";
            ready = await updates.CheckAndDownloadAsync(config, null, default);
            Check(observedRange == $"bytes={saved}-" && File.ReadAllBytes(ready.DownloadedPath!).SequenceEqual(bytes), $"a server ignoring Range restarts the file instead of appending corrupt data (saved {saved}, requested {observedRange})");
            version = "99.0.3"; mode = "interrupt"; await Interrupted(); bytes[3] ^= 0xff; mode = "complete";
            ready = await updates.CheckAndDownloadAsync(config, null, default);
            Check(observedRange is null && File.ReadAllBytes(ready.DownloadedPath!).SequenceEqual(bytes), "a changed manifest discards incompatible partial bytes");
            version = "99.0.4"; mode = "bad-hash";
            try { await updates.CheckAndDownloadAsync(config, null, default); throw new Exception("Bad hash accepted"); } catch (InvalidDataException) { }
            Check(!File.Exists(Partial()) &&
                UpdateInstaller.LoadPending(install, "ICeClass.exe", ReceiverUpdateService.CurrentVersionText, signer.Trust)?.Version == "99.0.3",
                "corrupt completed downloads leave the previous signed pending update unchanged");
            mode = "complete";
            using var cancel = new CancellationTokenSource();
            try { await updates.CheckAndDownloadAsync(config, new ImmediateProgress(value =>
                { if (value.Stage == ICeClass.Updates.UpdateStage.Downloading && value.DownloadedBytes > 0) cancel.Cancel(); }), cancel.Token); } catch (OperationCanceledException) { }
            Check(File.Exists(Partial()) && new FileInfo(Partial()).Length > 0, "pausing an update for a lesson retains its partial download");
            ready = await updates.CheckAndDownloadAsync(config, null, default);
            Check(File.ReadAllBytes(ready.DownloadedPath!).SequenceEqual(bytes), "a paused update can finish on the next idle check");
            version = "99.0.5"; mode = "large"; declaredSize = 251L * 1024 * 1024;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                for (long written = 0; written < declaredSize; written += bytes.Length)
                    hash.AppendData(bytes.AsSpan(0, (int)Math.Min(bytes.Length, declaredSize.Value - written)));
                declaredHash = Convert.ToHexString(hash.GetHashAndReset());
            }
            ready = await updates.CheckAndDownloadAsync(config, null, default);
            Check(new FileInfo(ready.DownloadedPath!).Length == declaredSize,
                "a bundled voice update larger than the old 250 MiB limit downloads and passes SHA256");
            version = "99.0.6"; declaredSize = 1024L * 1024 * 1024 + 1; before = downloadCount;
            var rejected = false;
            try { await updates.CheckAndDownloadAsync(config, null, default); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected && downloadCount == before, "an update above the 1 GiB bound is rejected before download");
            return checks;
        }
        finally
        {
            stop.Cancel(); listener.Stop(); await serving;
            Directory.Delete(install, true);
        }
    }
    private sealed class ImmediateProgress(Action<ICeClass.Updates.UpdateProgress> action) : IProgress<ICeClass.Updates.UpdateProgress>
    { public void Report(ICeClass.Updates.UpdateProgress value) => action(value); }
}
