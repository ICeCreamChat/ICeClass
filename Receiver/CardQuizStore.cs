using System.Text.Json;
using System.Text.Json.Nodes;

namespace ICeClass.Receiver;

/// <summary>One durable journal per classroom session. Sync metadata never rewrites a confirmed event.</summary>
internal sealed class CardQuizStore
{
    private readonly string _root, _classId, _deviceId;
    private readonly object _gate = new();
    private readonly Dictionary<string, StatusEntry> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (FileStamp Stamp, int Seq)> _receiptProgress = new(StringComparer.OrdinalIgnoreCase);
    private (string Path, FileStamp Stamp, JsonObject Value)? _activeJournal;

    private readonly record struct FileStamp(long Length, DateTime LastWrite)
    {
        internal static FileStamp Of(FileInfo file) => new(file.Length, file.LastWriteTimeUtc);
    }

    // Keep just the fields used by the status line and the list of recoverable lessons.
    private sealed record JournalStatus(string Id, int Seq, int SyncedSeq, string? ReviewError,
        string? SubjectId, long? StartedAt, long? EndedAt)
    {
        internal static JournalStatus Of(JsonObject journal)
        {
            var session = journal["session"]!;
            var seq = session["seq"]!.GetValue<int>();
            var synced = journal["syncedSeq"]?.GetValue<int>() ?? 0;
            if (synced < 0 || synced > seq) throw new InvalidDataException("本机同步进度异常，原记录已保留待核对。");
            return new(session["id"]!.GetValue<string>(), seq, synced, journal["reviewError"]?.GetValue<string>(),
                session["subjectId"]?.GetValue<string>(), session["startedAt"]?.Deserialize<long>(), session["endedAt"]?.Deserialize<long>());
        }

        internal JsonObject ToJson() => new() {
            ["session"] = new JsonObject { ["id"] = Id, ["seq"] = Seq, ["subjectId"] = SubjectId,
                ["startedAt"] = StartedAt, ["endedAt"] = EndedAt },
            ["syncedSeq"] = SyncedSeq, ["reviewError"] = ReviewError
        };
    }
    private sealed record StatusEntry(FileStamp Stamp, string SyncPath, FileStamp? SyncStamp, JournalStatus Inline, JournalStatus Current);

    internal CardQuizStore(string root, string classId, string deviceId)
    {
        _root = Path.GetFullPath(root); _classId = classId; _deviceId = deviceId;
        Directory.CreateDirectory(Path.Combine(_root, "sessions"));
    }
    private string SessionPath(string id)
    {
        if (!Guid.TryParseExact(id, "D", out _)) throw new InvalidDataException("课堂编号无效。");
        return Path.Combine(_root, "sessions", id + ".json");
    }
    internal JsonObject? Read(string id)
    {
        lock (_gate)
        {
            var file = new FileInfo(SessionPath(id));
            return file.Exists ? ReadSnapshot(file) : null;
        }
    }
    private JsonObject ReadValidated(FileInfo file, FileStamp stamp)
    {
        if (_activeJournal is { } active && active.Stamp == stamp &&
            string.Equals(active.Path, file.FullName, StringComparison.OrdinalIgnoreCase)) return active.Value;
        var journal = JsonNode.Parse(File.ReadAllText(file.FullName)) as JsonObject ?? throw new InvalidDataException("课堂记录格式无效。");
        Validate(journal);
        var id = journal["session"]!["id"]!.GetValue<string>();
        if (!string.Equals(file.Name, id + ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("课堂编号与本机记录不匹配。");
        return journal;
    }
    private JsonObject ReadSnapshot(FileInfo file)
    {
        var stamp = FileStamp.Of(file);
        var journal = ReadValidated(file, stamp);
        var status = Status(file, stamp, journal).Current;
        // Only the store may hold on to the validated journal between calls.
        if (ReferenceEquals(journal, _activeJournal?.Value)) journal = journal.DeepClone().AsObject();
        return WithProgress(journal, status);
    }
    private static JsonObject WithProgress(JsonObject journal, JournalStatus status)
    {
        journal["syncedSeq"] = status.SyncedSeq;
        journal["reviewError"] = status.ReviewError;
        return journal;
    }
    internal JsonObject ReadJournal(string id)
    {
        lock (_gate)
        {
            try { return ReadSnapshot(new FileInfo(SessionPath(id))); }
            catch (FileNotFoundException) { throw new InvalidDataException("本机课堂不存在。"); }
        }
    }
    private StatusEntry Status(FileInfo file, FileStamp stamp, JsonObject? journal = null, IReadOnlyDictionary<string, FileInfo>? syncFiles = null)
    {
        _statuses.TryGetValue(file.FullName, out var cached);
        var current = cached;
        if (current is null || current.Stamp != stamp)
        {
            var inline = JournalStatus.Of(journal ?? ReadValidated(file, stamp));
            current = new(stamp, CachePath("sync-" + inline.Id), null, inline, inline);
        }
        var syncFile = FindFile(current.SyncPath, syncFiles);
        FileStamp? syncStamp = syncFile is null ? null : FileStamp.Of(syncFile);
        if (current.SyncStamp != syncStamp)
        {
            var status = current.Inline;
            if (syncStamp is not null)
            {
                var progress = ReadCache(current.SyncPath) ?? throw new InvalidDataException("本机同步进度无法读取。");
                var through = progress["syncedSeq"]?.GetValue<int>();
                if (through is null || through < 0 || through > status.Seq)
                    throw new InvalidDataException("本机同步进度异常，原记录已保留待核对。");
                status = status with { SyncedSeq = through.Value, ReviewError = progress["reviewError"]?.GetValue<string>() };
            }
            current = current with { SyncStamp = syncStamp, Current = status };
        }
        if (!ReferenceEquals(cached, current)) _statuses[file.FullName] = current;
        return current;
    }
    private static FileInfo? FindFile(string path, IReadOnlyDictionary<string, FileInfo>? files)
    {
        if (files is not null) return files.GetValueOrDefault(path);
        var file = new FileInfo(path);
        return file.Exists ? file : null;
    }
    private IEnumerable<T> ReadSessions<T>(Func<FileInfo, T> read, JsonArray? errors = null)
    {
        foreach (var file in new DirectoryInfo(Path.Combine(_root, "sessions")).EnumerateFiles("*.json"))
        {
            T value;
            try { value = read(file); }
            catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException
                or IOException or UnauthorizedAccessException or FormatException or OverflowException)
            {
                errors?.Add($"课堂 {Path.GetFileNameWithoutExtension(file.Name)} 的本机记录无法读取，原文件已保留，请核对。");
                continue;
            }
            yield return value;
        }
    }
    internal JsonObject Load(string? sessionId = null)
    {
        lock (_gate)
        {
            var errors = new JsonArray();
            var journals = sessionId is null ? new JsonArray(ReadSessions(ReadSnapshot, errors).ToArray()) : new JsonArray(ReadJournal(sessionId));
            return new JsonObject { ["journals"] = journals, ["errors"] = errors };
        }
    }
    internal JsonObject LoadStatus(string? currentId = null)
    {
        lock (_gate)
        {
            var errors = new JsonArray();
            var journals = ReadStatuses(errors).Where(s => currentId is null ||
                string.Equals(s.Id, currentId, StringComparison.OrdinalIgnoreCase) ||
                s.EndedAt is null || s.SyncedSeq < s.Seq || !string.IsNullOrEmpty(s.ReviewError));
            return new JsonObject { ["journals"] = new JsonArray(journals.Select(s => s.ToJson()).ToArray()), ["errors"] = errors };
        }
    }
    internal string[] PendingSessionIds(bool retry)
    {
        lock (_gate)
        {
            var receipts = CacheFiles("receipt-*.json");
            return ReadStatuses().Where(s => (retry || string.IsNullOrEmpty(s.ReviewError)) &&
                (s.SyncedSeq != s.Seq || ReceiptSequence(s.Id, receipts) != s.Seq)).Select(s => s.Id).ToArray();
        }
    }
    private IEnumerable<JournalStatus> ReadStatuses(JsonArray? errors = null)
    {
        var syncFiles = CacheFiles("sync-*.json");
        return ReadSessions(file => Status(file, FileStamp.Of(file), syncFiles: syncFiles).Current, errors);
    }
    private IReadOnlyDictionary<string, FileInfo>? CacheFiles(string pattern)
    {
        var directory = new DirectoryInfo(Path.Combine(_root, "cache"));
        try
        {
            return directory.Exists
                ? directory.EnumerateFiles(pattern).ToDictionary(file => file.FullName, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return null; } // Fall back to checking individual files if the listing is temporarily unavailable.
    }
    private int? ReceiptSequence(string id, IReadOnlyDictionary<string, FileInfo>? receipts)
    {
        var file = FindFile(CachePath("receipt-" + id), receipts);
        if (file is null) return 0; // Legacy journals may have events on the server but no receipt checkpoint.
        try
        {
            var stamp = FileStamp.Of(file);
            if (_receiptProgress.TryGetValue(file.FullName, out var cached) && cached.Stamp == stamp) return cached.Seq;
            var seq = ReadCache(file.FullName)?["seq"]?.GetValue<int>() ?? 0;
            _receiptProgress[file.FullName] = (stamp, seq);
            return seq;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or InvalidDataException or IOException
            or UnauthorizedAccessException or FormatException or OverflowException)
        { return null; } // Let the sync attempt report the unreadable checkpoint and retry it.
    }
    private void Validate(JsonObject journal)
    {
        ValidateHeader(journal);
        ValidateEvents(journal, 0);
    }
    private void ValidateHeader(JsonObject journal)
    {
        try
        {
            if (journal["session"] is not JsonObject session || session["classId"]?.GetValue<string>() != _classId ||
                session["deviceId"]?.GetValue<string>() != _deviceId || session["schema"]?.GetValue<int>() != 1 ||
                session["seq"]?.GetValue<int>() is not int seq || seq < 0 || seq > 100_000 ||
                journal["events"] is not JsonArray events || events.Count != seq || journal["receipts"] is not JsonObject receipts || receipts.Count != seq)
                throw new InvalidDataException("课堂归属、序号、事件或请求回执不完整。");
            var sessionId = session["id"]?.GetValue<string>() ?? ""; _ = SessionPath(sessionId);
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException or ArgumentException)
        { throw new InvalidDataException("课堂记录或请求回执格式无效，原文件已保留，请核对。", error); }
    }
    private static void ValidateEvents(JsonObject journal, int start)
    {
        var sessionId = journal["session"]!["id"]!.GetValue<string>();
        var events = journal["events"]!.AsArray();
        var receipts = journal["receipts"]!.AsObject();
        HashSet<string>? ids = start == 0 ? new(StringComparer.Ordinal) : null;
        try
        {
            for (var i = start; i < events.Count; i++)
            {
                if (events[i] is not JsonObject e || e["seq"]?.GetValue<int>() != i + 1 ||
                    e["id"]?.GetValue<string>() is not string id || !Guid.TryParseExact(id, "D", out _) || ids?.Add(id) == false)
                    throw new InvalidDataException("课堂确认事件缺序或编号重复。");
                if (e["action"]?.GetValue<string>() is not string action || action is not
                    ("add_question" or "start_round" or "answer" or "end_round" or "resume_round" or "recover" or "set_source" or "set_multi_option" or "edit_question" or "reveal" or "set_exempt" or "end_session") ||
                    e["payload"] is not JsonObject || e["at"]?.GetValueKind() != JsonValueKind.Number || e["at"]!.Deserialize<long>() < 0 ||
                    e["generation"]?.GetValue<int>() is not int generation || generation < 1 ||
                    string.IsNullOrEmpty(e["sourceId"]?.GetValue<string>()) ||
                    receipts[id] is not JsonObject receipt || receipt["fingerprint"]?.GetValue<string>() is not string fingerprint ||
                    JsonNode.Parse(fingerprint) is not JsonObject command ||
                    command["id"]?.GetValue<string>() != id || command["sessionId"]?.GetValue<string>() != sessionId || command["action"]?.GetValue<string>() != action ||
                    !JsonNode.DeepEquals(command["payload"] ?? new JsonObject(), e["payload"]) ||
                    !JsonNode.DeepEquals(command["generation"], e["generation"]) || !JsonNode.DeepEquals(command["sourceId"], e["sourceId"]) ||
                    !JsonNode.DeepEquals(command["questionId"], e["questionId"]) || !JsonNode.DeepEquals(command["roundId"], e["roundId"]) ||
                    receipt["result"] is not JsonObject result || result["seq"]?.GetValue<int>() != i + 1 || result["status"]?.GetValue<string>() != "confirmed" ||
                    result["state"] is not JsonObject state || state["sessionId"]?.GetValue<string>() != sessionId || state["seq"]?.GetValue<int>() != i + 1)
                    throw new InvalidDataException("课堂事件与请求指纹、确认回执或序号不一致。");
                if (e["questionId"] is { } question && !Guid.TryParseExact(question.GetValue<string>(), "D", out _) ||
                    e["roundId"] is { } round && !Guid.TryParseExact(round.GetValue<string>(), "D", out _))
                    throw new InvalidDataException("课堂事件的题目或轮次编号无效。");
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException)
        { throw new InvalidDataException("课堂记录或请求回执格式无效，原文件已保留，请核对。", error); }
    }
    // The native authorization callback uses the same validated previous journal and must only read it.
    internal JsonObject Commit(JsonObject input, Action<JsonObject, JsonObject?>? authorize = null)
    {
        lock (_gate)
        {
            var journal = input.DeepClone().AsObject();
            ValidateHeader(journal);
            var s = journal["session"]!; var id = s["id"]!.GetValue<string>(); var seq = s["seq"]!.GetValue<int>();
            var file = new FileInfo(SessionPath(id));
            StatusEntry? status = null;
            JsonObject? previous = null;
            if (file.Exists)
            {
                var stamp = FileStamp.Of(file);
                previous = ReadValidated(file, stamp);
                status = Status(file, stamp, previous);
            }
            authorize?.Invoke(journal, previous);
            if (previous is null)
            {
                if (seq != 0 && (seq != 1 || !StartsWithQuestion(s, journal["events"]![0]!)))
                    throw new InvalidDataException("课堂首次保存须包含初始状态或完整的第一题。");
                ValidateEvents(journal, 0);
                journal["syncedSeq"] = 0; journal["reviewError"] = null;
            }
            else
            {
                var oldSeq = status!.Current.Seq;
                if (seq == oldSeq)
                {
                    if (!JsonNode.DeepEquals(previous["session"], s) || !JsonNode.DeepEquals(previous["events"], journal["events"]) ||
                        !JsonNode.DeepEquals(previous["receipts"], journal["receipts"]))
                        throw new InvalidDataException("同一确认序号的内容不同，原记录已保留。");
                    return WithProgress(previous.DeepClone().AsObject(), status.Current);
                }
                if (seq != oldSeq + 1 || previous["session"]!["endedAt"] is not null)
                    throw new InvalidDataException("课堂已结束或确认序号不连续，请重新打开核对。");
                for (var i = 0; i < oldSeq; i++)
                    if (!JsonNode.DeepEquals(previous["events"]![i], journal["events"]![i]))
                        throw new InvalidDataException("已确认事件不能改写。");
                foreach (var receipt in previous["receipts"]!.AsObject())
                    if (!JsonNode.DeepEquals(receipt.Value, journal["receipts"]![receipt.Key]))
                        throw new InvalidDataException("已确认请求的回执不能改写。");
                // The old prefix is already valid. A reused ID cannot match the new sequence on its unchanged receipt.
                ValidateEvents(journal, oldSeq);
                foreach (var oldQuestion in previous["session"]!["questions"]?.AsArray() ?? new JsonArray())
                {
                    var question = s["questions"]?.AsArray().FirstOrDefault(q => JsonNode.DeepEquals(q?["id"], oldQuestion?["id"]));
                    foreach (var oldRound in oldQuestion?["rounds"]?.AsArray() ?? new JsonArray())
                    {
                        if (oldRound?["status"]?.GetValue<string>() != "closed") continue;
                        var round = question?["rounds"]?.AsArray().FirstOrDefault(r => JsonNode.DeepEquals(r?["id"], oldRound["id"]));
                        if (!JsonNode.DeepEquals(oldRound, round))
                            throw new InvalidDataException("已封存轮次的作答和免答记录不能改写。");
                    }
                }
                WithProgress(journal, status.Current);
            }
            var saved = JournalStatus.Of(journal);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(journal);
            if (bytes.Length > 16 * 1024 * 1024) throw new InvalidDataException("本课堂记录已达到保存上限，请结束后另开课堂。");
            Write(file.FullName, bytes);
            file.Refresh();
            var written = FileStamp.Of(file);
            _statuses[file.FullName] = new(written, CachePath("sync-" + id), status?.SyncStamp, saved, saved);
            if (saved.EndedAt is null)
            {
                _activeJournal = (file.FullName, written, journal);
                return journal.DeepClone().AsObject();
            }
            if (string.Equals(_activeJournal?.Path, file.FullName, StringComparison.OrdinalIgnoreCase)) _activeJournal = null;
            return journal;
        }
    }
    private static bool StartsWithQuestion(JsonNode session, JsonNode entry)
    {
        if (entry["action"]?.GetValue<string>() != "add_question" ||
            entry["questionId"] is not null || entry["roundId"] is not null ||
            entry["sourceId"]?.GetValue<string>() != "board" || entry["generation"]?.GetValue<int>() != 1 ||
            session["questions"] is not JsonArray { Count: 1 } questions ||
            questions[0] is not JsonObject question || question["rounds"] is not JsonArray { Count: 0 })
            return false;

        return session["endedAt"] is null && session["currentRoundId"] is null &&
            session["source"]?.GetValue<string>() == "board" && session["sourceId"]?.GetValue<string>() == "board" &&
            session["generation"]?.GetValue<int>() == 2 &&
            Guid.TryParseExact(question["id"]?.GetValue<string>(), "D", out _) &&
            JsonNode.DeepEquals(session["currentQuestionId"], question["id"]);
    }

    internal void MarkSynced(string id, int through)
    {
        lock (_gate)
        {
            var file = new FileInfo(SessionPath(id));
            var stored = ExistingStatus(file);
            if (through < stored.Current.SyncedSeq || through > stored.Current.Seq)
                throw new InvalidDataException("同步回执序号无效。");
            WriteProgress(file.FullName, stored, stored.Current with { SyncedSeq = through, ReviewError = null });
        }
    }
    internal void MarkReview(string id, string reason)
    {
        lock (_gate)
        {
            var file = new FileInfo(SessionPath(id));
            var stored = ExistingStatus(file);
            WriteProgress(file.FullName, stored, stored.Current with { ReviewError = reason });
        }
    }
    private StatusEntry ExistingStatus(FileInfo file)
    {
        if (!file.Exists) throw new InvalidDataException("本机课堂不存在。");
        return Status(file, FileStamp.Of(file));
    }
    private void WriteProgress(string path, StatusEntry stored, JournalStatus status)
    {
        if (status == stored.Current) return;
        Write(stored.SyncPath, JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["syncedSeq"] = status.SyncedSeq, ["reviewError"] = status.ReviewError
        }));
        _statuses[path] = stored with { SyncStamp = FileStamp.Of(new FileInfo(stored.SyncPath)), Current = status };
    }
    private string CachePath(string name)
    {
        if (name != "context"
            && !(name.StartsWith("publication-", StringComparison.Ordinal) && Guid.TryParseExact(name[12..], "D", out _))
            && !(name.StartsWith("receipt-", StringComparison.Ordinal) && Guid.TryParseExact(name[8..], "D", out _))
            && !(name.StartsWith("sync-", StringComparison.Ordinal) && Guid.TryParseExact(name[5..], "D", out _)))
            throw new InvalidDataException("缓存编号无效。");
        return Path.Combine(_root, "cache", name + ".json");
    }
    internal JsonObject? LoadCache(string name)
    {
        lock (_gate) return ReadCache(CachePath(name));
    }
    internal bool HasCache(string name) => File.Exists(CachePath(name));
    private static JsonObject? ReadCache(string path) =>
        File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidDataException("本机缓存格式无效。") : null;

    internal void SaveCache(string name, JsonObject value)
    {
        lock (_gate)
        {
            var path = CachePath(name);
            if (name == "context" && ContextMatches(path, value)) return;
            Write(path, JsonSerializer.SerializeToUtf8Bytes(value));
            _receiptProgress.Remove(path);
        }
    }
    private static bool ContextMatches(string path, JsonObject value)
    {
        try { return JsonNode.DeepEquals(ReadCache(path), value); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        { return false; } // A fresh authenticated context can replace an unreadable cache.
    }
    private static void Write(string path, ReadOnlySpan<byte> value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(value); file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
