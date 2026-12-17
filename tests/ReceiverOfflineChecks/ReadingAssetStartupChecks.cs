#if READING_ASSET_STARTUP_CHECKS
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using ICeClass.Receiver;

// Compile the production extractor with the same embedded reading resources.
// Keep extraction and pruning under the test output, away from installed client caches.
var output = Path.GetFullPath(args.FirstOrDefault() ?? ".tools/banban-voice-window/reading-assets");
var cacheParent = Directory.CreateDirectory(Path.Combine(output, "ReadingAssets-" + Guid.NewGuid().ToString("N"))).FullName;
string MakeGeneration(string? stage = null, bool expired = false)
{
    var name = "2.1.0-" + Guid.NewGuid().ToString("N");
    if (stage is not null) name += "." + stage + "-" + Guid.NewGuid().ToString("N");
    var generation = Directory.CreateDirectory(Path.Combine(cacheParent, name)).FullName;
    File.WriteAllText(Path.Combine(generation, "asset.txt"), "fixture");
    if (stage is null) File.WriteAllText(Path.Combine(generation, ".complete"), "2.1.0");
    if (expired) Directory.SetLastWriteTimeUtc(generation, DateTime.UtcNow.AddDays(-2));
    return generation;
}
var old = MakeGeneration();
var expiredExtract = MakeGeneration("extract", expired: true);
var expiredIncomplete = MakeGeneration("incomplete", expired: true);
var freshStage = MakeGeneration("extract");
var busy = MakeGeneration();
var unrelated = Directory.CreateDirectory(Path.Combine(cacheParent, "classroom-records")).FullName;
using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
using var openAsset = new FileStream(Path.Combine(busy, "asset.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
var context = new HeldUiContext();
var pending = new TaskCompletionSource<Task<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
var elapsed = Stopwatch.StartNew();
double initialCallMs = 0;
var ui = new Thread(() =>
{
    SynchronizationContext.SetSynchronizationContext(context);
    var call = Stopwatch.StartNew();
    var task = ReadingLocalAssets.EnsureAsync(cacheParent, lifetime.Token);
    initialCallMs = call.Elapsed.TotalMilliseconds;
    pending.SetResult(task);
});
ui.Start();
var preparation = await pending.Task.WaitAsync(TimeSpan.FromSeconds(15));
ui.Join();
var first = await Task.WhenAny(preparation, context.FirstPost).WaitAsync(TimeSpan.FromSeconds(15));
var independent = ReferenceEquals(first, preparation);
var queuedUiContinuations = context.Count;
Console.WriteLine((independent ? "PASS " : "FAIL ") + "cold resource preparation completes while the UI context is busy");
// Drain only after observing the failure so the original extractor can finish
// and its output integrity can still be checked; no installed data is removed.
while (!preparation.IsCompleted)
{
    while (context.TryRun()) { }
    await Task.Delay(5, lifetime.Token);
}
var folder = await preparation;
var coldMs = elapsed.Elapsed.TotalMilliseconds;
var published = File.Exists(Path.Combine(folder, ".complete")) && File.Exists(Path.Combine(folder, "reading", "index.html"));
Console.WriteLine((published ? "PASS " : "FAIL ") + "all resources are published with a complete reading homepage");
var warm = Stopwatch.StartNew();
var same = await ReadingLocalAssets.EnsureAsync(cacheParent, lifetime.Token) == folder;
var warmMs = warm.Elapsed.TotalMilliseconds;
Console.WriteLine((same ? "PASS " : "FAIL ") + "a warm open reuses the completed cache");
using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
var respectedCancellation = false;
try { await ReadingLocalAssets.EnsureAsync(cacheParent, cancelled.Token); }
catch (OperationCanceledException) { respectedCancellation = true; }
Console.WriteLine((respectedCancellation ? "PASS " : "FAIL ") + "a cancelled startup does not consume or overwrite the cache");
var cleanupWait = Stopwatch.StartNew();
while ((Directory.Exists(old) || Directory.Exists(expiredExtract) || Directory.Exists(expiredIncomplete)) &&
       cleanupWait.Elapsed < TimeSpan.FromSeconds(5))
    await Task.Delay(20, lifetime.Token);
var pruned = !Directory.Exists(old) && !Directory.Exists(expiredExtract) && !Directory.Exists(expiredIncomplete);
var retained = File.Exists(Path.Combine(folder, "reading", "index.html")) &&
    File.Exists(Path.Combine(folder, ".complete")) && File.Exists(Path.Combine(busy, "asset.txt")) &&
    File.Exists(Path.Combine(busy, ".complete")) && Directory.Exists(freshStage) && Directory.Exists(unrelated);
Console.WriteLine((pruned ? "PASS " : "FAIL ") + "obsolete and expired interrupted caches are pruned in the background");
Console.WriteLine((retained ? "PASS " : "FAIL ") + "the current, in-use, fresh and unrelated directories stay intact");
openAsset.Dispose();
cleanupWait.Restart();
while (Directory.Exists(busy) && cleanupWait.Elapsed < TimeSpan.FromSeconds(5))
{
    ReadingLocalAssets.Prune(cacheParent, folder);
    if (Directory.Exists(busy)) await Task.Delay(20, lifetime.Token);
}
var released = !Directory.Exists(busy);
Console.WriteLine((released ? "PASS " : "FAIL ") + "an obsolete cache can be retired after its file is closed");
var icon = Path.Combine(folder, "favicon.ico");
var original = File.ReadAllBytes(icon);
File.WriteAllBytes(icon, []);
var repaired = await ReadingLocalAssets.EnsureAsync(cacheParent, lifetime.Token);
var restoredIcon = repaired != folder && new FileInfo(icon).Length == 0 &&
    File.ReadAllBytes(Path.Combine(repaired, "favicon.ico")).SequenceEqual(original);
Console.WriteLine((restoredIcon ? "PASS " : "FAIL ") + "a truncated binary resource triggers repair without replacing a live cache");
var page = Path.Combine(repaired, "reading", "index.html");
var expected = File.ReadAllBytes(page);
var corrupt = (byte[])expected.Clone();
corrupt[0] ^= 1;
File.WriteAllBytes(page, corrupt);
folder = await ReadingLocalAssets.EnsureAsync(cacheParent, lifetime.Token);
var restoredPage = folder != repaired && File.ReadAllBytes(page).SequenceEqual(corrupt) &&
    File.ReadAllBytes(Path.Combine(folder, "reading", "index.html")).SequenceEqual(expected);
Console.WriteLine((restoredPage ? "PASS " : "FAIL ") + "same-size corruption is repaired in a separate generation");
var lockedPage = Path.Combine(folder, "reading", "index.html");
var lockedFolder = folder;
using (var writer = new FileStream(lockedPage, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    folder = await ReadingLocalAssets.EnsureAsync(cacheParent, lifetime.Token);
var repairedLocked = folder != lockedFolder && Path.GetFileName(folder).Contains(".repair-") &&
    File.ReadAllBytes(lockedPage).SequenceEqual(expected) &&
    File.ReadAllBytes(Path.Combine(folder, "reading", "index.html")).SequenceEqual(expected);
Console.WriteLine((repairedLocked ? "PASS " : "FAIL ") + "an exclusively locked resource is repaired without replacing the active cache");
var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);
var metrics = new { independent, published, same, respectedCancellation, pruned, retained, released, restoredIcon, restoredPage, repairedLocked, initialCallMs, coldMs, warmMs,
    queuedUiContinuations, resourceFiles = files.Length, bytes = files.Sum(file => new FileInfo(file).Length), folder };
Console.WriteLine(JsonSerializer.Serialize(metrics));
File.WriteAllText(Path.Combine(output, "metrics.json"), JsonSerializer.Serialize(metrics, new JsonSerializerOptions { WriteIndented = true }));
Environment.ExitCode = independent && published && same && respectedCancellation && pruned && retained && released && restoredIcon && restoredPage && repairedLocked ? 0 : 1;

internal sealed class HeldUiContext : SynchronizationContext
{
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly TaskCompletionSource _firstPost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task FirstPost => _firstPost.Task;
    public int Count => _queue.Count;
    public override void Post(SendOrPostCallback callback, object? state)
    {
        _queue.Enqueue((callback, state)); _firstPost.TrySetResult();
    }
    public bool TryRun()
    {
        if (!_queue.TryDequeue(out var work)) return false;
        work.Callback(work.State); return true;
    }
}
namespace ICeClass.Receiver
{
    internal static class ReceiverUpdateService
    {
        internal const string CurrentVersionText = "2.5.37";
    }
}
#endif
