using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using ICeClass.Receiver;
using ICeClass.VideoBooth.Transport;

if (args is ["--inspect-package", var runtime, var archivePath] && runtime is "win-x64" or "win-x86")
{
    var inspector = new ClassroomPluginPackage(Path.Combine(Path.GetTempPath(), "ICeClass-package-inspection", Guid.NewGuid().ToString("N")), runtime);
    using var lease = new ClassroomPluginLaunchFiles(archivePath);
    lease.LockDirectory(Path.GetDirectoryName(Path.GetFullPath(archivePath))!);
    var manifest = inspector.Inspect(archivePath);
    Console.WriteLine($"PASS {manifest.Name} {manifest.Version}: {manifest.Runtime}, {manifest.EntryPoint}");
    return;
}
if (args.Length != 0) throw new ArgumentException("Use --inspect-package win-x64|win-x86 ZIP, or no arguments for checks.");

var root = Path.Combine(Path.GetTempPath(), "ICeClass-workshop-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var count = 0;
void Check(bool value, string text) { if (!value) throw new Exception(text); count++; }
var deepDirectory = Path.Combine(root, new string('a', 120), new string('b', 120));
Directory.CreateDirectory(deepDirectory);
var deepFile = Path.Combine(deepDirectory, "runtime-resource.txt");
File.WriteAllText(deepFile, "runtime");
ClassroomPluginLaunchFiles.AssertSingleLink(deepFile);
using (var file = ClassroomPluginLaunchFiles.OpenSingleFile(deepFile))
    Check(file.Length == 7, "verified runtime resources can be opened through a long install path");
void Reject(Action action, string text) { try { action(); } catch (InvalidDataException) { count++; return; } throw new Exception("Accepted " + text); }
using (var lease = new ClassroomPluginLaunchFiles(deepFile))
{
    lease.LockDirectory(deepDirectory);
    Reject(() => lease.LockDirectory(deepFile), "a file in place of a runtime directory");
}
async Task RejectAsync(Func<Task> action, string text)
{
    try { await action(); }
    catch (InvalidDataException) { count++; return; }
    throw new Exception("Accepted " + text);
}
Check(ClassroomPluginProtocol.MaximumBytes == 6 * 1024 * 1024, "receiver and plugin have a six MiB envelope");
using (var framePipe = new MemoryStream())
{
    string request = Guid.NewGuid().ToString("N");
    await ClassroomPluginProtocol.WriteAsync(framePipe, "frame", request, new { data = new string('x', 4_500_000) }, default);
    framePipe.Position = 0;
    var received = await ClassroomPluginProtocol.ReadAsync(framePipe, default);
    Check(received.RequestId == request && received.Payload.GetProperty("data").GetString()!.Length == 4_500_000, "IPC carries the PNG and five JPEGs in one message");
    framePipe.Position = 0;
    await RejectAsync(() => ClassroomPluginProtocol.WriteAsync(framePipe, "frame", request,
        new { data = new string('x', ClassroomPluginProtocol.MaximumBytes) }, default), "oversized process message");
}
Reject(() => WritingProcess.Parse(JsonSerializer.SerializeToElement(new
{
    durationMs = 9000, pauses = Array.Empty<object>(),
    frames = new[] { new { dataUrl = "data:image/jpeg;base64,ZmFrZQ==", width = 8, height = 8, capturedAt = 6500 } }
}), 14500), "a claimed process JPEG cannot carry other bytes");
string Package(string name, string? entry = null, string runtime = "win-x64", string? extra = null, bool duplicate = false,
    bool link = false, string resourceContent = "approved bytes") {
    var path = Path.Combine(root, name + ".zip");
    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
    using (var writer = new StreamWriter(zip.CreateEntry("plugin.json").Open())) writer.Write(JsonSerializer.Serialize(new {
        schemaVersion=1,id="iceclass.video-booth",name="视频展台",version="1.0.0",hostApiVersion=1,runtime,entryPoint=entry??"ICeClass.VideoBooth.exe" }));
    var exe = zip.CreateEntry("ICeClass.VideoBooth.exe");
    using (var stream=exe.Open()) { var bytes = new byte[256]; bytes[0]=77;bytes[1]=90;bytes[60]=128;bytes[128]=80;bytes[129]=69;bytes[132]=0x64;bytes[133]=0x86;stream.Write(bytes); }
    using (var support = new StreamWriter(zip.CreateEntry("browser/synthetic-resource.bin", CompressionLevel.NoCompression).Open()))
        support.Write(resourceContent);
    using (var browser = new StreamWriter(zip.CreateEntry("browser/msedgewebview2.exe").Open()))
        browser.Write("inert fixture for WebView2 runtime permissions");
    if(extra is not null) { var item=zip.CreateEntry(extra);if(link)item.ExternalAttributes=unchecked((int)0xA1FF0000);using var writer=new StreamWriter(item.Open());writer.Write("fixture"); }
    if(duplicate) { using var writer=new StreamWriter(zip.CreateEntry("iceclass.videobooth.EXE").Open());writer.Write("fixture"); }
    return path;
}
var valid = Package("valid");
ClassroomPluginTrust receipt;
using (var file = File.OpenRead(valid)) receipt = new("1.0.0", file.Length, Convert.ToHexString(SHA256.HashData(file)));
var plugins = Path.Combine(root, "profile", "Plugins");
var installed = Path.Combine(plugins, ClassroomPluginPackage.PluginId);
var package = new ClassroomPluginPackage(plugins, "win-x64", receipt);
var untrusted = new ClassroomPluginPackage(Path.Combine(root, "untrusted"), "win-x64");
File.WriteAllText(Path.ChangeExtension(valid, ".json"), JsonSerializer.Serialize(receipt));
using (var candidate = ClassroomPluginPackage.Open(valid))
{
    await RejectAsync(() => untrusted.InspectApprovedAsync(candidate, CancellationToken.None), "adjacent self-declared receipt");
    await RejectAsync(() => untrusted.InstallAsync(candidate, CancellationToken.None), "unsigned import through installation");
}
Check(untrusted.Read() is null && !Directory.Exists(Path.Combine(root, "untrusted")), "rejected import never extracts");
var unapproved = Package("same-manifest", resourceContent: "modified bytes");
Check(new FileInfo(unapproved).Length == receipt.Size && package.Inspect(unapproved).Version == "1.0.0",
    "lookalike has the same size and valid structure");
using (var candidate = ClassroomPluginPackage.Open(unapproved))
    await RejectAsync(() => package.InstallAsync(candidate, CancellationToken.None), "same-size lookalike with only a data resource changed");
using (var candidate = ClassroomPluginPackage.Open(valid)) {
    Check((await package.InspectApprovedAsync(candidate, CancellationToken.None)).Version=="1.0.0", "official manifest version");
    try { using var replacement = new FileStream(valid,FileMode.Create,FileAccess.Write);throw new Exception("replaced confirmed package"); }
    catch(IOException) { count++; }
    await package.InstallAsync(candidate, CancellationToken.None);
}
Check(package.Read() is { Enabled:false }, "installation must start disabled");
try { using var disallowed = await package.VerifyLaunchAsync(true, CancellationToken.None); throw new Exception("allowed a disabled installation"); }
catch (InvalidOperationException) { count++; }
package.SetEnabled(true);
var restarted = new ClassroomPluginPackage(plugins, "win-x64", receipt);
Check(restarted.Read() is {Enabled:true}, "enabled must persist");
var resource = Path.Combine(installed, "browser", "synthetic-resource.bin");
using (var verified = await restarted.VerifyLaunchAsync(true, CancellationToken.None))
{
    Check(File.Exists(verified.EntryPoint), "through restart the approved full set resolves its fixed entry");
    var browserRules = new FileInfo(Path.Combine(installed, "browser", "msedgewebview2.exe"))
        .GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier));
    foreach (var identity in new[] { "S-1-15-2-1", "S-1-15-2-2" })
        Check(browserRules.OfType<FileSystemAccessRule>().Any(rule => rule.IdentityReference.Value == identity &&
            rule.AccessControlType == AccessControlType.Allow && rule.IsInherited &&
            (rule.FileSystemRights & FileSystemRights.ReadAndExecute) == FileSystemRights.ReadAndExecute),
            "the fixed WebView2 runtime inherits read and execute for its renderers");
    try { File.WriteAllText(resource, "modified bytes"); throw new Exception("replaced verified runtime resource"); }
    catch (IOException) { count++; }
    try { Directory.Move(installed, installed + "-moved"); throw new Exception("moved verified runtime directory"); }
    catch (IOException) { count++; }
}
File.WriteAllText(resource, "modified bytes");
await RejectAsync(() => restarted.VerifyLaunchAsync(true, CancellationToken.None), "changed browser resource");
File.WriteAllText(resource, "approved bytes");
var extra = Path.Combine(installed, "unapproved.txt");
File.WriteAllText(extra, "benign extra file");
await RejectAsync(() => restarted.VerifyLaunchAsync(true, CancellationToken.None), "extra file in otherwise approved directory");
File.Delete(extra);
File.Delete(resource);
await RejectAsync(() => restarted.VerifyLaunchAsync(true, CancellationToken.None), "missing file in otherwise approved directory");
File.WriteAllText(resource, "approved bytes");
var legacyRoot = Path.Combine(root, "legacy");
var legacyInstall = Path.Combine(legacyRoot, ClassroomPluginPackage.PluginId);
ZipFile.ExtractToDirectory(valid, legacyInstall);
File.WriteAllText(Path.Combine(legacyRoot, "video-booth-state.json"), "{\"enabled\":true}");
var legacy = new ClassroomPluginPackage(legacyRoot, "win-x64");
Check(legacy.Read() is { Enabled: true }, "legacy registration is preserved");
await RejectAsync(() => legacy.VerifyLaunchAsync(true, CancellationToken.None), "legacy enabled without build approval");
var restored = new ClassroomPluginPackage(legacyRoot, "win-x64", receipt, valid);
using (await restored.VerifyLaunchAsync(true, CancellationToken.None))
    Check(File.Exists(Path.Combine(legacyInstall, "plugin.json")), "exact legacy tree validates in place against the embedded bundle");
var preinstalledRoot = Path.Combine(root, "preinstalled");
var bundled = new ClassroomPluginPackage(preinstalledRoot, "win-x64", receipt, valid);
Check(await bundled.ProvisionBundledAsync(CancellationToken.None), "approved bundle provisions on a fresh profile");
Check(bundled.Read() is { Enabled: true }, "preinstalled bundle retains its enabled default");
using (await bundled.VerifyLaunchAsync(true, CancellationToken.None)) { count++; }
bundled.Uninstall();
Check(!bundled.NeedsBundledProvision(null), "a removed booth is not advertised as preparing");
Check(!await bundled.ProvisionBundledAsync(CancellationToken.None) && bundled.Read() is null, "explicit uninstall persists through provisioning");
var rejectedBundle = new ClassroomPluginPackage(Path.Combine(root, "rejected-bundle"), "win-x64", receipt, unapproved);
await RejectAsync(() => rejectedBundle.ProvisionBundledAsync(CancellationToken.None), "bundled location with unapproved bytes");
var freshRoot = Path.Combine(root, "installer-prepare");
var fresh = new ClassroomPluginPackage(freshRoot, "win-x64", receipt, valid);
var transaction = Guid.NewGuid();
await fresh.PrepareBundledInstallAsync(transaction, CancellationToken.None);
using (await fresh.VerifyLaunchAsync(true, CancellationToken.None))
    Check(fresh.Read() is { Enabled: true }, "offline installer registers a fresh verified booth as enabled before launch");
fresh.FinishBundledInstall(transaction, rollback: true);
Check(fresh.Read() is null && !File.Exists(Path.Combine(freshRoot, "video-booth-state.json")), "failed fresh install removes the new registration");
using (var candidate = ClassroomPluginPackage.Open(valid)) await fresh.InstallAsync(candidate, CancellationToken.None);
var statePath = Path.Combine(freshRoot, "video-booth-state.json");
var savedState = File.ReadAllText(statePath);
var newResource = Path.Combine(freshRoot, ClassroomPluginPackage.PluginId, "browser", "synthetic-resource.bin");
var updated = new ClassroomPluginPackage(freshRoot, "win-x64",
    new("1.0.0", new FileInfo(unapproved).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(unapproved)))), unapproved);
Check(updated.NeedsBundledProvision(updated.Read()), "same version with a different approved digest must be provisioned");
transaction = Guid.NewGuid();
await updated.PrepareBundledInstallAsync(transaction, CancellationToken.None);
using (await updated.VerifyLaunchAsync(false, CancellationToken.None))
    Check(updated.Read() is { Enabled: false } && File.ReadAllText(newResource) == "modified bytes", "prepared booth upgrade keeps the disabled state");
updated.FinishBundledInstall(transaction, rollback: true);
Check(File.ReadAllText(statePath) == savedState && File.ReadAllText(newResource) == "approved bytes", "rollback restores the previous booth and its exact registration");
transaction = Guid.NewGuid();
await updated.PrepareBundledInstallAsync(transaction, CancellationToken.None);
updated.FinishBundledInstall(transaction, rollback: false);
Check(updated.Read() is { Enabled: false } && updated.Read()?.ArchiveSha256 == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(unapproved))) && File.ReadAllText(newResource) == "modified bytes", "confirmed upgrade keeps its verified files and previous enabled setting");
await bundled.PrepareBundledInstallAsync(Guid.NewGuid(), CancellationToken.None);
Check(bundled.Read() is null, "offline installation respects a previous uninstall");
Reject(()=>package.Inspect(Package("escape",extra:"../outside.txt")),"path traversal");
Reject(()=>package.Inspect(Package("absolute",extra:"C:/outside.txt")),"absolute path");
Reject(()=>package.Inspect(Package("duplicate",duplicate:true)),"duplicate case-insensitive file");
Reject(()=>package.Inspect(Package("link",extra:"linked",link:true)),"symlink");
Reject(()=>package.Inspect(Package("wrong-arch",runtime:"win-x86")),"wrong architecture");
Reject(()=>package.Inspect(Package("missing",entry:"missing.exe")),"missing executable");
Reject(()=>package.Inspect(Package("private",extra:"data/device.json")),"private data");
Reject(()=>package.Inspect(Package("device",extra:"CON.txt")),"Windows device name");
Reject(()=>package.Inspect(Package("trailing",extra:"folder./item.txt")),"Windows normalized path alias");
try { using var candidate=ClassroomPluginPackage.Open(valid);await package.InstallAsync(candidate,CancellationToken.None);throw new Exception("overwrote installed package"); } catch(InvalidOperationException) {count++;}
var personal = Path.Combine(root,"profile","personal.txt"); File.WriteAllText(personal,"keep");
package.Uninstall();
Check(package.Read() is null && File.ReadAllText(personal)=="keep", "uninstall scope");
using var wire = new CountingWriteStream();
await ClassroomPluginProtocol.WriteAsync(wire, "freeze_frame", "12345678901234567890123456789012", new{}, CancellationToken.None);
Check(wire.Writes == 1, "pipe header and payload are sent in one write");
wire.Position=0;
var message=await ClassroomPluginProtocol.ReadAsync(wire,CancellationToken.None);
Check(message.Type=="freeze_frame" && message.RequestId.Length==32,"pipe framing round trip");
foreach(var length in new[]{0,-1,ClassroomPluginProtocol.MaximumBytes+1}) {
    using var bad=new MemoryStream(BitConverter.GetBytes(length));
    try {await ClassroomPluginProtocol.ReadAsync(bad,CancellationToken.None);throw new Exception("unbounded pipe frame");} catch(InvalidDataException){count++;}
}
using(var imageDoc=JsonDocument.Parse("{\"dataUrl\":\"data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWQ0AAAAASUVORK5CYII=\",\"width\":1,\"height\":1,\"capturedAt\":1000}")) {
    var frame=ClassroomMathImage.FromPayload(imageDoc.RootElement);
    Check(frame.Width==1,"original frame dimensions");
    try {ClassroomMathImage.ValidatePair(frame,frame with{CapturedAt=3001},3001,held: null);throw new Exception("accepted mixed-time images");}catch(InvalidOperationException){count++;}
    ClassroomMathImage.ValidatePair(frame,frame with{CapturedAt=3000},3000,held: null);count++;
    try {ClassroomMathImage.ValidatePair(frame,frame,long.MaxValue,held: null);throw new Exception("accepted stale frame");}catch(InvalidOperationException){count++;}
}
Console.WriteLine($"PASS {count} workshop package/protocol/image checks");

sealed class CountingWriteStream : MemoryStream
{
    internal int Writes { get; private set; }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Writes++;
        return base.WriteAsync(buffer, cancellationToken);
    }
}
