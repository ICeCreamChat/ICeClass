using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace ICeClass.Receiver;

internal sealed partial class CardQuizService
{
    private const int ReceiptBatchSize = 128;
    private readonly SemaphoreSlim _outbox = new(1, 1);
    private readonly Dictionary<Guid, JournalGate> _journalSync = new();
    private readonly object _receiptProgress = new();

    // Capture before queueing. A successful bootstrap after a revocation cannot
    // authorize an earlier upload to clear the review flag or advance either cursor.
    private long BeginSync()
    {
        lock (_authorization)
        {
            if (_revoked) throw new InvalidOperationException("设备绑定已失效，请重新绑定后同步。");
            return _authorizationVersion;
        }
    }

    private void CheckSync(long version, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_revoked || version != _authorizationVersion)
            throw new InvalidOperationException("设备授权已变化，本机记录已保留，请核对后重试。");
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
        var version = BeginSync();
        await _outbox.WaitAsync(token);
        try
        {
            foreach (var id in Store.PendingSessionIds(retry))
            {
                try { await SyncJournalAsync(id, retry, version, token); }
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
    private async Task<int> SyncJournalAsync(string id, bool retry, long version, CancellationToken token)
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
            try { return await SyncJournalCoreAsync(id, retry, version, token); }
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
    private async Task<int> SyncJournalCoreAsync(string id, bool retry, long version, CancellationToken token)
    {
        try
        {
            lock (_authorization) CheckSync(version, token);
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
                lock (_authorization) CheckSync(version, token);
                var candidates = new List<string>();
                var through = delivered;
                while (through < seq && candidates.Count < ReceiptBatchSize)
                {
                    var entry = entries[through++]!;
                    if (entry["sourceId"]?.GetValue<string>() != "board") candidates.Add(entry["id"]!.GetValue<string>());
                }
                var receipts = candidates.Count > 0
                    ? await LookupReceiptsAsync(id, item["receipts"]!.AsObject(), candidates, token) : new JsonArray();
                var upload = synced != seq || receipts.Count > 0;
                if (upload)
                {
                    lock (_authorization) CheckSync(version, token);
                    var events = new JsonArray(Enumerable.Range(synced, seq - synced).Select(index => entries[index]!.DeepClone()).ToArray());
                    var response = await SendAsync("device/sync", new JsonObject
                    {
                        ["session"] = session.DeepClone(), ["publicationId"] = item["publicationId"]?.DeepClone(),
                        ["events"] = events, ["fromSeq"] = synced + 1, ["receipts"] = receipts
                    }, token);
                    ValidateAcknowledgement(response, seq, receipts);
                }

                lock (_authorization)
                {
                    CheckSync(version, token);
                    if (upload)
                    {
                        Store.MarkSynced(id, seq);
                        synced = seq;
                        _lastError = null;
                    }
                    if (through > delivered) SaveReceiptProgress(id, through);
                }
                delivered = through;
            } while (delivered < seq);
            return seq;
        }
        catch (ApiFailure error) when (NeedsReview(error))
        {
            lock (_authorization)
            {
                token.ThrowIfCancellationRequested();
                if (version == _authorizationVersion && !_revoked)
                {
                    Store.MarkReview(id, error.Message);
                    _lastError = error.Message;
                }
            }
            throw;
        }
    }

    private static void ValidateAcknowledgement(JsonObject response, int seq, JsonArray receipts)
    {
        if (response["syncedSeq"] is not JsonValue value || !value.TryGetValue<int>(out var confirmed) || confirmed != seq)
            throw new InvalidDataException("同步回执不完整，记录已保留待核对。");
        if (receipts.Count == 0 && response["receiptIds"] is null) return;
        var expected = receipts.Select(r => r!["id"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        if (response["receiptIds"] is not JsonArray ids || ids.Count != receipts.Count ||
            ids.Any(id => id is not JsonValue item || !item.TryGetValue<string>(out var key) || !expected.Remove(key)))
            throw new InvalidDataException("手机回执尚未完整确认，原结果将继续补传。");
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
        try { return new JsonObject { ["syncedSeq"] = await SyncJournalAsync(id, true, BeginSync(), deadline.Token) }; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("本堂课同步超时。"); }
        catch (HttpRequestException)
        { throw new InvalidOperationException("暂时无法连接学校服务。"); }
    }
}
