using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ICeClass.Receiver;

/// <summary>Credentials stay native. The independent outbox keeps syncing when the classroom window is closed.</summary>
internal sealed class CardQuizService : IDisposable
{
    private static readonly object Registry = new();
    private static CardQuizService? _current;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly TimeSpan HandoffTimeout = TimeSpan.FromSeconds(10);
    private const int ImageConcurrency = 4, MaxImageBytes = 2 * 1024 * 1024, MaxPublicationImageBytes = 32 * 1024 * 1024;
    private const int ReceiptBatchSize = 128;
    private readonly ReceiverConfig _config;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _worker;
    private readonly object _lifecycle = new();
    private TaskCompletionSource? _callsDrained;
    private int _activeCalls;
    private bool _stopping;
    private readonly SemaphoreSlim _outbox = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Dictionary<Guid, JournalGate> _journalSync = new();
    private readonly object _receiptProgress = new();
    private readonly SemaphoreSlim _bootstrap = new(1, 1);
    private readonly SemaphoreSlim _imageDownloads = new(ImageConcurrency, ImageConcurrency);
    private readonly object _authorization = new();
    private long _authorizationVersion;
    private volatile bool _revoked;
    private DateTimeOffset _nextBootstrap;
    private volatile string? _lastError;
    internal CardQuizStore Store { get; }
    internal string ClassName => _config.ClassName;
    internal string DeviceId => _config.DeviceId;
    internal string ClassId => _config.ClassId;
    internal string Endpoint => _config.Endpoint;
    internal bool IsRevoked => _revoked;
    internal event Action<string>? AuthorizationRevoked;
    private CardQuizService(ReceiverConfig config)
    {
        _config = config.Snapshot();
        _config.Endpoint = ReceiverConfig.NormalizeEndpoint(config.Endpoint);
        Store = OpenStore(_config);
        _revoked = Store.LoadCache("context")?["revoked"]?.GetValue<bool>() == true;
        _worker = Task.Run(() => RunAsync(_lifetime.Token));
    }
    internal static CardQuizStore OpenStore(ReceiverConfig config)
    {
        var key = BindingKey(config);
        var root = ReceiverConfig.IsPreview(config) ? Path.Combine(AppContext.BaseDirectory, "CardQuizData", key) :
            Path.Combine(ReceiverPaths.DataRoot, "CardQuiz", key);
        return new CardQuizStore(root, config.ClassId, config.DeviceId);
    }

    internal static string BindingKey(ReceiverConfig config) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(ReceiverConfig.NormalizeEndpoint(config.Endpoint) + "\n" + config.DeviceId + "\n" + config.ClassId)))[..24];

    internal bool Matches(ReceiverConfig config) => _config.Endpoint == ReceiverConfig.NormalizeEndpoint(config.Endpoint) &&
        _config.DeviceId == config.DeviceId && _config.ClassId == config.ClassId && _config.DeviceToken == config.DeviceToken &&
        _config.BindingVersion == config.BindingVersion;
    internal static CardQuizService For(ReceiverConfig config)
    {
        lock (Registry)
        {
            if (_current is not null && _current.Matches(config))
            {
                _current._config.ClassName = config.ClassName;
                return _current;
            }
            _current?.Dispose(); return _current = new(config);
        }
    }
    internal static void Stop() { lock (Registry) { _current?.Dispose(); _current = null; } }

    private readonly struct ActiveCall(CardQuizService owner, CancellationTokenSource linked) : IDisposable
    {
        internal CancellationToken Token => linked.Token;
        public void Dispose()
        {
            linked.Dispose();
            lock (owner._lifecycle)
                if (--owner._activeCalls == 0) owner._callsDrained?.TrySetResult();
        }
    }
    private ActiveCall BeginCall(CancellationToken token)
    {
        lock (_lifecycle)
        {
            if (_stopping) throw new OperationCanceledException("纸卡同步服务已停止。");
            var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            _activeCalls++;
            return new(this, linked);
        }
    }
    public void Dispose()
    {
        Task calls;
        lock (_lifecycle)
        {
            if (_stopping) return;
            _stopping = true;
            calls = _activeCalls == 0 ? Task.CompletedTask : (_callsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        try { _lifetime.Cancel(); }
        finally { _ = DisposeWhenDrainedAsync(calls); }
    }
    private async Task DisposeWhenDrainedAsync(Task calls)
    {
        // Closing the host or changing bindings must not block the UI on a network request.
        try { await Task.WhenAll(_worker, calls).ConfigureAwait(false); }
        finally
        {
            _bootstrap.Dispose(); _outbox.Dispose(); _wake.Dispose(); _imageDownloads.Dispose(); _lifetime.Dispose();
        }
    }
    private void WakeSync()
    {
        lock (_lifecycle)
            if (!_stopping && _wake.CurrentCount == 0) _wake.Release();
    }
    private HttpRequestMessage Request(string path, JsonObject? body = null)
    {
        var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, _config.Endpoint.TrimEnd('/') + "/api/card-quiz/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.DeviceToken);
        request.Headers.Add("X-ICeClass-Device-Id", _config.DeviceId); request.Headers.Add("X-ICeClass-Class-Id", _config.ClassId);
        request.Headers.Add("X-ICeClass-Binding", _config.VersionHeader);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }
        return request;
    }
    private sealed class ApiFailure(string message, HttpStatusCode status) : Exception(message) { internal HttpStatusCode Status => status; }
    private async Task<JsonObject> SendAsync(string path, JsonObject? body, CancellationToken token)
    {
        using var request = Request(path, body); using var response = await Http.SendAsync(request, token);
        var text = await response.Content.ReadAsStringAsync(token);
        token.ThrowIfCancellationRequested();
        JsonObject? value = null;
        try { value = JsonNode.Parse(text)?.AsObject(); } catch (JsonException) { }
        if (!response.IsSuccessStatusCode)
        {
            var message = value?["error"]?.GetValue<string>() ?? "学校服务暂时不可用，请稍后重试。";
            if (response.StatusCode == HttpStatusCode.Unauthorized || path == "device/bootstrap" && response.StatusCode == HttpStatusCode.Forbidden) Revoke(message);
            else if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                // A paired teacher or one resource can lose access while this device remains valid.
                try { await RefreshContextAsync(token); }
                catch (Exception error) when (error is not OutOfMemoryException && !token.IsCancellationRequested) { }
            }
            throw new ApiFailure(message, response.StatusCode);
        }
        return value ?? throw new InvalidDataException("学校服务返回了无法读取的数据。");
    }
    private void Revoke(string message)
    {
        try
        {
            lock (_authorization)
            {
                _revoked = true; _authorizationVersion++; _lastError = message;
                var context = Store.LoadCache("context") ?? new JsonObject { ["classId"] = _config.ClassId };
                context["revoked"] = true; Store.SaveCache("context", context);
                foreach (var journal in Store.LoadStatus()["journals"]!.AsArray().OfType<JsonObject>())
                    if (journal["syncedSeq"]!.GetValue<int>() < journal["session"]!["seq"]!.GetValue<int>()) Store.MarkReview(journal["session"]!["id"]!.GetValue<string>(), message);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { _lastError = message + " 撤权状态未能保存，请保留本机记录并核对：" + error.Message; }
        finally { AuthorizationRevoked?.Invoke(_lastError ?? message); }
    }
    private void RequirePublication(string id, JsonObject? context = null)
    {
        context ??= Store.LoadCache("context");
        if (_revoked || context?["revoked"]?.GetValue<bool>() == true) throw new InvalidOperationException("设备绑定已失效，请重新绑定后使用。");
        if (context?["publications"] is not JsonArray published || !published.Any(p => p?["id"]?.GetValue<string>() == id))
            throw new InvalidOperationException("该题单未发布到本班或已被撤回。");
    }
    internal JsonObject Commit(JsonObject journal)
    {
        lock (_authorization)
        {
            lock (_lifecycle)
                if (_stopping) throw new OperationCanceledException("纸卡同步服务已停止。");
            var saved = Store.Commit(journal, AuthorizeCommit);
            WakeSync();
            return saved;
        }
    }
    private void AuthorizeCommit(JsonObject journal, JsonObject? previous)
    {
        if (previous is null)
        {
            if (_revoked || Store.LoadCache("context") is not JsonObject context || context["revoked"]?.GetValue<bool>() == true)
                throw new InvalidOperationException("本班授权尚未就绪或已失效，请联网刷新名单。");
            if (journal["publicationId"]?.GetValue<string>() is string publicationId) RequirePublication(publicationId, context);
            return;
        }
        if (!JsonNode.DeepEquals(previous["publicationId"], journal["publicationId"])) throw new InvalidDataException("课堂的原题单不能替换。");
        var session = journal["session"]!.AsObject();
        if (_revoked && session["seq"]!.GetValue<int>() != previous["session"]!["seq"]!.GetValue<int>())
            ValidateRevokedClose(previous["session"]!.AsObject(), session, journal["events"]!.AsArray().Last()!.AsObject());
    }
    private static void ValidateRevokedClose(JsonObject previous, JsonObject incoming, JsonObject entry)
    {
        var action = entry["action"]?.GetValue<string>();
        if (action is not ("recover" or "end_round" or "end_session")) throw new InvalidOperationException("设备授权已撤销，已停止采集；本机记录保留待核对。");
        var expected = previous.DeepClone().AsObject(); expected["seq"] = previous["seq"]!.GetValue<int>() + 1;
        expected["generation"] = previous["generation"]!.GetValue<int>() + 1;
        var question = expected["questions"]!.AsArray().FirstOrDefault(q => JsonNode.DeepEquals(q?["id"], expected["currentQuestionId"]));
        var round = question?["rounds"]?.AsArray().FirstOrDefault(r => JsonNode.DeepEquals(r?["id"], expected["currentRoundId"]));
        if (round is not null && round["status"]?.GetValue<string>() != "closed")
        {
            round["status"] = action == "recover" ? "paused" : "closed";
            if (action == "recover") round["generation"] = expected["generation"]!.DeepClone(); else round["endedAt"] = entry["at"]!.DeepClone();
        }
        if (action == "end_session") expected["endedAt"] = entry["at"]!.DeepClone();
        if (!JsonNode.DeepEquals(expected, incoming)) throw new InvalidOperationException("授权失效后仅可暂停或封存原记录，不能继续采集或修改题目。");
    }
    internal JsonObject Load(string? sessionId = null) => WithContext(Store.Load(sessionId));
    internal JsonObject Status(string? sessionId = null) => WithContext(Store.LoadStatus(sessionId));
    private JsonObject WithContext(JsonObject data)
    {
        var context = Store.LoadCache("context");
        if (_revoked) { context ??= new JsonObject { ["classId"] = _config.ClassId }; context["revoked"] = true; }
        if (context is not null)
        {
            context["deviceId"] = _config.DeviceId;
            if (context["publications"] is JsonArray publications)
                foreach (var publication in publications.OfType<JsonObject>())
                    publication["cached"] = publication["id"]?.GetValue<string>() is { } id &&
                        Guid.TryParseExact(id, "D", out _) && Store.HasCache("publication-" + id);
        }
        data["context"] = context; data["classId"] = _config.ClassId; data["deviceId"] = _config.DeviceId;
        data["className"] = _config.ClassName; data["endpoint"] = _config.Endpoint; data["error"] = _lastError;
        return data;
    }
    internal async Task<JsonObject> BootstrapAsync(CancellationToken token)
    {
        using var call = BeginCall(token);
        await RefreshContextAsync(call.Token);
        call.Token.ThrowIfCancellationRequested();
        return Load();
    }
    private async Task RefreshContextAsync(CancellationToken token)
    {
        await _bootstrap.WaitAsync(token);
        try { await BootstrapCoreAsync(token); }
        finally { _bootstrap.Release(); }
    }
    private async Task BootstrapCoreAsync(CancellationToken token)
    {
        long authorizationVersion; lock (_authorization) authorizationVersion = _authorizationVersion;
        try
        {
            var context = await SendAsync("device/bootstrap", null, token);
            if (context["classId"]?.GetValue<string>() != _config.ClassId) throw new InvalidDataException("学校返回了不属于本设备的班级。");
            context["deviceId"] = _config.DeviceId; context["revoked"] = false;
            lock (_authorization)
            {
                token.ThrowIfCancellationRequested();
                if (authorizationVersion == _authorizationVersion) { Store.SaveCache("context", context); _revoked = false; _lastError = null; }
            }
        }
        catch (ApiFailure error) when (error.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException(error.Message);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is (HttpRequestException or TaskCanceledException))
        {
            _lastError = "暂时无法连接学校服务；已缓存的名单和题单可离线使用。";
            if (Store.LoadCache("context") is null) throw new InvalidOperationException(_lastError);
        }
    }
    internal async Task<JsonObject> PublicationAsync(string id, CancellationToken token, string? sessionId = null)
    {
        using var call = BeginCall(token);
        token = call.Token;
        token.ThrowIfCancellationRequested();
        if (!Guid.TryParseExact(id, "D", out _)) throw new InvalidDataException("题单编号无效。");
        var cached = Store.LoadCache("publication-" + id);
        // A withdrawal affects future starts. An already-created local classroom keeps its snapshot.
        if (cached is not null && sessionId is not null && Store.Read(sessionId)?["publicationId"]?.GetValue<string>() == id) return cached;
        lock (_authorization) RequirePublication(id);
        if (cached is not null) return cached;
        var publication = await SendAsync("device/publications/" + id, null, token);
        var imageIds = (publication["questions"]?.AsArray().OfType<JsonObject>() ?? [])
            .Select(q => q["imageId"]?.GetValue<string>()).OfType<string>().Where(id => id.Length != 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (imageIds.Any(imageId => !Guid.TryParseExact(imageId, "D", out _))) throw new InvalidDataException("题目图片标识无效。");
        var downloads = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var bytes = 0;
        await Parallel.ForEachAsync(imageIds, new ParallelOptions { MaxDegreeOfParallelism = ImageConcurrency, CancellationToken = token },
            async (imageId, cancellation) =>
            {
                var (mime, content) = await DownloadImageAsync(imageId, cancellation);
                if (Interlocked.Add(ref bytes, content.Count) > MaxPublicationImageBytes) throw ImageSizeError();
                downloads[imageId] = "data:" + mime + ";base64," + Convert.ToBase64String(content.Array!, content.Offset, content.Count);
            });
        var images = new JsonObject();
        foreach (var imageId in imageIds) images[imageId] = downloads[imageId];
        cached = new JsonObject { ["publication"] = publication, ["images"] = images };
        lock (_authorization)
        {
            token.ThrowIfCancellationRequested();
            RequirePublication(id);
            Store.SaveCache("publication-" + id, cached);
        }
        return cached;
    }
    private static InvalidDataException ImageSizeError() => new("题单图片缓存过大，请在教师工作台拆分题单。");
    private async Task<(string Mime, ArraySegment<byte> Content)> DownloadImageAsync(string id, CancellationToken token)
    {
        await _imageDownloads.WaitAsync(token);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(Http.Timeout);
            using var request = Request("images/" + id);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            token.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized) Revoke("设备授权已失效，已停止采集。");
                else if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    try { await RefreshContextAsync(token); }
                    catch (Exception error) when (error is not OutOfMemoryException && !token.IsCancellationRequested) { }
                }
                throw new InvalidOperationException("题目图片下载失败，尚不能离线使用，请联网重试。");
            }
            var mime = response.Content.Headers.ContentType?.MediaType;
            if (mime is not ("image/png" or "image/jpeg" or "image/webp")) throw new InvalidDataException("题目图片类型无效。");
            var length = response.Content.Headers.ContentLength ?? 0;
            if (length > MaxImageBytes) throw ImageSizeError();
            using var content = new MemoryStream((int)length);
            using var source = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(), deadline.Token)) != 0)
                {
                    if (content.Length + read > MaxImageBytes) throw ImageSizeError();
                    content.Write(buffer, 0, read);
                }
                return (mime, new ArraySegment<byte>(content.GetBuffer(), 0, (int)content.Length));
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        finally { _imageDownloads.Release(); }
    }
    private string ReceiptClassName(string id)
    {
        lock (_receiptProgress)
        {
            var progress = Store.LoadCache("receipt-" + id) ?? new JsonObject { ["seq"] = 0 };
            if (progress["className"] is null)
            {
                progress["className"] = _config.ClassName;
                Store.SaveCache("receipt-" + id, progress);
            }
            return progress["className"]!.GetValue<string>();
        }
    }
    private void SaveReceiptProgress(string id, int through)
    {
        lock (_receiptProgress)
        {
            var progress = Store.LoadCache("receipt-" + id) ?? new JsonObject();
            progress["seq"] = through;
            Store.SaveCache("receipt-" + id, progress);
        }
    }
    internal async Task<JsonObject> SyncAsync(bool retry, CancellationToken token)
    {
        await SyncPendingAsync(retry, token);
        return Status();
    }
    internal async Task SyncPendingAsync(bool retry, CancellationToken token)
    {
        using var call = BeginCall(token);
        await SyncPendingCoreAsync(retry, call.Token);
    }
    private async Task SyncPendingCoreAsync(bool retry, CancellationToken token)
    {
        await _outbox.WaitAsync(token);
        try
        {
            foreach (var id in Store.PendingSessionIds(retry))
            {
                try { await SyncJournalAsync(id, retry, token); }
                catch (ApiFailure error) when (NeedsReview(error)) { /* Keep syncing other lessons. */ }
            }
        }
        finally { _outbox.Release(); }
    }
    private static bool NeedsReview(ApiFailure error) =>
        (int)error.Status is >= 400 and < 500 && error.Status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);

    private sealed class JournalGate
    {
        internal readonly SemaphoreSlim Semaphore = new(1, 1);
        internal int Users;
    }
    private async Task<int> SyncJournalAsync(string id, bool retry, CancellationToken token)
    {
        if (!Guid.TryParseExact(id, "D", out var key)) throw new InvalidDataException("课堂编号无效。");
        JournalGate gate;
        lock (_journalSync)
        {
            if (!_journalSync.TryGetValue(key, out gate!)) _journalSync.Add(key, gate = new());
            gate.Users++;
        }
        try
        {
            await gate.Semaphore.WaitAsync(token);
            try { return await SyncJournalCoreAsync(id, retry, token); }
            finally { gate.Semaphore.Release(); }
        }
        finally
        {
            lock (_journalSync)
            {
                if (--gate.Users == 0)
                {
                    _journalSync.Remove(key);
                    gate.Semaphore.Dispose();
                }
            }
        }
    }
    private async Task<int> SyncJournalCoreAsync(string id, bool retry, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var item = Store.ReadJournal(id);
            var session = item["session"]!.AsObject();
            var seq = session["seq"]!.GetValue<int>(); var synced = item["syncedSeq"]?.GetValue<int>() ?? 0;
            if (!retry && !string.IsNullOrEmpty(item["reviewError"]?.GetValue<string>())) return synced;
            var delivered = Store.LoadCache("receipt-" + id)?["seq"]?.GetValue<int>() ?? 0;
            if (delivered < 0 || delivered > seq) throw new InvalidDataException("本机回执进度异常，原记录已保留待核对。");
            var entries = item["events"]!.AsArray();
            // Keep using this confirmed snapshot. Edits made during an upload belong to the next pass.
            do
            {
                token.ThrowIfCancellationRequested();
                var candidates = new List<string>();
                var through = delivered;
                while (through < seq && candidates.Count < ReceiptBatchSize)
                {
                    var entry = entries[through++]!;
                    if (entry["sourceId"]?.GetValue<string>() != "board") candidates.Add(entry["id"]!.GetValue<string>());
                }
                var receipts = candidates.Count > 0
                    ? await LookupReceiptsAsync(id, item["receipts"]!.AsObject(), candidates, token) : new JsonArray();
                if (synced != seq || receipts.Count > 0)
                {
                    var events = new JsonArray(Enumerable.Range(synced, seq - synced).Select(index => entries[index]!.DeepClone()).ToArray());
                    var response = await SendAsync("device/sync", new JsonObject
                    {
                        ["session"] = session.DeepClone(), ["publicationId"] = item["publicationId"]?.DeepClone(),
                        ["events"] = events, ["fromSeq"] = synced + 1, ["receipts"] = receipts
                    }, token);
                    if (response["syncedSeq"]?.GetValue<int>() != seq) throw new InvalidDataException("同步回执不完整，记录已保留待核对。");
                    if (receipts.Count > 0 && (response["receiptIds"] is not JsonArray ids ||
                        !ids.Select(n => n!.GetValue<string>()).Order().SequenceEqual(receipts.Select(n => n!["id"]!.GetValue<string>()).Order())))
                        throw new InvalidDataException("手机回执尚未完整确认，原结果将继续补传。");
                    token.ThrowIfCancellationRequested();
                    Store.MarkSynced(id, seq);
                    synced = seq;
                    _lastError = null;
                }
                token.ThrowIfCancellationRequested();
                if (through > delivered) SaveReceiptProgress(id, through);
                delivered = through;
            } while (delivered < seq);
            return seq;
        }
        catch (ApiFailure error) when (NeedsReview(error))
        {
            token.ThrowIfCancellationRequested();
            Store.MarkReview(id, error.Message); _lastError = error.Message;
            throw;
        }
    }
    private async Task<JsonArray> LookupReceiptsAsync(string id, JsonObject originals, List<string> candidates, CancellationToken token)
    {
        // Only actual phone submissions need an original receipt, including in old journals.
        var lookup = await SendAsync("device/receipt-ids", new JsonObject
        {
            ["sessionId"] = id, ["ids"] = new JsonArray(candidates.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray())
        }, token);
        if (lookup["commandIds"] is not JsonArray commandIds) throw new InvalidDataException("手机请求来源尚未核实，原记录将继续保留。");
        var registeredIds = commandIds.Select(n => n!.GetValue<string>()).ToArray();
        var wanted = candidates.ToHashSet(StringComparer.Ordinal);
        if (registeredIds.Any(value => !wanted.Remove(value)))
            throw new InvalidDataException("手机请求来源回执不匹配，原记录将继续保留。");
        var receipts = new JsonArray();
        if (registeredIds.Length == 0) return receipts;
        token.ThrowIfCancellationRequested();
        var receiptClassName = ReceiptClassName(id);
        foreach (var requestId in registeredIds)
        {
            var original = originals[requestId]!.AsObject();
            var result = original["result"]!.DeepClone().AsObject();
            result["state"]!["className"] = receiptClassName;
            var receipt = new JsonObject { ["id"] = requestId, ["fingerprint"] = original["fingerprint"]!.DeepClone(), ["result"] = result };
            if (Encoding.UTF8.GetByteCount(receipt.ToJsonString()) > 16 * 1024) throw new InvalidDataException("手机原回执超过传输上限，已保留原记录，请核对后重试。");
            receipts.Add(receipt);
        }
        return receipts;
    }
    internal async Task<JsonObject> SyncSessionAsync(string id, CancellationToken token)
    {
        using var call = BeginCall(token);
        token = call.Token;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HandoffTimeout);
        try { return new JsonObject { ["syncedSeq"] = await SyncJournalAsync(id, true, deadline.Token) }; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("本堂课同步超时。"); }
        catch (HttpRequestException)
        { throw new InvalidOperationException("暂时无法连接学校服务。"); }
    }
    internal async Task<JsonObject> RelayAsync(JsonObject body, CancellationToken token)
    {
        using var call = BeginCall(token);
        token = call.Token;
        token.ThrowIfCancellationRequested();
        var outbound = body.DeepClone().AsObject();
        if (outbound["receipts"] is JsonArray receipts && receipts.OfType<JsonObject>().Any(r => r["result"] is JsonObject))
        {
            var id = outbound["sessionId"]?.GetValue<string>();
            if (!Guid.TryParseExact(id, "D", out _)) throw new InvalidDataException("成功回执的课堂编号无效。");
            var className = ReceiptClassName(id);
            foreach (var receipt in receipts.OfType<JsonObject>().Where(r => r["result"] is JsonObject))
            {
                if (receipt["result"]!["state"] is not JsonObject state || state["sessionId"]?.GetValue<string>() != id)
                    throw new InvalidDataException("成功回执的课堂状态不匹配。");
                state["className"] = className;
            }
        }
        return await SendAsync("device/relay", outbound, token);
    }
    internal async Task<JsonObject> PairAsync(string sessionId, CancellationToken token)
    {
        using var call = BeginCall(token);
        token = call.Token;
        token.ThrowIfCancellationRequested();
        var journal = Store.Read(sessionId) ?? throw new InvalidDataException("请先在本机建立课堂。");
        var session = journal["session"]!;
        if (session["endedAt"] is not null) throw new InvalidOperationException("课堂已经结束。");
        var synced = journal["syncedSeq"]!.GetValue<int>();
        var body = new JsonObject { ["sessionId"] = sessionId, ["quickScan"] = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HandoffTimeout);
        try
        {
            // A just-saved return to the board must reach the school before issuing a new phone code.
            if (session["source"]?.GetValue<string>() == "board" && journal["events"]!.AsArray().OfType<JsonObject>()
                .Any(e => e["seq"]!.GetValue<int>() > synced && e["action"]!.GetValue<string>() == "set_source"))
                await SyncJournalAsync(sessionId, true, deadline.Token);
            JsonObject pair;
            try { pair = await SendAsync("device/pair", body, deadline.Token); }
            catch (ApiFailure error) when (error.Status == HttpStatusCode.NotFound && synced == 0 && session["seq"]!.GetValue<int>() > 0)
            {
                await SyncJournalAsync(sessionId, true, deadline.Token);
                pair = await SendAsync("device/pair", body, deadline.Token);
            }
            // The binding has the public origin, including HTTPS behind the school's reverse proxy.
            var link = new Uri(pair["url"]!.GetValue<string>(), UriKind.Absolute);
            pair["url"] = _config.Endpoint + link.PathAndQuery + link.Fragment;
            return pair;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("获取二维码超时。"); }
        catch (HttpRequestException)
        { throw new InvalidOperationException("暂时无法连接学校服务。"); }
    }
    internal async Task<JsonObject> CancelPairAsync(string sessionId, string pairId, CancellationToken token)
    {
        using var call = BeginCall(token);
        return await SendAsync("device/pair/cancel", new JsonObject { ["sessionId"] = sessionId, ["pairId"] = pairId }, call.Token);
    }
    private async Task RunAsync(CancellationToken token)
    {
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                _wake.Wait(0);
                if (DateTimeOffset.UtcNow >= _nextBootstrap)
                { _nextBootstrap = DateTimeOffset.UtcNow.AddMinutes(1); await RefreshContextAsync(token); }
                await SyncPendingCoreAsync(false, token); failures = 0;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception error) when (error is not OutOfMemoryException)
            { _lastError = error is ApiFailure or InvalidOperationException ? error.Message : "暂未完成同步，本机记录已保留。"; failures = Math.Min(failures + 1, 4); }
            try
            {
                // A burst of local saves can wake an idle worker once. Backoff still applies during an outage.
                if (failures == 0) await _wake.WaitAsync(TimeSpan.FromSeconds(5), token);
                else await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * (1 << failures))), token);
            }
            catch (OperationCanceledException) { break; }
        }
    }
}
