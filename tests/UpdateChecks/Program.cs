using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ICeClass.Updates;

try
{
    await RunChecksAsync(args);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine("Update checks failed: " + error);
    return 1;
}

async Task RunChecksAsync(string[] arguments)
{
if (InstallerChecks.TryRunPendingProbe(arguments)) return;

var root = Path.Combine(Path.GetTempPath(), "ICeClass-UpdateChecks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var passed = 0;
void Check(bool ok, string message) { if (!ok) throw new Exception(message); passed++; Console.WriteLine("PASS " + message); }
if (arguments is ["--teacher-installer-checks"])
{
    try { await InstallerChecks.RunAsync(root, Check, teacherOnly: true); }
    finally { Directory.Delete(root, true); }
    return;
}
await VoiceResourceChecks.RunAsync(root, Check);
await VoicePreparationChecks.RunAsync(root, Check);
async Task Reject(Func<Task> action, string message)
{
    try { await action(); } catch (Exception error) when (error is InvalidDataException or HttpRequestException or IOException) { Check(true, message); return; }
    throw new Exception(message);
}
string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
var origin = new Uri("https://school.example/");
var oldApp = Encoding.UTF8.GetBytes(new string('x', 400000) + "old application");
var newApp = Encoding.UTF8.GetBytes(new string('x', 400000) + "new application");
var voice = Encoding.UTF8.GetBytes("unchanged offline voice resource");
var transport = new PayloadHandler();
using var client = new HttpClient(transport);
var install = Path.Combine(root, "install"); Directory.CreateDirectory(install);
File.WriteAllBytes(Path.Combine(install, "ICeClass.exe"), oldApp);
Directory.CreateDirectory(Path.Combine(install, "VoiceResources", "Asr"));
File.WriteAllBytes(Path.Combine(install, "VoiceResources", "Asr", "model.int8.onnx"), voice);
var appFile = new UpdateFile { Path = "ICeClass.exe", Size = newApp.Length, Sha256 = Hash(newApp), DownloadUrl = "/payload/app" };
var voiceFile = new UpdateFile { Path = "VoiceResources/Asr/model.int8.onnx", Size = voice.Length, Sha256 = Hash(voice), DownloadUrl = "/payload/voice" };
const string currentVersion = "8.0.0";
using var signer = new UpdateSigningFixture();
var trust = signer.Trust;
var plan = signer.Sign("classroom", new() { Available = true, Version = "9.0.0", Files = [appFile, voiceFile] });
Task<PreparedUpdate> Prepare(UpdatePlan offer, string directory, Func<string, Stream?>? bundled = null,
    IProgress<UpdateProgress>? progress = null, UpdateTrust? useTrust = null, string installedVersion = currentVersion) =>
    IncrementalUpdates.PrepareAsync(origin, offer, directory, "ICeClass.exe", installedVersion, client, null, bundled, progress, default, useTrust ?? trust);
transport.Payloads["/payload/app"] = newApp; transport.Payloads["/payload/voice"] = voice;
try
{
    await ProgressChecks.RunAsync(root, Check);
    var direct = Path.Combine(root, "direct");
    Directory.CreateDirectory(Path.Combine(direct, "Resources", "VoiceResources", "Asr"));
    File.WriteAllBytes(Path.Combine(direct, "Resources", voiceFile.Path), voice);
    File.WriteAllBytes(Path.Combine(direct, "ICeClass.exe"), oldApp);
    var directUpdate = await Prepare(plan, direct);
    await UpdateInstaller.ValidateAsync(directUpdate, direct, "ICeClass.exe", default, trust);
    Check(transport.Requests.SequenceEqual(["/payload/app"]) && directUpdate.Files[1].StagedPath is null &&
        !Directory.Exists(Path.Combine(direct, "VoiceResources")), "direct kit reuses Resources payloads without a second copy");
    transport.Requests.Clear();
    var prepared = await Prepare(plan, install);
    Check(transport.Requests.Count == 1 && transport.Requests[0] == "/payload/app", "unchanged voice files never download");
    Check(File.ReadAllBytes(Path.Combine(install, "ICeClass.exe")).SequenceEqual(oldApp), "preparing an update leaves the running application unchanged");
    Check(prepared.Files is [{ StagedPath: { } stagedApp }, { StagedPath: null }] && File.ReadAllBytes(stagedApp).SequenceEqual(newApp),
        "changed files are staged and the verified plan also records reused files");
    Check(UpdateInstaller.LoadPending(install, "ICeClass.exe", currentVersion, trust)?.Version == "9.0.0",
        "a verified update remains pending until a future launch");
    File.WriteAllBytes(Path.Combine(install, voiceFile.Path), new byte[voice.Length]);
    await Reject(() => UpdateInstaller.ValidateAsync(prepared, install, "ICeClass.exe", default, trust), "installer verifies files reused from the installation");
    File.WriteAllBytes(Path.Combine(install, voiceFile.Path), voice);

    var bundledInstall = Path.Combine(root, "bundled"); Directory.CreateDirectory(bundledInstall);
    File.WriteAllBytes(Path.Combine(bundledInstall, "ICeClass.exe"), newApp);
    transport.Requests.Clear();
    var bundled = await Prepare(plan, bundledInstall, path => path == voiceFile.Path ? new MemoryStream(voice, false) : null);
    Check(transport.Requests.Count == 0 && bundled.Files is [{ StagedPath: null }, { StagedPath: not null }],
        "the full offline executable can supply unchanged voice resources without network");

    foreach (var (name, replacement) in new[]
    {
        ("different size", Encoding.UTF8.GetBytes("a new offline voice resource with a different model size")),
        ("same size, different hash", Enumerable.Repeat((byte)'n', voice.Length).ToArray())
    })
    {
        var changedInstall = Path.Combine(root, "changed embedded voice " + name); Directory.CreateDirectory(changedInstall);
        File.WriteAllBytes(Path.Combine(changedInstall, "ICeClass.exe"), newApp);
        var changedVoice = voiceFile with { Size = replacement.Length, Sha256 = Hash(replacement), DownloadUrl = "/payload/new-voice" };
        transport.Payloads[changedVoice.DownloadUrl] = replacement; transport.Requests.Clear();
        var changed = await Prepare(signer.Sign("classroom", plan with { Version = "9.0.1", Files = [appFile, changedVoice] }),
            changedInstall, path => path == voiceFile.Path ? new MemoryStream(voice, false) : null);
        Check(transport.Requests.SequenceEqual(["/payload/new-voice"]) && changed.Files is [{ StagedPath: null }, { StagedPath: { } stagedVoice }] &&
              changed.Files[1].Path == voiceFile.Path && File.ReadAllBytes(stagedVoice).SequenceEqual(replacement),
              "an older embedded voice resource downloads the new payload: " + name);
    }

    foreach (var path in new[] { "../config.json", "VoiceResources/../config.json", "C:/bad.exe", "VoiceResources/CON", "VoiceResources/file:secret", "VoiceResources/Asr./file", "VoiceResources\\Asr\\x", "config.json" })
        await Reject(() => Prepare(signer.Sign("classroom", plan with { Files = [appFile, voiceFile with { Path = path }] }), install), "unsafe update path rejected: " + path);
    await Reject(() => Prepare(signer.Sign("classroom", plan with { Files = [appFile, appFile] }), install), "duplicate destinations rejected before downloading");
    await Reject(() => Prepare(plan with { Files = [appFile with { DownloadUrl = "https://foreign.example/file" }, voiceFile] }, install), "cross-origin payload rejected");
    await Reject(() => Prepare(plan with { Files = [appFile with { Sha256 = new string('a', 64) }, voiceFile] }, install), "server-supplied replacement hash rejected");
    transport.Requests.Clear();
    await Reject(() => Prepare(plan with { Signature = null }, install), "an unsigned plan cannot download files");
    await Reject(() => Prepare(plan, install, useTrust: new UpdateTrust(null)), "a build without a release trust anchor cannot download an update");
    using var otherSigner = new UpdateSigningFixture();
    await Reject(() => Prepare(otherSigner.Sign("classroom", plan), install), "a signature from another key is rejected");
    await Reject(() => Prepare(signer.Sign("teacher", plan), install), "a valid signature for the other product is rejected");
    await Reject(() => Prepare(plan with { Version = "9.0.5" }, install), "a changed offer version is rejected");
    await Reject(() => Prepare(plan, install, installedVersion: "9.0.0.0"), "equivalent versions cannot be installed again");
    await Reject(() => Prepare(plan, install, installedVersion: "9.1.0"), "older signed updates cannot downgrade the running program");
    Check(transport.Requests.Count == 0, "rejected offers never request a payload");

    var newer = signer.Sign("classroom", plan with { Version = "9.0.1" });
    await Prepare(newer, install);
    await Reject(() => Prepare(plan, install), "an older release cannot replace a newer verified pending update");
    Check(UpdateInstaller.LoadPending(install, "ICeClass.exe", currentVersion, trust)?.Version == newer.Version, "the newer pending update remains available");

    var resumeInstall = Path.Combine(root, "resume"); Directory.CreateDirectory(resumeInstall);
    File.WriteAllBytes(Path.Combine(resumeInstall, "ICeClass.exe"), oldApp);
    transport.FailAfterBytes = 131072; transport.Requests.Clear();
    var corePlan = signer.Sign("classroom", plan with { Files = [appFile] });
    await Reject(() => Prepare(corePlan, resumeInstall), "interrupted download leaves a resumable partial file");
    transport.FailAfterBytes = null;
    await Prepare(corePlan, resumeInstall);
    Check(transport.LastRange is > 0, "retry requests only the remaining bytes");

    var patchSource = Path.Combine(root, "source.bin"); var patchTarget = Path.Combine(root, "target.bin"); var patchPath = Path.Combine(root, "change.delta");
    File.WriteAllBytes(patchSource, oldApp); File.WriteAllBytes(patchTarget, newApp);
    DeltaFixture.Create(patchSource, patchTarget, patchPath);
    var patch = File.ReadAllBytes(patchPath);
    Check(patch.Length < newApp.Length, "Windows produces a smaller real binary patch");
    var delta = new UpdateDelta { SourceSha256 = Hash(oldApp), Size = patch.Length, Sha256 = Hash(patch), DownloadUrl = "/payload/patch" };
    transport.Payloads["/payload/patch"] = patch; transport.Requests.Clear();
    var deltaInstall = Path.Combine(root, "delta"); Directory.CreateDirectory(deltaInstall); File.WriteAllBytes(Path.Combine(deltaInstall, "ICeClass.exe"), oldApp);
    var deltaProgress = new List<UpdateProgress>();
    var deltaPlan = signer.Sign("classroom", plan with { Files = [appFile with { Deltas = [delta] }] });
    await Reject(() => Prepare(deltaPlan with { Files = [appFile with { Deltas = [delta with { SourceSha256 = new string('a', 64) }] }] }, deltaInstall),
        "the server cannot change a signed delta source hash");
    var patched = await Prepare(deltaPlan, deltaInstall, progress: new ProgressChecks.Capture(deltaProgress.Add));
    Check(transport.Requests.SequenceEqual(["/payload/patch"]) && File.ReadAllBytes(patched.Files[0].StagedPath!).SequenceEqual(newApp), "matching source downloads only a patch and reconstructs the exact new executable");
    Check(deltaProgress.Any(p => p.Stage == UpdateStage.Downloading) &&
          deltaProgress.Where(p => p.Stage == UpdateStage.Downloading).All(p => p.TotalBytes == patch.Length),
          "a binary delta shows the patch download size instead of the full executable size");
    File.WriteAllText(Path.Combine(deltaInstall, "ICeClass.exe"), "a different installed version"); transport.Requests.Clear();
    // A different target version forces a new staging identity; it must not reuse the old prepared file.
    await Prepare(signer.Sign("classroom", deltaPlan with { Version = "9.0.1" }), deltaInstall);
    Check(transport.Requests.SequenceEqual(["/payload/app"]), "an unmatched source uses the changed file instead of an invalid patch");
    File.WriteAllText(patched.Files[0].StagedPath!, "tampered");
    await Reject(() => UpdateInstaller.ValidateAsync(patched, deltaInstall, "ICeClass.exe", default, trust), "installer rechecks staged data before any replacement");
    await InstallerChecks.RunAsync(root, Check);
    Console.WriteLine($"Update checks passed: {passed}");
}
finally { Directory.Delete(root, true); }
}

sealed class PayloadHandler : HttpMessageHandler
{
    internal readonly Dictionary<string, byte[]> Payloads = [];
    internal readonly List<string> Requests = [];
    internal int? FailAfterBytes;
    internal long? LastRange;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var key = request.RequestUri!.AbsolutePath; Requests.Add(key);
        if (!Payloads.TryGetValue(key, out var data)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        LastRange = request.Headers.Range?.Ranges.First().From;
        var offset = LastRange ?? 0;
        var response = new HttpResponseMessage(offset > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        { Content = new StreamContent(new BrokenStream(data[(int)offset..], FailAfterBytes)) };
        response.Content.Headers.ContentLength = data.Length - offset;
        if (offset > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, data.Length - 1, data.Length);
        return Task.FromResult(response);
    }
}
sealed class BrokenStream(byte[] bytes, int? failAfter) : MemoryStream(bytes, false)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (failAfter is { } limit && Position >= limit) throw new IOException("simulated network loss");
        return base.ReadAsync(buffer, cancellationToken);
    }
}
static class DeltaFixture
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Input { public IntPtr Start; public UIntPtr Size; public int Editable; }
    [System.Runtime.InteropServices.DllImport("msdelta.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateDeltaW(long type, long set, long reset, string source, string target, string? sourceOptions, string? targetOptions, Input options, IntPtr time, uint hash, string output);
    internal static void Create(string source, string target, string output)
    { if (!CreateDeltaW(1, 0, 0, source, target, null, null, default, IntPtr.Zero, 0, output)) throw new System.ComponentModel.Win32Exception(); }
}
