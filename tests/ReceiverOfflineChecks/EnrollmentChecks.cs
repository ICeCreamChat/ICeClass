using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ICeClass.Receiver;

internal static class EnrollmentChecks
{
    private sealed class Platform(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string? Bearer, string? Replacement, string? ClassId)> Requests { get; } = [];

        public JsonElement Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri?.AbsolutePath != "/api/device/enroll")
                throw new Exception("unexpected enrollment request");
            var body = Body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Requests.Add((request.Headers.Authorization?.Parameter,
                body.TryGetProperty("replaceDeviceId", out var id) ? id.GetString() : null,
                body.TryGetProperty("classId", out var target) ? target.GetString() : null));
            return respond(Requests.Count);
        }
    }

    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        const string endpoint = "https://school.invalid";
        const string mismatch = "原设备与绑定码属于不同学校，请核对学校。";
        var old = new ReceiverConfig { Endpoint = endpoint + "/", DeviceId = "old-id", DeviceToken = "old-test",
            ClassId = "first", ClassName = "原班级", DeviceName = "二楼白板", StartWithWindows = false };
        var store = new ReceiverConfigStore(null, Path.Combine(root, "enrollment"));
        store.Save(old);
        static HttpResponseMessage Success(string id = "new-id", string token = "maslg.new-test", string classId = "second") =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(new { deviceId = id, deviceToken = token, classId, className = "职普融通2班" }) };
        static HttpResponseMessage Rejected(string error, HttpStatusCode status = HttpStatusCode.Forbidden) =>
            new(status) { Content = JsonContent.Create(new { error }) };
        async Task<ReceiverConfig> Enroll(Platform platform, string? school, string? target = "second", string url = endpoint,
            ReceiverConfig? existing = null)
        {
            using var client = new HttpClient(platform);
            return await EnrollmentWindow.EnrollAsync(client, new Uri(url), existing ?? old, school, "test-code", target,
                old.DeviceName, old.StartWithWindows);
        }

        var same = new Platform(_ => Success("old-id", "rotated-test"));
        var rotated = await Enroll(same, "mas22");
        check(same.Requests is [("old-test", "old-id", "second")] && rotated.DeviceId == old.DeviceId &&
            rotated.DeviceToken != old.DeviceToken, "same-school enrollment authenticates the existing device and rotates its credential");
        var other = new Platform(_ => Success());
        var next = await Enroll(other, "maslg");
        check(other.Requests is [(null, null, "second")] && next.DeviceId != old.DeviceId && next.DeviceName == old.DeviceName &&
            !next.StartWithWindows && CardQuizService.BindingKey(next) != CardQuizService.BindingKey(old),
            "another school receives no old identity and retains local preferences with isolated classroom data");
        var sameNamed = new Platform(_ => Success("new-id", "maslg.rotated"));
        await Enroll(sameNamed, "maslg", existing: next);
        check(sameNamed.Requests is [("maslg.new-test", "new-id", "second")], "a non-default school also reuses its own device");
        var moved = new Platform(_ => Success("third-id", "other-test"));
        await Enroll(moved, "mas22", url: "https://elsewhere.invalid");
        check(moved.Requests is [(null, null, "second")], "changing platforms never forwards the old device or bearer");
        var single = new Platform(n => n == 1 ? Rejected(mismatch) : Success());
        await Enroll(single, null, target: null);
        check(single.Requests is [("old-test", "old-id", null), (null, null, null)],
            "a single-use code retries exactly once without the old identity on explicit school mismatch");
        var localSingle = new Platform(_ => Success("old-id", "new-test"));
        await Enroll(localSingle, null, target: null);
        check(localSingle.Requests is [("old-test", "old-id", null)], "a same-school single-use code replaces in one request");

        var unexpected = new Platform(_ => Rejected(mismatch));
        try { await Enroll(unexpected, "mas22"); throw new Exception("accepted a conflicting school"); }
        catch (InvalidOperationException error) when (error.Message == mismatch) { }
        check(unexpected.Requests.Count == 1, "a known same-school binding never falls back to an unauthenticated registration");

        foreach (var token in new[] { ".missing-school", "maslg.", "maslg. " })
        {
            var invalid = new Platform(_ => Success(token: token));
            try { await Enroll(invalid, null, url: "https://elsewhere.invalid"); throw new Exception("accepted a malformed school token"); }
            catch (InvalidOperationException) { }
        }
        check(store.IsCurrentIdentity(old), "malformed school credentials never replace the local binding");

        foreach (var (platform, count) in new (Platform, int)[] {
            (new(_ => Rejected("原设备身份无效或已被管理员停用。")), 1), (new(_ => Rejected(mismatch, HttpStatusCode.Conflict)), 1),
            (new(_ => Rejected(mismatch)), 2), (new(_ => throw new HttpRequestException()), 1),
            (new(_ => throw new TaskCanceledException()), 1), (new(_ => Success(token: "")), 1),
            (new(_ => Success("old-id", "rotated", "wrong-class")), 1), (new(_ => Success("old-id", "maslg.invalid")), 1)
        })
        {
            try { await Enroll(platform, null); throw new Exception("accepted rejected or malformed enrollment"); }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException) { }
            if (platform.Requests.Count != count) throw new Exception("unsafe registration retry");
        }
        check(store.TryLoad(out var current) && current.DeviceToken == "old-test" && old.ClassId == "first",
            "ordinary rejection, timeout and incomplete or mismatched replies do not replace the old identity");
        var changed = old.Snapshot();
        changed.ClassId = "other";
        changed.BindingVersion = 1;
        check(store.TrySaveBindingUpdate(changed), "the new class is persisted before a preferences save");
        try { store.SavePreferences(old, "renamed", false); throw new Exception("accepted stale settings"); }
        catch (InvalidOperationException) { }
        check(!store.TrySaveBindingUpdate(old) && store.TryLoad(out var reread) && reread.ClassId == "other" &&
            reread.BindingVersion == 1, "late settings or an old socket cannot undo a binding transition");
        var journal = new EnrollmentJournal(Path.Combine(root, "journal"));
        var first = journal.Begin(new Uri(endpoint), old, "mas22", "second", "test", false);
        var reopened = new EnrollmentJournal(Path.Combine(root, "journal"));
        var pending = reopened.Pending!;
        check(pending.Proof == first.Proof && pending.Proof.Length == 64, "restart retains enrollment proof");
        var legacy = new Platform(_ => Rejected("请输入绑定码。", HttpStatusCode.BadRequest));
        using (var client = new HttpClient(legacy))
        {
            try { await EnrollmentWindow.RecoverAsync(client, new Uri(endpoint), reopened, pending); throw new Exception("accepted old platform reply"); }
            catch (InvalidOperationException error)
            {
                check(error.Message.Contains("不支持自动核对") && error.Message.Contains("放弃") &&
                    legacy.Requests is [(null, null, null)] && legacy.Body.GetProperty("recoverOnly").GetBoolean() &&
                    !legacy.Body.TryGetProperty("code", out _) && reopened.Pending == pending,
                    "HTTP 400 on an old platform offers an explicit way out without registering again or discarding proof");
            }
        }
        foreach (var mismatchReply in new[] { Success("wrong-device", "rotated-test"), Success("old-id", "maslg.rotated") })
        {
            using var responseClient = new HttpClient(new Platform(_ => mismatchReply));
            try { await EnrollmentWindow.RecoverAsync(responseClient, new Uri(endpoint), reopened, pending); throw new Exception("accepted mismatched recovery"); }
            catch (InvalidOperationException) { }
            check(reopened.Pending == pending, "recovery cannot adopt a different school or device");
        }
        using (var recovery = new HttpClient(new Platform(_ => Success("old-id", "rotated-test"))))
        {
            var recovered = await EnrollmentWindow.RecoverAsync(recovery, new Uri(endpoint), reopened, pending);
            check(recovered.DeviceId == old.DeviceId && recovered.DeviceToken == rotated.DeviceToken, "lost reply resolves without another registration");
        }
        reopened.Complete();
        check(reopened.Pending is null && reopened.Prior(new Uri("https://elsewhere.invalid"), "mas22") is null,
            "completed operations leave no proof and saved devices cannot move between platforms");
        var address = new Uri(endpoint);
        var typo = new Uri("https://typo.invalid");
        foreach (var failure in new Exception[] { new HttpRequestException(), new TaskCanceledException() })
        {
            var attempt = journal.Begin(typo, null, null, null, "test", false);
            using var offline = new HttpClient(new Platform(_ => throw failure));
            try
            {
                await EnrollmentWindow.EnrollAsync(offline, typo, null, null, "single", null, "test", false, journal, attempt.Proof);
                throw new Exception("enrolled with an unreachable platform");
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException) { }
            var stuck = reopened.Pending!;
            check(stuck == attempt && stuck.CreatedAtUtc.Offset == TimeSpan.Zero && !stuck.IsExpired &&
                stuck.RecoveryProblem(address) is not null, "a failed single-use enrollment retains a dated proof for the original address only");
            var corrected = new Platform(_ => Success());
            using var client = new HttpClient(corrected);
            try { await EnrollmentWindow.RecoverAsync(client, address, reopened, stuck); throw new Exception("sent proof to another platform"); }
            catch (InvalidOperationException) { }
            check(corrected.Requests.Count == 0 && !await reopened.DiscardAsync(() => Task.FromResult(false)) &&
                journal.Pending == stuck, "cancelling the discard preserves pending enrollment and never forwards the proof");
            check(await reopened.DiscardAsync(() => Task.FromResult(true)) && journal.Pending is null,
                "confirmed discard clears a pending operation even when the last address is unreachable");
            var retry = journal.Begin(address, null, null, null, "test", false);
            var enrolled = await EnrollmentWindow.EnrollAsync(client, address, null, null, "new-code", null, "test", false, journal, retry.Proof);
            check(enrolled.Endpoint == endpoint && retry.Proof != attempt.Proof && corrected.Requests is [(null, null, null)] &&
                corrected.Body.GetProperty("enrollmentProof").GetString() == retry.Proof,
                "corrected address accepts a fresh single-use binding with a new proof");
            journal.Complete();
        }

        var path = Path.Combine(root, "journal", "pending.json");
        var dated = journal.Begin(address, old, "mas22", "second", "test", false);
        var record = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        record["CreatedAtUtc"] = DateTimeOffset.UtcNow.AddHours(-25);
        File.WriteAllText(path, record.ToJsonString());
        var expired = reopened.Pending!;
        var unused = new Platform(_ => Success());
        using (var client = new HttpClient(unused))
        {
            try { await EnrollmentWindow.RecoverAsync(client, address, reopened, expired); throw new Exception("recovered expired proof"); }
            catch (InvalidOperationException) { }
        }
        check(expired.IsExpired && expired.RecoveryProblem(address)?.Contains("24 小时") == true &&
            unused.Requests.Count == 0 && journal.Pending == expired, "expired records are marked locally without sending or silently deleting proof");
        record.Remove("CreatedAtUtc");
        File.WriteAllText(path, record.ToJsonString());
        check(reopened.Pending is { IsExpired: false } recent && recent.Proof == dated.Proof,
            "old journal without a timestamp can still be recovered");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-25));
        check(reopened.Pending is { IsExpired: true } && await journal.DiscardAsync(() => Task.FromResult(true)),
            "a legacy record ages from its last write, not from each restart");

        record["Proof"] = "dpapi:invalid!";
        foreach (var corrupt in new[] { "{", record.ToJsonString() })
        {
            File.WriteAllText(path, corrupt);
            try { _ = journal.Pending; throw new Exception("accepted unreadable journal"); }
            catch (InvalidDataException) { }
            check(!await journal.DiscardAsync(() => Task.FromResult(false)) && File.ReadAllText(path) == corrupt &&
                await journal.DiscardAsync(() => Task.FromResult(true)) && journal.Pending is null &&
                journal.Prior(address, "mas22")?.DeviceId == old.DeviceId && store.IsCurrentIdentity(changed),
                "discard works without parsing damaged JSON or decrypting proof and preserves prior school and active binding");
        }
        journal.Begin(address, old, "mas22", "second", "test", false);
        try
        {
            await journal.DiscardAsync(() =>
            {
                reopened.Complete();
                reopened.Begin(address, old, "mas22", "first", "new operation", false);
                return Task.FromResult(true);
            });
            throw new Exception("discarded a replacement journal");
        }
        catch (InvalidOperationException) { }
        check(journal.Pending?.ClassId == "first", "confirmation cannot discard a different operation created while the prompt was open");
        journal.Complete();

        var wrong = journal.Begin(address, old, "mas22", "second", "test", false);
        using (var client = new HttpClient(new Platform(_ => Success("wrong-device", "rotated-test"))))
        {
            try { await EnrollmentWindow.RecoverAsync(client, address, journal, wrong); throw new Exception("adopted a different device"); }
            catch (InvalidOperationException) { }
        }
        check(journal.Pending == wrong && await journal.DiscardAsync(() => Task.FromResult(true)) &&
            journal.Pending is null && journal.Prior(address, "mas22")?.DeviceId == old.DeviceId,
            "explicit discard after a mismatched recovery leaves the reusable school identity intact");

        var returnToA = new Platform(_ => Success("old-id", "back-test", "first"));
        using (var client = new HttpClient(returnToA))
        {
            var returned = await EnrollmentWindow.EnrollAsync(client, new Uri(endpoint), next, "mas22", "invite",
                "first", "test", false, journal);
            check(returnToA.Requests is [("old-test", "old-id", "first")] &&
                CardQuizService.BindingKey(returned) == CardQuizService.BindingKey(old), "return to A reuses its verified device and original queue");
        }
        var singleReturn = new Platform(n => n == 1 ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            { Content = JsonContent.Create(new { error = mismatch, schoolCode = "mas22" }) } : Success("old-id", "return-test", "first"));
        using (var client = new HttpClient(singleReturn))
        {
            await EnrollmentWindow.EnrollAsync(client, new Uri(endpoint), next, null, "invite", null, "test", false, journal);
            check(singleReturn.Requests is [("maslg.new-test", "new-id", null), ("old-test", "old-id", null)],
                "single-use invitation reuses the archived device only after explicit school identification");
        }
        store.Save(rotated);
        check(!store.TrySaveBindingUpdate(old) && store.TryLoad(out current) && current.DeviceToken == rotated.DeviceToken,
            "late WebSocket updates cannot roll back same-device token rotation");
        store.Save(next);
        next.ClassName = "新班级名称";
        check(!store.TrySaveBindingUpdate(rotated) && store.TrySaveBindingUpdate(next) && store.TryLoad(out current) &&
            current.DeviceId == next.DeviceId && current.ClassName == next.ClassName && !current.StartWithWindows,
            "only the new school can persist a subsequent binding update");
    }
}
