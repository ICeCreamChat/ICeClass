using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ICeClass.Receiver;

if (args is ["--encode-json"]) {
    Console.Write(JsonNode.Parse(await Console.In.ReadToEndAsync())!.ToJsonString());
    return;
}

using var port = new TcpListener(IPAddress.Loopback, 0); port.Start();
var endpoint = "http://127.0.0.1:" + ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
using var listener = new HttpListener(); listener.Prefixes.Add(endpoint + "/"); listener.Start();
using var lifetime = new CancellationTokenSource();
var bootstrap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var received = new ConcurrentQueue<JsonObject>(); var loseReply = false; var failures = new ConcurrentQueue<string>(); var count = 0;
var syncedSessions = new ConcurrentDictionary<string, byte>();
string? heldSyncId = null, unregisteredSessionId = null, timedOutSyncId = null, incompleteReceiptBatchId = null;
string? malformedReceiptId = null;
TaskCompletionSource? heldSyncStarted = null, releaseSync = null;
var bootstrapStatus = 503; var publications = new JsonArray(); var bootstrapCalls = 0; var activeBootstrap = 0; var maximumBootstrap = 0;
TaskCompletionSource? holdBootstrap = null, bootstrapStarted = null; var relayStatus = 200;
var localCommandIds = new HashSet<string>();
var relayed = new List<JsonObject>();
var publicationImages = new Dictionary<string, string[]>();
var testImages = new Dictionary<string, (string Mime, int Size, bool Chunked)>();
var imageRequests = new ConcurrentQueue<string>();
var imageCounts = new object();
var activeImages = 0; var peakImages = 0;
TaskCompletionSource? releaseImages = null, fourImagesStarted = null;
JsonObject? invitationRequest = null, cancellationRequest = null;
const string scanPath = "/card-quiz/phone.html#scan=synthetic-test-invitation";
var handlers = new List<Task>();
async Task Handle(HttpListenerContext request) {
    try {
        JsonObject response;
        if (request.Request.Url!.AbsolutePath.EndsWith("/bootstrap")) {
            var active = Interlocked.Increment(ref activeBootstrap); maximumBootstrap = Math.Max(maximumBootstrap, active); Interlocked.Increment(ref bootstrapCalls);
            try {
                var status = bootstrapStatus; var currentPublications = publications.DeepClone(); var hold = holdBootstrap; holdBootstrap = null;
                if (hold is not null) { bootstrapStarted?.TrySetResult(); await hold.Task.WaitAsync(lifetime.Token); }
                request.Response.StatusCode = status;
                response = status == 200 ? new() { ["classId"] = "c1", ["className"] = "隔离服务检查班", ["students"] = new JsonArray(), ["publications"] = currentPublications } : new() { ["error"] = "isolated device authorization unavailable" };
                bootstrap.TrySetResult();
            } finally { Interlocked.Decrement(ref activeBootstrap); }
        } else if (request.Request.Url.AbsolutePath.Contains("/device/publications/", StringComparison.Ordinal)) {
            var id = request.Request.Url.Segments[^1];
            response = new() { ["id"] = id, ["questions"] = new JsonArray(publicationImages[id]
                .Select(imageId => (JsonNode)new JsonObject { ["imageId"] = imageId }).ToArray()) };
        } else if (request.Request.Url.AbsolutePath.Contains("/images/", StringComparison.Ordinal)) {
            var id = request.Request.Url.Segments[^1];
            var (mime, size, chunked) = testImages[id];
            imageRequests.Enqueue(id);
            if (request.Request.Headers["Authorization"] != "Bearer isolated-device-token" ||
                request.Request.Headers["X-ICeClass-Device-Id"] != "d1" || request.Request.Headers["X-ICeClass-Class-Id"] != "c1")
                failures.Enqueue("native image authentication headers missing");
            lock (imageCounts) {
                peakImages = Math.Max(peakImages, ++activeImages);
                if (activeImages == 4) fourImagesStarted?.TrySetResult();
            }
            try {
                if (releaseImages is { } held) await held.Task.WaitAsync(lifetime.Token);
            } finally { lock (imageCounts) activeImages--; }
            request.Response.ContentType = mime;
            if (chunked) request.Response.SendChunked = true;
            else request.Response.ContentLength64 = size;
            await request.Response.OutputStream.WriteAsync(new byte[size], lifetime.Token);
            request.Response.Close();
            return;
        } else if (request.Request.Url.AbsolutePath.EndsWith("/relay") && relayStatus != 200) {
            request.Response.StatusCode = relayStatus; response = new() { ["error"] = "isolated authorization unavailable" };
        } else if (request.Request.Url.AbsolutePath.EndsWith("/relay")) {
            using var reader = new StreamReader(request.Request.InputStream);
            relayed.Add(JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject());
            response = new() { ["commands"] = new JsonArray(), ["pairings"] = new JsonArray() };
        } else if (request.Request.Url.AbsolutePath.EndsWith("/device/pair")) {
            using var reader = new StreamReader(request.Request.InputStream);
            invitationRequest = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
            var requestedId = invitationRequest["sessionId"]!.GetValue<string>();
            if (requestedId == unregisteredSessionId && !syncedSessions.ContainsKey(requestedId)) {
                request.Response.StatusCode = 404; response = new() { ["error"] = "课堂不存在。" };
            } else response = new() { ["mode"] = "scan", ["pairId"] = "test-pair", ["url"] = "http://upstream.example" + scanPath };
        } else if (request.Request.Url.AbsolutePath.EndsWith("/device/pair/cancel")) {
            using var reader = new StreamReader(request.Request.InputStream);
            cancellationRequest = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
            response = new() { ["ok"] = true };
        } else if (request.Request.Url.AbsolutePath.EndsWith("/receipt-ids")) {
            using var reader = new StreamReader(request.Request.InputStream);
            var body = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
            response = new() { ["commandIds"] = new JsonArray(body["ids"]!.AsArray().Where(n => !localCommandIds.Contains(n!.GetValue<string>())).Select(n => n!.DeepClone()).ToArray()) };
        } else {
            using var reader = new StreamReader(request.Request.InputStream);
            var body = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
            received.Enqueue(body.DeepClone().AsObject());
            var syncedId = body["session"]!["id"]!.GetValue<string>();
            if (syncedId == heldSyncId) {
                heldSyncStarted!.TrySetResult();
                await releaseSync!.Task.WaitAsync(lifetime.Token);
            }
            if (request.Request.Headers["Authorization"] != "Bearer isolated-device-token" || request.Request.Headers["X-ICeClass-Class-Id"] != "c1" ||
                request.Request.Headers["X-ICeClass-Binding"] is not ("0" or "9")) failures.Enqueue("native authentication headers missing");
            if (syncedId == timedOutSyncId) {
                request.Response.StatusCode = 408; response = new() { ["error"] = "本堂课同步超时。" };
            } else {
                if (!loseReply) syncedSessions.TryAdd(syncedId, 0);
                var ids = syncedId == incompleteReceiptBatchId && body["receipts"]!.AsArray().Count == 2
                    ? new JsonArray() : new JsonArray(body["receipts"]!.AsArray().Select(r => r!["id"]!.DeepClone()).ToArray());
                if (syncedId == malformedReceiptId) ids = new JsonArray((JsonNode?)null);
                response = new() { ["syncedSeq"] = body["session"]!["seq"]!.DeepClone(), ["receiptIds"] = ids };
            }
        }
        var bytes = Encoding.UTF8.GetBytes(response.ToJsonString()); request.Response.ContentType = "application/json";
        request.Response.ContentLength64 = bytes.Length + (loseReply && request.Request.Url.AbsolutePath.EndsWith("/sync") ? 128 : 0);
        await request.Response.OutputStream.WriteAsync(bytes);
        if (loseReply && request.Request.Url.AbsolutePath.EndsWith("/sync")) request.Response.Abort(); else request.Response.Close();
    } catch (Exception error) when (error is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException) { }
}
var serving = Task.Run(async () => {
    try {
        while (!lifetime.IsCancellationRequested) {
            var request = await listener.GetContextAsync().WaitAsync(lifetime.Token);
            handlers.Add(Handle(request));
        }
    } catch (Exception error) when (error is OperationCanceledException or HttpListenerException or ObjectDisposedException) { }
});
void Check(bool success, string name) { if (!success) throw new Exception(name); count++; Console.WriteLine("PASS " + name); }
void Refuses(Action action, string name) { try { action(); } catch (InvalidOperationException) { Check(true, name); return; } throw new Exception("未拒绝：" + name); }
JsonObject Initial(string id) => new() {
    ["session"] = new JsonObject { ["schema"] = 1, ["id"] = id, ["classId"] = "c1", ["deviceId"] = "d1", ["subjectId"] = "math", ["seq"] = 0, ["generation"] = 1, ["source"] = "board", ["sourceId"] = "board", ["endedAt"] = null, ["questions"] = new JsonArray(), ["currentQuestionId"] = null, ["currentRoundId"] = null },
    ["events"] = new JsonArray(), ["receipts"] = new JsonObject(), ["syncedSeq"] = 0, ["reviewError"] = null
};
JsonObject Advance(JsonObject input, string action, string? source = null, JsonObject? content = null) {
    var j = input.DeepClone().AsObject();
    Append(j, action, source, content);
    return j;
}
void Append(JsonObject j, string action, string? source = null, JsonObject? content = null) {
    var s = j["session"]!.AsObject(); var seq = s["seq"]!.GetValue<int>() + 1; var id = Guid.NewGuid().ToString();
    var payload = content?.DeepClone().AsObject() ?? (source is null ? new JsonObject() : new JsonObject { ["source"] = "phone", ["sourceId"] = source });
    var command = new JsonObject { ["id"] = id, ["sessionId"] = s["id"]!.DeepClone(), ["action"] = action, ["payload"] = payload.DeepClone(), ["generation"] = s["generation"]!.DeepClone(), ["sourceId"] = s["sourceId"]!.DeepClone(), ["questionId"] = s["currentQuestionId"]?.DeepClone(), ["roundId"] = s["currentRoundId"]?.DeepClone() };
    j["events"]!.AsArray().Add(new JsonObject { ["id"] = id, ["seq"] = seq, ["action"] = action, ["at"] = 1000 + seq, ["payload"] = payload.DeepClone(), ["generation"] = command["generation"]!.DeepClone(), ["sourceId"] = command["sourceId"]!.DeepClone(), ["questionId"] = command["questionId"]?.DeepClone(), ["roundId"] = command["roundId"]?.DeepClone() });
    s["seq"] = seq; if (action is "add_question" or "start_round" or "end_round" or "resume_round" or "recover" or "set_source" or "set_multi_option" or "end_session") s["generation"] = s["generation"]!.GetValue<int>() + 1;
    if (source is not null) { s["source"] = "phone"; s["sourceId"] = source; }
    j["receipts"]![id] = new JsonObject { ["fingerprint"] = command.ToJsonString(), ["result"] = new JsonObject { ["seq"] = seq, ["status"] = "confirmed", ["state"] = new JsonObject { ["sessionId"] = s["id"]!.DeepClone(), ["seq"] = seq, ["className"] = "", ["generation"] = s["generation"]!.DeepClone() } } };
}
JsonObject RelayBody(JsonObject journal, string className) {
    var requestId = journal["events"]!.AsArray().Last()!["id"]!.GetValue<string>();
    var result = journal["receipts"]![requestId]!["result"]!.DeepClone(); result!["state"]!["className"] = className;
    return new JsonObject { ["sessionId"] = journal["session"]!["id"]!.DeepClone(), ["state"] = result["state"]!.DeepClone(),
        ["receipts"] = new JsonArray(new JsonObject { ["id"] = requestId, ["result"] = result }) };
}
async Task CheckArchivePolling() {
    const int lessons = 24, events = 276, iterations = 5;
    var config = new ReceiverConfig { Endpoint = endpoint + "/" + Guid.NewGuid().ToString("N"), ClassId = "c1",
        ClassName = "合成归档班", DeviceId = "d1", DeviceToken = "isolated-device-token" };
    var root = Path.Combine(AppContext.BaseDirectory, "CardQuizData", CardQuizService.BindingKey(config));
    var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions"));
    var cache = Directory.CreateDirectory(Path.Combine(root, "cache"));
    string SeedArchive(int size, int delivered, bool phone = false) {
        var id = Guid.NewGuid().ToString();
        var j = Initial(id);
        for (var i = 1; i < size; i++)
            Append(j, i == 1 && phone ? "set_source" : "recover", i == 1 && phone ? "synthetic-phone" : null);
        Append(j, "end_session");
        j["session"]!["startedAt"] = 1000;
        j["session"]!["endedAt"] = 1000 + size;
        j["syncedSeq"] = size;
        File.WriteAllText(Path.Combine(sessions.FullName, id + ".json"), j.ToJsonString());
        if (delivered > 0)
            File.WriteAllText(Path.Combine(cache.FullName, "receipt-" + id + ".json"), new JsonObject { ["seq"] = delivered }.ToJsonString());
        return id;
    }
    var archived = Enumerable.Range(0, lessons).Select(_ => SeedArchive(events, events)).ToArray();
    // Hold the background worker in its loopback bootstrap while driving its outbox passes below.
    var pauseBootstrap = holdBootstrap = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bootstrapStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var service = CardQuizService.For(config);
    await bootstrapStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    async Task<(double Milliseconds, double Bytes)> Measure(Func<Task> pass, int passes = iterations) {
        var bytes = GC.GetTotalAllocatedBytes(true);
        var timer = Stopwatch.StartNew();
        for (var i = 0; i < passes; i++) await pass();
        return (timer.Elapsed.TotalMilliseconds / passes, (GC.GetTotalAllocatedBytes(true) - bytes) / (double)passes);
    }
    var cold = await Measure(() => service.SyncPendingAsync(false, lifetime.Token), 1);
    var idle = await Measure(() => service.SyncPendingAsync(false, lifetime.Token));
    var poll = await Measure(() => Task.FromResult(service.Status(archived[0])));
    Console.WriteLine($"24 x 276, cold outbox {cold.Milliseconds:F2} ms / {cold.Bytes:N0} B");
    Console.WriteLine($"Mean of {iterations} warm passes: idle outbox {idle.Milliseconds:F2} ms / {idle.Bytes:N0} B; open completed lesson status {poll.Milliseconds:F2} ms / {poll.Bytes:N0} B");
    Check(idle.Bytes < 1024 * 1024 && poll.Bytes < 1024 * 1024, "空队列和打开课堂的状态轮询均不反复解析已完成归档");

    JsonNode Status(JsonObject snapshot, string id) => snapshot["journals"]!.AsArray().Single(j => j!["session"]!["id"]!.GetValue<string>() == id)!;
    using (var held = File.Open(Path.Combine(sessions.FullName, archived[0] + ".json"), FileMode.Open, FileAccess.Read, FileShare.None)) {
        var snapshot = service.Status(archived[0]);
        var finished = snapshot["journals"]!.AsArray().Single()!;
        Check(snapshot["errors"]!.AsArray().Count == 0 && finished["syncedSeq"]!.GetValue<int>() == events &&
            finished["session"]!["id"]!.GetValue<string>() == archived[0] && finished["session"]!["endedAt"]!.GetValue<long>() == 1276 &&
            finished["reviewError"] is null && finished["events"] is null && finished["receipts"] is null && finished["session"]!["questions"] is null,
            "已同步的当前课堂仍可查状态，热轮询不打开其归档");
        var reopened = new CardQuizStore(root, config.ClassId, config.DeviceId).Load(archived[1]);
        var selected = reopened["journals"]!.AsArray().Single()!;
        Check(reopened["errors"]!.AsArray().Count == 0 && JsonNode.DeepEquals(selected, service.Store.Read(archived[1])) &&
            selected["events"]!.AsArray().Count == events && selected["receipts"]!.AsObject().Count == events &&
            selected["session"]!["questions"] is JsonArray, "冷存储按选定编号恢复完整旧记录，独立于锁定的其他课堂");
    }
    var all = service.Load()["journals"]!.AsArray();
    Check(all.Count == lessons && all.All(j => j!["events"]!.AsArray().Count == events && j["receipts"]!.AsObject().Count == events),
        "未指定课堂的 load 始终返回每堂完整记录");

    var orphan = SeedArchive(3, 0, phone: true);
    var calls = received.Count;
    using (var held = File.Open(Path.Combine(sessions.FullName, orphan + ".json"), FileMode.Open, FileAccess.Read, FileShare.None)) {
        await service.SyncPendingAsync(false, lifetime.Token);
        Check(received.Count == calls && service.Status(archived[0])["errors"]!.AsArray().Count == 1,
            "首次发现但暂不可读的归档保留读取错误");
    }
    await service.SyncPendingAsync(false, lifetime.Token);
    var upload = received.Last();
    Check(received.Count == calls + 1 && upload["session"]!["id"]!.GetValue<string>() == orphan &&
        upload["events"]!.AsArray().Count == 0 && upload["receipts"]!.AsArray().Count == 2 &&
        service.Store.LoadCache("receipt-" + orphan)!["seq"]!.GetValue<int>() == 3,
        "热队列发现旧格式的孤立归档，仅补传缺少进度的手机回执");

    var review = SeedArchive(3, 1, phone: true);
    service.Store.MarkReview(review, "待核对");
    var live = Guid.NewGuid().ToString();
    var journal = service.Store.Commit(Initial(live));
    var backlog = service.Status(live)["journals"]!.AsArray();
    var active = await Measure(() => Task.FromResult(service.Status(live)));
    Console.WriteLine($"Active lesson status with review backlog, mean of {iterations}: {active.Milliseconds:F2} ms / {active.Bytes:N0} B");
    Check(active.Bytes < 1024 * 1024 && backlog.Count == 2 && backlog.Any(j => j!["session"]!["id"]!.GetValue<string>() == live) &&
        backlog.Any(j => j!["session"]!["id"]!.GetValue<string>() == review && j["reviewError"]!.GetValue<string>() == "待核对"),
        "活动课堂反复轮询保留本堂和待核对列表，跳过已完成历史");
    calls = received.Count;
    var skipped = Status(await service.SyncAsync(false, lifetime.Token), review);
    Check(received.Count == calls && skipped["reviewError"]!.GetValue<string>() == "待核对", "待核对的回执保留在列表且后台不重试");
    var retried = Status(await service.SyncAsync(true, lifetime.Token), review);
    Check(received.Count == calls + 1 && retried["reviewError"] is null && retried["syncedSeq"]!.GetValue<int>() == 3 &&
        service.Store.LoadCache("receipt-" + review)!["seq"]!.GetValue<int>() == 3, "手动重试补齐回执并返回最新核对状态");

    journal = service.Store.Commit(Advance(journal, "set_source", "synthetic-phone"));
    heldSyncId = live;
    heldSyncStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    releaseSync = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var first = service.SyncPendingAsync(false, lifetime.Token);
    try {
        await heldSyncStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        service.Store.Commit(Advance(journal, "recover"));
    } finally {
        releaseSync.TrySetResult();
        await first;
        heldSyncId = null;
    }
    var next = Status(await service.SyncAsync(false, lifetime.Token), live);
    upload = received.Last();
    Check(upload["session"]!["id"]!.GetValue<string>() == live && upload["fromSeq"]!.GetValue<int>() == 2 &&
        upload["events"]!.AsArray().Count == 1 && upload["receipts"]!.AsArray().Count == 1 &&
        next["syncedSeq"]!.GetValue<int>() == 2 && service.Store.LoadCache("receipt-" + live)!["seq"]!.GetValue<int>() == 2,
        "上传期间追加的事件与手机回执由下一轮补齐");
    CardQuizService.Stop();
    pauseBootstrap.TrySetResult();
}
async Task CheckSyncWakeAndDispose() {
    var config = new ReceiverConfig { Endpoint = endpoint + "/" + Guid.NewGuid().ToString("N"), ClassId = "c1",
        ClassName = "合成同步班", DeviceId = "d1", DeviceToken = "isolated-device-token" };
    var root = Path.Combine(AppContext.BaseDirectory, "CardQuizData", CardQuizService.BindingKey(config));
    var seed = new CardQuizStore(root, config.ClassId, config.DeviceId);
    var id = Guid.NewGuid().ToString();
    var journal = seed.Commit(Initial(id));
    journal = seed.Commit(Advance(journal, "recover"));
    bootstrapStatus = 200;
    var service = CardQuizService.For(config);
    string ReceiptKey() => "receipt-" + id;
    async Task WaitForReceiptAsync(int seq, TimeSpan timeout, string error) {
        using var deadline = new CancellationTokenSource(timeout);
        try {
            while (service.Store.LoadCache(ReceiptKey())?["seq"]?.GetValue<int>() != seq)
                await Task.Delay(10, deadline.Token);
        } catch (OperationCanceledException) { throw new Exception(error); }
    }
    await WaitForReceiptAsync(1, TimeSpan.FromSeconds(5), "首次后台同步未就绪");
    var latency = Stopwatch.StartNew();
    journal = service.Commit(Advance(journal, "recover"));
    await WaitForReceiptAsync(2, TimeSpan.FromSeconds(2), "提交未主动唤醒已空闲的后台同步");
    Check(true, $"成功落盘唤醒后台同步并收到回执（{latency.ElapsedMilliseconds} ms）");

    // Keep the worker idle and hold the current session in a foreground upload.
    var closed = Advance(journal, "end_session"); closed["session"]!["endedAt"] = 1003L;
    service.Store.Commit(closed);
    using (File.Open(Path.Combine(root, "cache", "sync-" + id + ".json"), FileMode.Open, FileAccess.Read, FileShare.Read)) {
        try { await service.SyncSessionAsync(id, lifetime.Token); throw new Exception("旁路写入失败后同步仍报告成功"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        Check(service.Store.Read(id)!["syncedSeq"]!.GetValue<int>() == 2 &&
            service.Store.LoadCache(ReceiptKey())?["seq"]?.GetValue<int>() == 2, "服务器已确认但同步旁路落盘失败时保持两个本机检查点");
    }
    heldSyncId = id;
    heldSyncStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    releaseSync = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var uploading = service.SyncSessionAsync(id, lifetime.Token);
    await heldSyncStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var waiting = service.SyncSessionAsync(id, lifetime.Token);
    CardQuizService.Stop();
    foreach (var call in new[] { uploading, waiting }) {
        try { await call.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("停止后同步请求仍报告成功"); }
        catch (OperationCanceledException) { }
    }
    Check(service.Store.Read(id)!["syncedSeq"]!.GetValue<int>() == 2, "停止取消正在上传及同一课堂排队的操作，保留待传状态");
    heldSyncId = null;
    releaseSync.TrySetResult();
    service = CardQuizService.For(config);
    await WaitForReceiptAsync(3, TimeSpan.FromSeconds(5), "重建服务未恢复待传记录");
    Check(service.Store.Read(id)!["syncedSeq"]!.GetValue<int>() == 3, "服务重建后继续上传停止前落盘的记录");
    CardQuizService.Stop();
}
async Task MeasureJournalWrites() {
    const int samples = 8;
    var config = new ReceiverConfig { Endpoint = endpoint + "/" + Guid.NewGuid().ToString("N"), ClassId = "c1",
        ClassName = "合成写入测速班", DeviceId = "d1", DeviceToken = "isolated-device-token" };
    var root = Path.Combine(AppContext.BaseDirectory, "CardQuizData", CardQuizService.BindingKey(config));
    var id = Guid.NewGuid().ToString();
    var journal = Initial(id);
    var text = new JsonObject { ["text"] = new string('x', 4096) };
    for (var i = 0; i < 276; i++) Append(journal, "edit_question", content: text);
    var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName, id + ".json");
    File.WriteAllText(path, journal.ToJsonString());
    var pause = holdBootstrap = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bootstrapStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var service = CardQuizService.For(config);
    await bootstrapStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    try {
        journal = service.Commit(Advance(journal, "recover"));
        service.Store.MarkSynced(id, 277);
        double commitMs = 0, syncMs = 0;
        long commitBytes = 0, syncBytes = 0;
        for (var i = 0; i < samples; i++) {
            var update = Advance(journal, "recover");
            var start = Stopwatch.GetTimestamp();
            var before = GC.GetAllocatedBytesForCurrentThread();
            journal = service.Commit(update);
            commitBytes += GC.GetAllocatedBytesForCurrentThread() - before;
            commitMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            before = GC.GetAllocatedBytesForCurrentThread();
            start = Stopwatch.GetTimestamp();
            service.Store.MarkSynced(id, 278 + i);
            syncBytes += GC.GetAllocatedBytesForCurrentThread() - before;
            syncMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        var sidecar = new FileInfo(Path.Combine(root, "cache", "sync-" + id + ".json"));
        Console.WriteLine($"Journal {new FileInfo(path).Length:N0} B, sync sidecar {(sidecar.Exists ? sidecar.Length : 0):N0} B");
        Console.WriteLine($"Mean of {samples} writes: commit {commitMs / samples:F2} ms / {commitBytes / samples:N0} B; mark synced {syncMs / samples:F2} ms / {syncBytes / samples:N0} B");
    } finally {
        CardQuizService.Stop();
        pause.TrySetResult();
    }
}
async Task CheckPublicationImages() {
    var config = new ReceiverConfig { Endpoint = endpoint + "/" + Guid.NewGuid().ToString("N"), ClassId = "c1",
        ClassName = "合成题图班", DeviceId = "d1", DeviceToken = "isolated-device-token" };
    const int MiB = 1024 * 1024;
    string AddPublication(int count, int size, string mime = "image/png", bool chunked = false, bool duplicate = false) {
        var id = Guid.NewGuid().ToString();
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid().ToString()).ToArray();
        foreach (var imageId in ids) testImages[imageId] = (mime, size, chunked);
        publicationImages[id] = duplicate ? [..ids, ids[0]] : ids;
        publications.Add(new JsonObject { ["id"] = id });
        return id;
    }
    publications.Clear();
    var bounded = AddPublication(9, 2, duplicate: true);
    var oversize = AddPublication(1, 2 * MiB + 1, chunked: true);
    var wrongMime = AddPublication(1, 10, "image/gif");
    var totalOversize = AddPublication(17, 2 * MiB);
    bootstrapStatus = 200;
    var service = CardQuizService.For(config);
    await service.BootstrapAsync(lifetime.Token);
    fourImagesStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    releaseImages = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var download = service.PublicationAsync(bounded, lifetime.Token);
    try {
        try { await fourImagesStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { throw new Exception("题图下载未同时发出四个请求"); }
    } finally { releaseImages.TrySetResult(); }
    var snapshot = await download;
    Check(peakImages == 4 && snapshot["images"]!.AsObject().Count == 9 &&
        imageRequests.Count == 9 && failures.Count == 0, "九张不同题图分批并发且仅下载一次，图片请求携带原设备授权");
    Check(service.Store.LoadCache("publication-" + bounded)?["images"]?.AsObject().Count == 9 &&
        service.Status()["context"]!["publications"]!.AsArray().Any(p => p!["id"]!.GetValue<string>() == bounded && p["cached"]!.GetValue<bool>()),
        "全量下载完成后一次性落盘并显示缓存");
    var root = Path.Combine(AppContext.BaseDirectory, "CardQuizData", CardQuizService.BindingKey(config));
    using (File.Open(Path.Combine(root, "cache", "publication-" + bounded + ".json"), FileMode.Open, FileAccess.Read, FileShare.None))
        Check(service.Status()["context"]!["publications"]!.AsArray()
            .Any(p => p!["id"]!.GetValue<string>() == bounded && p["cached"]!.GetValue<bool>()), "状态轮询检查缓存存在性且无需打开题图文件");
    foreach (var (id, message) in new[] { (oversize, "单张流式图片超过 2 MiB"), (wrongMime, "图片类型未经允许"), (totalOversize, "总图片超过 32 MiB") }) {
        try { await service.PublicationAsync(id, lifetime.Token); throw new Exception(message + "但仍返回成功"); }
        catch (InvalidDataException) { }
        Check(service.Store.LoadCache("publication-" + id) is null, message + "时不保存半份题单");
    }
    CardQuizService.Stop();
    publications.Clear();
}
try {
    if (args is ["--archive-checks"]) { await CheckArchivePolling(); Console.WriteLine($"{count} checks passed"); return; }
    if (args is ["--write-bench"]) { await MeasureJournalWrites(); return; }
    if (args is ["--wake-checks"]) { await CheckSyncWakeAndDispose(); Console.WriteLine($"{count} checks passed"); return; }
    if (args is ["--publication-checks"]) { await CheckPublicationImages(); Console.WriteLine($"{count} checks passed"); return; }
    var config = new ReceiverConfig { Endpoint = endpoint, ClassId = "c1", ClassName = "隔离服务检查班", BindingVersion = 9, DeviceId = "d1", DeviceToken = "isolated-device-token" };
    var service = CardQuizService.For(config); await bootstrap.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(service.Matches(config) && ReferenceEquals(service, CardQuizService.For(config)), "运行时绑定复用不使用磁盘DPAPI保护副本");
    var renamed = config.Snapshot();
    renamed.ClassName = "合成新班名";
    Check(ReferenceEquals(service, CardQuizService.For(renamed)) && service.Status()["className"]!.GetValue<string>() == renamed.ClassName,
          "班名变更刷新纸卡展示，不重启队列");
    renamed.BindingVersion++;
    Check(!service.Matches(renamed) && service.Matches(config), "仅换绑代次改变也会停止复用旧纸卡服务");
    CardQuizService.For(config);
    var sid = Guid.NewGuid().ToString(); var j = Initial(sid); service.Store.Commit(j);
    var invitation = await service.PairAsync(sid, lifetime.Token);
    Check(invitationRequest?["quickScan"]?.GetValue<bool>() == true && invitationRequest["sessionId"]?.GetValue<string>() == sid &&
          invitation["url"]?.GetValue<string>() == endpoint + scanPath, "扫码链接沿用白板绑定地址并保留本堂邀请");
    await service.CancelPairAsync(sid, "test-pair", lifetime.Token);
    Check(cancellationRequest?["pairId"]?.GetValue<string>() == "test-pair" && cancellationRequest["sessionId"]?.GetValue<string>() == sid,
          "取消邀请只提交原课堂和配对编号");

    var historyId = Guid.NewGuid().ToString(); var history = Initial(historyId); service.Store.Commit(history);
    history = Advance(history, "end_session"); history["session"]!["endedAt"] = 1001; service.Store.Commit(history);
    heldSyncId = historyId;
    heldSyncStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    releaseSync = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var backgroundSync = service.SyncAsync(false, lifetime.Token);
    try {
        await heldSyncStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var fromKnown = await service.PairAsync(sid, lifetime.Token).WaitAsync(TimeSpan.FromSeconds(2));
        Check(fromKnown["mode"]!.GetValue<string>() == "scan" && !backgroundSync.IsCompleted, "历史课堂上传未完成时已登记课堂仍立即拿到手机码");
        var freshId = Guid.NewGuid().ToString(); var fresh = Initial(freshId); service.Store.Commit(fresh);
        service.Store.Commit(Advance(fresh, "recover")); unregisteredSessionId = freshId;
        var fromFresh = await service.PairAsync(freshId, lifetime.Token).WaitAsync(TimeSpan.FromSeconds(2));
        Check(fromFresh["mode"]!.GetValue<string>() == "scan" && service.Store.Read(freshId)!["syncedSeq"]!.GetValue<int>() == 1 &&
              service.Store.Read(historyId)!["syncedSeq"]!.GetValue<int>() == 0, "新课堂只补传本堂记录即可签发手机码");
        fresh = Advance(service.Store.Read(freshId)!, "set_source", Guid.NewGuid().ToString()); service.Store.Commit(fresh);
        fresh = Advance(fresh, "recover"); service.Store.Commit(fresh);
        timedOutSyncId = freshId;
        try {
            await service.SyncSessionAsync(freshId, lifetime.Token).WaitAsync(TimeSpan.FromSeconds(2));
            throw new Exception("HTTP 408 was accepted");
        } catch (Exception error) when (error.Message == "本堂课同步超时。") { }
        var afterTimeout = service.Store.Read(freshId)!;
        Check(afterTimeout["reviewError"] is null && afterTimeout["syncedSeq"]!.GetValue<int>() == 1,
              "HTTP 408 保留待同步记录且允许重试");
        timedOutSyncId = null;
        var beforeRetry = received.Count;
        var syncCurrent = service.SyncSessionAsync(freshId, lifetime.Token);
        var duplicate = service.SyncSessionAsync(freshId, lifetime.Token);
        await Task.WhenAll(syncCurrent, duplicate).WaitAsync(TimeSpan.FromSeconds(2));
        Check(syncCurrent.Result["syncedSeq"]!.GetValue<int>() == 3 && duplicate.Result["syncedSeq"]!.GetValue<int>() == 3 &&
              received.Count == beforeRetry + 1 && !backgroundSync.IsCompleted, "同一课堂并发同步按已确认序号串行，历史上传不阻塞切源");
        await service.RelayAsync(RelayBody(fresh, config.ClassName), lifetime.Token).WaitAsync(TimeSpan.FromSeconds(2));
        Check(relayed.Last()["sessionId"]!.GetValue<string>() == freshId && !backgroundSync.IsCompleted,
              "历史上传未完成时手机仍能收到本机成功回执");
    } finally {
        releaseSync.TrySetResult(); await backgroundSync;
        heldSyncId = unregisteredSessionId = timedOutSyncId = null;
    }
    j = Advance(j, "set_source", Guid.NewGuid().ToString()); service.Store.Commit(j); j = Advance(j, "recover"); service.Store.Commit(j);
    service.Store.SaveCache("receipt-" + sid, new JsonObject { ["seq"] = 0 });
    var cacheRoot = (string)typeof(CardQuizStore).GetField("_root", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(service.Store)!;
    using (var locked = new FileStream(Path.Combine(cacheRoot, "cache", "receipt-" + sid + ".json"), FileMode.Open, FileAccess.Read, FileShare.Read)) {
        var beforeSend = received.Count;
        try { await service.SyncAsync(false, lifetime.Token); throw new Exception("receipt name write failure was accepted"); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        Check(received.Count == beforeSend && service.Store.Read(sid)!["syncedSeq"]!.GetValue<int>() == 0, "原回执班名无法持久化时不发送同步或推进进度");
    }
    loseReply = true;
    try { await service.SyncAsync(false, lifetime.Token); throw new Exception("truncated response was accepted"); } catch (HttpRequestException) { } catch (IOException) { }
    Check(service.Store.Read(sid)!["syncedSeq"]!.GetValue<int>() == 0, "丢失HTTP确认不推进同步进度");
    var original = received.Last()["receipts"]!.DeepClone(); var originalClassName = config.ClassName;
    Check(service.Store.LoadCache("receipt-" + sid)?["className"]?.GetValue<string>() == originalClassName, "首次发送前持久化回执班名，丢失响应仍可原样恢复");
    CardQuizService.Stop(); config.ClassName = "更名后的隔离检查班"; service = CardQuizService.For(config);
    loseReply = false; await service.SyncAsync(false, lifetime.Token);
    Check(JsonNode.DeepEquals(original, received.Last()["receipts"]), "后台重试发送同一持久化原回执");
    Check(service.Store.LoadCache("receipt-" + sid)!["className"]!.GetValue<string>() == originalClassName, "班级更名并重启后保留第一次回执班名");
    Check(service.Store.LoadCache("receipt-" + sid)!["seq"]!.GetValue<int>() == 2, "手机回执送达进度独立落盘");
    Check(received.Last()["receipts"]!.AsArray().Count == 1 && received.Last()["receipts"]![0]!["result"]!["state"]!["className"]!.GetValue<string>() == originalClassName, "只补传手机来源并提供原匿名班名");
    var calls = received.Count; await service.SyncAsync(false, lifetime.Token); Check(received.Count == calls, "已确认同步和回执不重复发送");
    var receiptProgress = service.Store.LoadCache("receipt-" + sid)!; receiptProgress["seq"] = 0;
    service.Store.SaveCache("receipt-" + sid, receiptProgress); await service.SyncAsync(false, lifetime.Token);
    Check(received.Last()["events"]!.AsArray().Count == 0 && received.Last()["fromSeq"]!.GetValue<int>() == 3 && received.Last()["receipts"]!.AsArray().Count == 1, "事件已同步时仍补传缺少确认的历史手机回执");
    for (var i = 0; i < 130; i++) { j = Advance(j, "recover"); service.Store.Commit(j); }
    var beforeBatch = received.Count;
    await service.SyncAsync(false, lifetime.Token);
    var batch = received.Skip(beforeBatch).ToArray();
    Check(batch.Length == 2 && batch[0]["events"]!.AsArray().Count == 130 && batch[0]["receipts"]!.AsArray().Count == 128 &&
        batch[1]["fromSeq"]!.GetValue<int>() == 133 && batch[1]["events"]!.AsArray().Count == 0 && batch[1]["receipts"]!.AsArray().Count == 2 &&
        service.Store.LoadCache("receipt-" + sid)!["seq"]!.GetValue<int>() == 132, "130 份回执在一轮分两批补齐，后一批不重发已确认事件");
    receiptProgress["seq"] = 2;
    service.Store.SaveCache("receipt-" + sid, receiptProgress);
    incompleteReceiptBatchId = sid;
    try { await service.SyncAsync(false, lifetime.Token); throw new Exception("缺少手机回执确认的批次被接受"); }
    catch (InvalidDataException) { }
    Check(service.Store.LoadCache("receipt-" + sid)!["seq"]!.GetValue<int>() == 130, "第二批未获完整确认时保留第一批检查点");
    incompleteReceiptBatchId = null;
    var beforeRetryBatch = received.Count;
    await service.SyncAsync(false, lifetime.Token);
    Check(received.Count == beforeRetryBatch + 1 && service.Store.LoadCache("receipt-" + sid)!["seq"]!.GetValue<int>() == 132 &&
        JsonNode.DeepEquals(batch[1]["receipts"], received.Last()["receipts"]),
        "重试使用原回执并补齐剩余批次");
    Check(failures.Count == 0, "设备认证保留在原生请求头");
    var relaySid = Guid.NewGuid().ToString(); var relayJournal = Initial(relaySid); service.Store.Commit(relayJournal);
    relayJournal = Advance(relayJournal, "set_source", Guid.NewGuid().ToString()); service.Store.Commit(relayJournal);
    relayJournal = Advance(relayJournal, "recover"); service.Store.Commit(relayJournal);
    service.Store.SaveCache("receipt-" + relaySid, new JsonObject { ["seq"] = 0 });
    using (var locked = new FileStream(Path.Combine(cacheRoot, "cache", "receipt-" + relaySid + ".json"), FileMode.Open, FileAccess.Read, FileShare.Read)) {
        var beforeRelay = relayed.Count;
        try { await service.RelayAsync(RelayBody(relayJournal, config.ClassName), lifetime.Token); throw new Exception("relay sent before receipt name was durable"); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        Check(relayed.Count == beforeRelay && service.Store.Read(relaySid)!["syncedSeq"]!.GetValue<int>() == 0, "实时回执班名无法持久化时不发送成功或推进进度");
    }
    var relayInput = RelayBody(relayJournal, config.ClassName); var relayInputBefore = relayInput.DeepClone();
    await service.RelayAsync(relayInput, lifetime.Token); var firstRelay = relayed.Last()["receipts"]![0]!.DeepClone();
    Check(service.Store.LoadCache("receipt-" + relaySid)!["className"]!.GetValue<string>() == config.ClassName && JsonNode.DeepEquals(relayInput, relayInputBefore), "实时回执先保存统一班名并保留调用者原结果");
    CardQuizService.Stop(); config.ClassName = "再次更名后的检查班"; service = CardQuizService.For(config);
    await service.SyncAsync(false, lifetime.Token);
    Check(JsonNode.DeepEquals(firstRelay!["result"], received.Last()["receipts"]![0]!["result"]), "实时先确认且首次补传前重启更名仍发送同一原结果");
    relayJournal = Advance(relayJournal, "recover"); service.Store.Commit(relayJournal);
    await service.RelayAsync(RelayBody(relayJournal, config.ClassName), lifetime.Token); var laterRelay = relayed.Last()["receipts"]![0]!.DeepClone();
    await service.SyncAsync(false, lifetime.Token);
    Check(JsonNode.DeepEquals(laterRelay!["result"], received.Last()["receipts"]![0]!["result"]) && laterRelay["result"]!["state"]!["className"]!.GetValue<string>() != config.ClassName, "更名后的新命令实时回执与后台补传共用已保存班名");
    var revokedEvents = 0; service.AuthorizationRevoked += _ => revokedEvents++;
    bootstrapStatus = 401; try { await service.BootstrapAsync(lifetime.Token); } catch (InvalidOperationException) { }
    Check(service.IsRevoked && revokedEvents == 1, "明确撤权发出停采集通知并持久化撤权");
    Refuses(() => service.Commit(Advance(j, "answer")), "撤权后原生提交拒绝新的采集事件");
    Refuses(() => service.Commit(Initial(Guid.NewGuid().ToString())), "撤权后不能新建课堂");
    j = Advance(j, "recover"); service.Commit(j); Check(service.Store.Read(sid)!["session"]!["seq"]!.GetValue<int>() == 133, "撤权后仍可可靠暂停原课堂而不新增答案");
    bootstrapStatus = 503; try { await service.BootstrapAsync(lifetime.Token); } catch (Exception) { }
    Check(service.IsRevoked, "暂时连接失败不能清除已确认撤权");
    bootstrapStatus = 200; await service.BootstrapAsync(lifetime.Token); Check(!service.IsRevoked, "更新的真实成功鉴权可恢复授权");

    var priorReview = service.Store.Read(sid)!["reviewError"]?.DeepClone(); relayStatus = 403;
    try { await service.RelayAsync(new JsonObject(), lifetime.Token); } catch (Exception) { }
    Check(!service.IsRevoked && JsonNode.DeepEquals(priorReview, service.Store.Read(sid)!["reviewError"]), "手机或资源403经设备鉴权成功后不扩大为整机撤权");
    relayStatus = 200;

    var root = (string)typeof(CardQuizStore).GetField("_root", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(service.Store)!;
    using (var locked = new FileStream(Path.Combine(root, "cache", "context.json"), FileMode.Open, FileAccess.Read, FileShare.Read)) {
        bootstrapStatus = 401; var before = revokedEvents;
        try { await service.BootstrapAsync(lifetime.Token); } catch (InvalidOperationException) { }
        Check(service.IsRevoked && revokedEvents == before + 1 && service.Load()["error"]!.GetValue<string>().Contains("未能保存"), "撤权缓存写入失败仍通知停机并明确未能持久化");
        try { await service.BootstrapAsync(lifetime.Token); } catch (InvalidOperationException) { }
        Check(revokedEvents == before + 2, "已置内存撤权后重试仍可通知停机而不丢失通知");
    }
    bootstrapStatus = 200; await service.BootstrapAsync(lifetime.Token);
    using (var locked = new FileStream(Path.Combine(root, "cache", "sync-" + sid + ".json"), FileMode.Open, FileAccess.Read, FileShare.Read)) {
        bootstrapStatus = 401; var before = revokedEvents;
        try { await service.BootstrapAsync(lifetime.Token); } catch (InvalidOperationException) { }
        Check(service.IsRevoked && revokedEvents == before + 1 && service.Load()["error"]!.GetValue<string>().Contains("未能保存"), "历史待核对标记写入失败仍到达停机通知");
    }
    bootstrapStatus = 200; await service.BootstrapAsync(lifetime.Token); await service.SyncAsync(true, lifetime.Token);

    var local = Advance(j, "edit_question"); var localId = local["events"]!.AsArray().Last()!["id"]!.GetValue<string>();
    localCommandIds.Add(localId);
    var command = JsonNode.Parse(local["receipts"]![localId]!["fingerprint"]!.GetValue<string>())!.AsObject();
    command["payload"]!["text"] = new string('x', 20000); local["events"]!.AsArray().Last()!["payload"] = command["payload"]!.DeepClone(); local["receipts"]![localId]!["fingerprint"] = command.ToJsonString();
    service.Store.Commit(local); j = Advance(local, "recover"); service.Store.Commit(j);
    await service.SyncAsync(false, lifetime.Token);
    Check(received.Last()["events"]!.AsArray().Count == 2 && received.Last()["receipts"]!.AsArray().Count == 1 && received.Last()["receipts"]![0]!["id"]!.GetValue<string>() != localId,
        "手机来源下本机长题目保留完整事件，仅实际手机请求进入有界回执通道");
    Check(service.Store.LoadCache("receipt-" + sid)!["seq"]!.GetValue<int>() == j["session"]!["seq"]!.GetValue<int>(), "本机长题目与后续手机回执全部确认后推进恢复进度");

    var publicationId = Guid.NewGuid().ToString(); publications.Add(new JsonObject { ["id"] = publicationId, ["title"] = "isolated", ["questionCount"] = 0 }); await service.BootstrapAsync(lifetime.Token);
    service.Store.SaveCache("publication-" + publicationId, new JsonObject { ["publication"] = new JsonObject { ["id"] = publicationId }, ["images"] = new JsonObject() });
    var started = Initial(Guid.NewGuid().ToString()); started["publicationId"] = publicationId; service.Commit(started);
    publications.Clear(); await service.BootstrapAsync(lifetime.Token);
    var future = Initial(Guid.NewGuid().ToString()); future["publicationId"] = publicationId;
    Refuses(() => service.Commit(future), "已获知题单撤回后在原生首次提交处拒绝新课堂");
    Check((await service.PublicationAsync(publicationId, lifetime.Token, started["session"]!["id"]!.GetValue<string>()))["publication"]!["id"]!.GetValue<string>() == publicationId, "题单撤回保留已经建立的原课堂快照");
    var deckSessionId = started["session"]!["id"]!.GetValue<string>();
    service.Commit(Advance(started, "recover"));
    await service.SyncSessionAsync(deckSessionId, lifetime.Token);
    var deckUpload = received.Last(body => body["session"]!["id"]!.GetValue<string>() == deckSessionId);
    Check(deckUpload["publicationId"]?.GetValue<string>() == publicationId, "原题单编号随课堂正常同步供课后报告读取");

    publications.Add(new JsonObject { ["id"] = publicationId });
    holdBootstrap = new(TaskCreationOptions.RunContinuationsAsynchronously); bootstrapStarted = new(TaskCreationOptions.RunContinuationsAsynchronously); var release = holdBootstrap;
    var earlier = service.BootstrapAsync(lifetime.Token); await bootstrapStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    publications.Clear(); var callsBefore = bootstrapCalls; var later = service.BootstrapAsync(lifetime.Token); await Task.Delay(80);
    Check(bootstrapCalls == callsBefore && maximumBootstrap == 1, "并发名单刷新串行请求和应用避免旧响应覆盖");
    release.TrySetResult(); await Task.WhenAll(earlier, later);
    Check(service.Store.LoadCache("context")!["publications"]!.AsArray().Count == 0, "最后接受的题单撤回不会被旧发布列表恢复");

    holdBootstrap = new(TaskCreationOptions.RunContinuationsAsynchronously); bootstrapStarted = new(TaskCreationOptions.RunContinuationsAsynchronously); release = holdBootstrap;
    earlier = service.BootstrapAsync(lifetime.Token); await bootstrapStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)); relayStatus = 401;
    try { await service.RelayAsync(new JsonObject(), lifetime.Token); } catch (Exception) { }
    release.TrySetResult(); await earlier;
    Check(service.IsRevoked && service.Store.LoadCache("context")!["revoked"]!.GetValue<bool>(), "其他设备请求已撤权后迟到的旧200不能解除撤权");

    bootstrapStatus = 200; relayStatus = 200; await service.BootstrapAsync(lifetime.Token);
    var delayedId = Guid.NewGuid().ToString();
    var delayed = Initial(delayedId); service.Store.Commit(delayed);
    delayed = Advance(delayed, "set_source", Guid.NewGuid().ToString()); service.Store.Commit(delayed);
    delayed = Advance(delayed, "recover"); service.Store.Commit(delayed);
    heldSyncId = delayedId;
    heldSyncStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    releaseSync = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var oldUpload = service.SyncSessionAsync(delayedId, lifetime.Token);
    Task<JsonObject> queuedUpload;
    try {
        await heldSyncStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        queuedUpload = service.SyncSessionAsync(delayedId, lifetime.Token);
        relayStatus = 401;
        try { await service.RelayAsync(new JsonObject(), lifetime.Token); } catch (Exception) when (service.IsRevoked) { }
        Check(service.IsRevoked && service.Store.Read(delayedId)!["reviewError"] is not null, "撤权将上传中的课堂保留为待核对");
        try { await service.SyncAsync(true, lifetime.Token); throw new Exception("撤权期间仍接受手动重传"); }
        catch (InvalidOperationException) { }
        relayStatus = 200;
        await service.BootstrapAsync(lifetime.Token);
    } finally {
        heldSyncId = null;
        releaseSync.TrySetResult();
    }
    foreach (var upload in new[] { oldUpload, queuedUpload }) {
        try { await upload; throw new Exception("新授权接受了上一轮设备授权的迟到回执或排队请求"); }
        catch (InvalidOperationException) { }
    }
    var retained = service.Store.Read(delayedId)!;
    Check(!service.IsRevoked && retained["reviewError"] is not null && retained["syncedSeq"]!.GetValue<int>() == 0 &&
          service.Store.LoadCache("receipt-" + delayedId)!["seq"]!.GetValue<int>() == 0,
          "旧授权回执不能抹去待核对标记或推进事件和手机回执进度");
    malformedReceiptId = delayedId;
    try { await service.SyncSessionAsync(delayedId, lifetime.Token); throw new Exception("空白手机回执被接受"); }
    catch (InvalidDataException) { }
    Check(service.Store.Read(delayedId)!["syncedSeq"]!.GetValue<int>() == 0 &&
          service.Store.LoadCache("receipt-" + delayedId)!["seq"]!.GetValue<int>() == 0,
          "数量相符但编号为空的手机回执不推进同步进度");
    malformedReceiptId = null;
    await service.SyncSessionAsync(delayedId, lifetime.Token);
    var attempts = received.Where(body => body["session"]!["id"]!.GetValue<string>() == delayedId).ToArray();
    Check(attempts.Length == 3 && attempts.All(body => JsonNode.DeepEquals(attempts[0], body)) &&
          service.Store.Read(delayedId)!["reviewError"] is null && service.Store.LoadCache("receipt-" + delayedId)!["seq"]!.GetValue<int>() == 2,
          "重新鉴权后按原批次重试，只在新确认到达后恢复进度");

    var multiId = Guid.NewGuid().ToString(); var multiQuestionId = Guid.NewGuid().ToString(); var multiRoundId = Guid.NewGuid().ToString();
    var multi = Initial(multiId); var multiSession = multi["session"]!;
    multiSession["cardVersion"] = "ice-v1"; multiSession["source"] = "phone"; multiSession["sourceId"] = Guid.NewGuid().ToString();
    multiSession["currentQuestionId"] = multiQuestionId; multiSession["currentRoundId"] = multiRoundId;
    multiSession["questions"] = new JsonArray(new JsonObject { ["id"] = multiQuestionId, ["type"] = "multiple", ["options"] = new JsonArray("甲", "乙"), ["answer"] = "A",
        ["rounds"] = new JsonArray(new JsonObject { ["id"] = multiRoundId, ["status"] = "collecting", ["activeOption"] = "A", ["generation"] = 1, ["answers"] = new JsonObject(), ["exempt"] = new JsonArray() }) });
    JsonObject MultiRound(JsonObject journal) => journal["session"]!["questions"]![0]!["rounds"]![0]!.AsObject();
    void MultiPublic(JsonObject journal, string target, int received, int optionReceived) {
        var state = journal["receipts"]!.AsObject().Last().Value!["result"]!["state"]!;
        state["questionType"] = "multiple"; state["activeOption"] = target; state["received"] = received; state["optionReceived"] = optionReceived;
    }
    service.Commit(multi);
    multi = Advance(multi, "answer", content: new JsonObject { ["cardNumber"] = 1, ["option"] = "B", ["targetOption"] = "A" });
    MultiRound(multi)["answers"]!["s1"] = new JsonObject { ["choices"] = new JsonObject { ["A"] = false }, ["option"] = "", ["confirmedAt"] = 1001, ["seq"] = 1 };
    MultiPublic(multi, "A", 0, 1); service.Commit(multi);
    multi = Advance(multi, "set_multi_option", content: new JsonObject { ["option"] = "B" });
    MultiRound(multi)["activeOption"] = "B"; MultiRound(multi)["generation"] = 2; MultiPublic(multi, "B", 0, 0); service.Commit(multi);
    Check(service.Load()["journals"]!.AsArray().Any(n => n!["session"]!["id"]!.GetValue<string>() == multiId), "服务载入包含新换项动作的部分多选记录");
    multi = Advance(multi, "answer", content: new JsonObject { ["cardNumber"] = 1, ["option"] = "B", ["targetOption"] = "B" });
    MultiRound(multi)["answers"]!["s1"]!["choices"]!["B"] = false;
    MultiRound(multi)["answers"]!["s1"]!["confirmedAt"] = 1003; MultiRound(multi)["answers"]!["s1"]!["seq"] = 3;
    MultiPublic(multi, "B", 1, 1); service.Commit(multi);
    loseReply = true;
    try { await service.SyncAsync(false, lifetime.Token); throw new Exception("truncated multiple sync was accepted"); } catch (HttpRequestException) { } catch (IOException) { }
    var multiWire = received.Last(n => n["session"]!["id"]!.GetValue<string>() == multiId).DeepClone();
    Check(service.Store.Read(multiId)!["syncedSeq"]!.GetValue<int>() == 0 &&
        multiWire["events"]![1]!["action"]!.GetValue<string>() == "set_multi_option" &&
        multiWire["events"]![2]!["payload"]!["targetOption"]!.GetValue<string>() == "B", "多选换项与目标项完整上传且丢确认不推进进度");
    CardQuizService.Stop(); loseReply = false; service = CardQuizService.For(config);
    await service.SyncAsync(false, lifetime.Token);
    var resentMulti = received.Last(n => n["session"]!["id"]!.GetValue<string>() == multiId);
    Check(JsonNode.DeepEquals(multiWire["session"], resentMulti["session"]) && JsonNode.DeepEquals(multiWire["events"], resentMulti["events"]) &&
        JsonNode.DeepEquals(multiWire["receipts"], resentMulti["receipts"]), "重启补传多选状态事件与每份历史手机回执原样一致");
    Check(MultiRound(service.Store.Read(multiId)!)["answers"]!["s1"]!["option"]!.GetValue<string>() == "" &&
        JsonNode.DeepEquals(MultiRound(service.Store.Read(multiId)!)["answers"]!["s1"]!["choices"], JsonNode.Parse("{\"A\":false,\"B\":false}")) &&
        service.Store.LoadCache("receipt-" + multiId)!["seq"]!.GetValue<int>() == 3, "全不选的完整确认与多选手机回执进度在重启后保留");
    Check(resentMulti["receipts"]![0]!["result"]!["state"]!["received"]!.GetValue<int>() == 0 &&
        resentMulti["receipts"]![1]!["result"]!["state"]!["activeOption"]!.GetValue<string>() == "B" &&
        resentMulti["receipts"]![2]!["result"]!["state"]!["received"]!.GetValue<int>() == 1 &&
        resentMulti["receipts"]!.AsArray().All(r => r!["result"]!["state"]!["choices"] is null && r["result"]!["state"]!["answers"] is null),
        "多选历史公开回执保留部分到完整计数且不注入个人选择");
    bootstrapStatus = 401; try { await service.BootstrapAsync(lifetime.Token); } catch (InvalidOperationException) { }
    Refuses(() => service.Commit(Advance(multi, "set_multi_option", content: new JsonObject { ["option"] = "A" })), "设备撤权仍拒绝多选换项动作");
    CardQuizService.Stop();
    bootstrapStatus = 503; await CheckArchivePolling();
    await CheckSyncWakeAndDispose();
    await CheckPublicationImages();
    Console.WriteLine($"{count} checks passed");
} catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
finally { CardQuizService.Stop(); lifetime.Cancel(); listener.Stop(); await serving; await Task.WhenAll(handlers); }

namespace ICeClass.Receiver {
    internal sealed class ReceiverConfig {
        public string Endpoint { get; set; } = ""; public string ClassId { get; set; } = ""; public string ClassName { get; set; } = ""; public string DeviceId { get; set; } = ""; public string DeviceToken { get; set; } = "";
        public long BindingVersion { get; set; }
        internal string VersionHeader => BindingVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        internal ReceiverConfig Snapshot() => (ReceiverConfig)MemberwiseClone();
        internal static ReceiverConfig ProtectedCopy(ReceiverConfig c) => new() { Endpoint = c.Endpoint, ClassId = c.ClassId, ClassName = c.ClassName, DeviceId = c.DeviceId, DeviceToken = "dpapi:synthetic-persistence-value" };
        internal static bool IsPreview(ReceiverConfig _) => true;
        internal static string NormalizeEndpoint(string value) => value.TrimEnd('/');
    }
}
