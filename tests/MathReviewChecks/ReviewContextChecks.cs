using System.Text.Json;
using System.Text.Json.Nodes;
using ICeClass.Receiver;
using SkiaSharp;

internal static class ReviewContextChecks
{
    private static string Image(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.White);
        bitmap.SetPixel(width - 1, height - 1, SKColors.Black);
        using var encoded = bitmap.Encode(format, 85);
        return (format == SKEncodedImageFormat.Png ? "data:image/png;base64," : "data:image/jpeg;base64,") +
            Convert.ToBase64String(encoded.ToArray());
    }

    private static JsonObject Sample(int width = 9) => new()
    {
        ["dataUrl"] = Image(width, 5, SKEncodedImageFormat.Jpeg), ["width"] = width, ["height"] = 5
    };

    private static void WithContext(JsonObject frame)
    {
        frame["width"] = 12;
        frame["height"] = 30;
        frame["dataUrl"] = Image(12, 30, SKEncodedImageFormat.Png);
        frame["rotation"] = 90;
        frame["mirrored"] = true;
        frame["focus"] = new JsonObject { ["x"] = 8, ["y"] = 23, ["width"] = 4, ["height"] = 7 };
        frame["comparisons"] = new JsonArray(Sample(8), Sample(7), Sample(11));
        frame["detail"] = Sample();
    }

    private static bool Error(Fixture fixture) =>
        fixture.Workshop.States.Last().GetProperty("state").GetString() == "error";

    private static int Analyses(Fixture fixture) => fixture.Paths.Count(path => path.EndsWith("/analyse"));

    internal static async Task RunAsync(Action<bool, string> check)
    {
        await using (var fixture = new Fixture { ReviewContextCapability = true, Modern = true, SupportsProcess = true })
        {
            ClassroomAgentWorker.Windows = [];
            fixture.Workshop.EditFrame = WithContext;
            fixture.Workshop.IncludeProcess = true;
            await fixture.Review.StartAsync(1, JsonSerializer.SerializeToElement(new { reviewFormat = 2 }));
            var command = fixture.Workshop.Commands.Single(item => item.Type == "freeze_frame").Payload;
            check(command.TryGetProperty("supportsReviewContext", out var supports) && supports.ValueKind == JsonValueKind.True &&
                !command.TryGetProperty("acceptHeldFrame", out _), "the live freeze advertises host support independently of the server");
            var single = fixture.AnalysisBody!.Value;
            check(fixture.UploadedSingle && single.GetProperty("answer").EnumerateObject().Count() == 4 &&
                single.GetProperty("focus").GetProperty("y").GetInt32() == 23 &&
                single.GetProperty("focus").GetProperty("width").GetInt32() == 4 &&
                single.GetProperty("comparisons").EnumerateArray().Select(image => image.GetProperty("width").GetInt32()).SequenceEqual([8, 7, 11]) &&
                single.GetProperty("detail").GetProperty("width").GetInt32() == 9,
                "the upright PNG edge, teacher order and separate detail survive single-image analysis without changing answer");
            ClassroomAgentWorker.Windows = [new("A", "课件题图")];
            fixture.Workshop.EditFrame = _ => throw new Exception("a PPT comparison cannot capture a replacement");
            await fixture.Review.CompareAsync(1);
            var paired = fixture.AnalysisBody!.Value;
            check(paired.TryGetProperty("question", out _) && fixture.Format == "2" && Analyses(fixture) == 2 &&
                fixture.Workshop.Commands.Count(item => item.Type == "freeze_frame") == 1 && fixture.SpeechCalls == 1 &&
                new[] { "answer", "process", "speech", "focus", "comparisons", "detail" }.All(key =>
                    single.GetProperty(key).GetRawText() == paired.GetProperty(key).GetRawText()),
                "explicit comparison reuses the entire original frozen input including standalone speech in one more analysis");
            check(fixture.Workshop.States.All(state => !state.TryGetProperty("focus", out _) &&
                !state.TryGetProperty("detail", out _) && !state.TryGetProperty("comparisons", out _)),
                "review feedback never echoes the context");
        }

        await using (var fixture = new Fixture { ReviewContextCapability = true, RequireSelection = true, Modern = true })
        {
            fixture.Workshop.EditFrame = WithContext;
            ClassroomMathDialogs.Selection = new(0, 0, 1, 1);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await fixture.StartHeldAsync(now - 8000, now);
            var command = fixture.Workshop.Commands.Single(item => item.Type == "freeze_frame").Payload;
            check(command.GetProperty("supportsReviewContext").GetBoolean() && command.GetProperty("acceptHeldFrame").GetBoolean() &&
                fixture.AnalysisBody!.Value.GetProperty("comparisons").GetArrayLength() == 3 &&
                fixture.SelectionBody is { } crop && crop.EnumerateObject().Count() == 4 && crop.GetProperty("width").GetInt32() == 1 &&
                fixture.PreparedKeys.Count == 1 && Analyses(fixture) == 1 && !Error(fixture),
                "held pairs send answer context once and the PPT continuation sends only question pixels");
        }

        foreach (var (key, advertised) in new (string, object?)[] { ("focus", null), ("comparisons", false), ("focus", "true") })
        {
            await using var fixture = new Fixture { ReviewContextCapability = advertised };
            if (key == "focus") ClassroomAgentWorker.Windows = [];
            fixture.Workshop.EditFrame = frame =>
            {
                WithContext(frame);
                frame.Remove(key == "focus" ? "comparisons" : "focus");
            };
            await fixture.StartAsync();
            check(Error(fixture) && fixture.Workshop.States.Last().GetProperty("message").GetString()!.Contains("更新学校服务") &&
                Analyses(fixture) == 0 && fixture.PreparedKeys.Count == 1 && fixture.Cancellations.SequenceEqual(fixture.PreparedKeys),
                $"unsupported {key} ({advertised ?? "absent"}) cancels exactly the prepared key before any charge");
        }

        await using (var fixture = new Fixture())
        {
            fixture.Workshop.EditFrame = frame =>
            {
                WithContext(frame);
                frame.Remove("focus");
                frame.Remove("comparisons");
            };
            await fixture.StartAsync();
            check(!Error(fixture) && fixture.AnalysisBody!.Value.EnumerateObject().Count() == 2 &&
                fixture.Workshop.Commands.Single(item => item.Type == "freeze_frame").Payload.GetProperty("supportsReviewContext").GetBoolean(),
                "a legacy school service can still review a pair when only optional detail is dropped");
        }

        await using (var fixture = new Fixture { ReviewContextCapability = true })
        {
            ClassroomAgentWorker.Windows = [];
            fixture.Workshop.EditFrame = WithContext;
            await fixture.StartAsync();
            fixture.ReviewContextCapability = null;
            ClassroomAgentWorker.Windows = [new("A", "原题")];
            await fixture.CompareAsync();
            check(Error(fixture) && Analyses(fixture) == 1 && fixture.PreparedKeys.Count == 2 &&
                fixture.Cancellations.Contains(fixture.PreparedKeys.Last()),
                "a new preparation cannot silently downgrade selected context on replay");
        }

        await MalformedFramesAsync(check);
        await AuthorizationAndSlidesAsync(check);
        await PinnedPageChoicesAsync(check);
        await ReplayAndCancellationAsync(check);
        await FailedAuthorizationAsync(check);
        await DelayedErrorAckAsync(check);
        await RetryAuthorizationAsync(check);
        await WindowChoiceAsync(check);
        await PublicFeedbackAsync(check);
        await PendingSamplesAfterGrantFailureAsync(check);
        await NewSamplesAfterGrantFailureAsync(check);
        await DelayedCompleteAckAsync(check);
    }

    private static async Task FailedAuthorizationAsync(Action<bool, string> check)
    {
        var attempts = 0;
        await using (var fixture = new Fixture((root, binding) =>
        {
            if (++attempts == 1) throw new InvalidOperationException("synthetic missing presentation program");
            ClassroomAgentPolicy.AuthorizeBoothReview(root, binding);
        }))
        {
            fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
            await fixture.StartAsync();
            var original = fixture.AnalysisBody!.Value.GetProperty("answer").GetRawText();
            var confirmations = 0;
            ClassroomMathDialogs.Confirming = () => { confirmations++; return true; };
            await fixture.CompareAsync();
            check(attempts == 1 && confirmations == 1 && ClassroomMathReviewNotice.Messages is [var notice] &&
                notice.Contains("WPS") && notice.Contains("PowerPoint") && !notice.Contains("synthetic") &&
                fixture.Workshop.States.Last().GetProperty("state").ValueEquals("complete") &&
                ClassroomAgentWorker.Observed == 0 && Analyses(fixture) == 1 && fixture.Cancellations.IsEmpty,
                "missing presentation software explains recovery locally and leaves the original result intact");
            await fixture.CompareAsync();
            check(attempts == 2 && confirmations == 2 && Analyses(fixture) == 2 &&
                fixture.AnalysisBody!.Value.TryGetProperty("question", out _) &&
                fixture.AnalysisBody.Value.GetProperty("answer").GetRawText() == original &&
                fixture.Workshop.Commands.Count(c => c.Type == "freeze_frame") == 1,
                "after installing a presentation program, a new confirmation can pair the same frozen answer");
        }

        await using (var fixture = new Fixture { Modern = true, ReviewContextCapability = true })
        {
            fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
            // Prevent replacing the isolated grant file without changing machine permissions.
            Directory.CreateDirectory(Path.Combine(fixture.SettingsRoot, "video-booth-review.json"));
            fixture.Workshop.WithEpoch = true;
            fixture.Workshop.EditFrame = WithContext;
            var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await fixture.StartHeldAsync(captured, captured);
            var original = fixture.AnalysisBody!.Value;
            var shown = fixture.Workshop.States.Last().GetRawText();
            var confirmations = 0;
            ClassroomMathDialogs.Confirming = () => { confirmations++; return true; };
            await fixture.CompareAsync();
            check(fixture.Workshop.States.Last().GetRawText() == shown && Analyses(fixture) == 1 &&
                ClassroomMathReviewNotice.Messages is [var notice] && notice.Contains("授权") && notice.Contains("保存") &&
                !notice.Contains(fixture.SettingsRoot) && ClassroomAgentWorker.Observed == 0,
                "a failed PPT grant keeps the completed single result and shows safe local guidance");
            await fixture.CompareAsync();
            check(confirmations == 2 && Analyses(fixture) == 1 && fixture.PreparedKeys.Count == 1 &&
                !ClassroomAgentPolicy.LoadBoothReview(fixture.SettingsRoot).Enabled,
                "repeating the PPT action after a failed save requires fresh consent and cannot charge");
            await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            check(confirmations == 3 && Error(fixture) && Analyses(fixture) == 1 && fixture.PreparedKeys.Count == 1 &&
                ClassroomAgentWorker.Observed == 0 && !fixture.Workshop.States.Last().GetProperty("message").GetString()!.Contains(fixture.SettingsRoot),
                "a same-frame retry after a failed PPT grant never issues a second single review");
            fixture.UpdatePolicy(policy => policy.AllowWindowCapture = true);
            await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var paired = fixture.AnalysisBody!.Value;
            check(Analyses(fixture) == 2 && paired.TryGetProperty("question", out _) && fixture.SpeechCalls == 1 &&
                new[] { "answer", "speech", "focus", "comparisons", "detail" }.All(key =>
                    paired.GetProperty(key).GetRawText() == original.GetProperty(key).GetRawText()),
                "retry after restoring the grant pairs the original answer and context only once");
        }

        await using (var fixture = new Fixture())
        {
            Directory.CreateDirectory(Path.Combine(fixture.SettingsRoot, "video-booth-review.json"));
            ClassroomMathDialogs.Confirming = () => true;
            fixture.Workshop.Fire("ppt_authorize", new { generation = 1 });
            check(ClassroomMathReviewNotice.Messages is [var notice] && notice.Contains("授权") && notice.Contains("保存") &&
                !notice.Contains(fixture.SettingsRoot) && !ClassroomAgentPolicy.LoadBoothReview(fixture.SettingsRoot).Enabled &&
                fixture.Workshop.Commands.Count == 0 && fixture.Paths.IsEmpty,
                "standalone PPT authorization reports save failure locally without publishing review state");
        }
        await using (var fixture = new Fixture((_, _) => throw new InvalidOperationException("synthetic")))
        {
            ClassroomMathDialogs.Confirming = () => false;
            fixture.Workshop.Fire("ppt_authorize", new { generation = 1 });
            check(ClassroomMathReviewNotice.Messages.Count == 0, "declining a standalone grant is not an error");
            ClassroomMathDialogs.Confirming = () => true;
            fixture.Workshop.Fire("ppt_authorize", new { generation = 1 });
            check(ClassroomMathReviewNotice.Messages is [var notice] && notice.Contains("WPS") && notice.Contains("PowerPoint") &&
                fixture.Workshop.Commands.Count == 0 && fixture.Paths.IsEmpty,
                "standalone missing application guidance stays on the classroom computer");
        }
    }

    private static async Task DelayedErrorAckAsync(Action<bool, string> check)
    {
        foreach (var compare in new[] { false, true })
        {
            await using var fixture = new Fixture { Modern = true, ReviewContextCapability = true, SupportsProcess = true };
            ClassroomAgentWorker.Windows = [];
            fixture.Workshop.IncludeProcess = true;
            fixture.Workshop.EditFrame = WithContext;
            var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            fixture.Workshop.Fire("frame_held", new { generation = 1, workItemId = 42, capturedAt = captured });
            if (compare)
            {
                await fixture.StartHeldAsync(captured, captured);
                ClassroomAgentWorker.Windows = [new("B", "后来打开的放映")];
            }
            var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Workshop.WaitForStateAck = state =>
            {
                if (state != "error") return Task.CompletedTask;
                displayed.TrySetResult();
                return ack.Task;
            };
            fixture.AnalysisError = System.Net.HttpStatusCode.BadGateway;
            var pending = compare ? fixture.CompareAsync() : fixture.StartHeldAsync(captured, captured);
            try
            {
                await displayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                fixture.Workshop.WaitForStateAck = null;
                check(!pending.IsCompleted && Error(fixture) && fixture.Cancellations.Contains(fixture.PreparedKeys.Last()),
                    $"failed request is cancelled before the error ACK (compare={compare})");
                fixture.AnalysisError = null;
                fixture.Workshop.EditFrame = null;
                await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).WaitAsync(TimeSpan.FromSeconds(5));
                var retry = fixture.AnalysisBody!.Value;
                check(!pending.IsCompleted && !Error(fixture) && retry.TryGetProperty("question", out _) == compare &&
                    retry.TryGetProperty("comparisons", out var samples) && samples.GetArrayLength() == 3 &&
                    retry.TryGetProperty("focus", out _) && retry.TryGetProperty("detail", out _) &&
                    retry.TryGetProperty("process", out _) && retry.TryGetProperty("speech", out _) &&
                    fixture.SpeechCalls == 1 && fixture.Workshop.Commands.Count(c => c.Type == "freeze_frame") == 1 &&
                    Analyses(fixture) == (compare ? 3 : 2),
                    $"rapid retry before the old error ACK keeps the original inputs and mode (compare={compare})");
            }
            finally
            {
                if (compare) ack.TrySetException(new TimeoutException("synthetic late IPC timeout"));
                else ack.TrySetResult();
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
            }
            var latest = fixture.Workshop.States.Last();
            var failedKey = fixture.PreparedKeys.ToArray()[^2];
            check(latest.GetProperty("generation").GetInt64() == 2 && latest.GetProperty("state").ValueEquals("complete") &&
                latest.GetProperty("hasQuestion").GetBoolean() == compare &&
                !fixture.Cancellations.Contains(fixture.PreparedKeys.Last()) &&
                fixture.Cancellations.Count(key => key == failedKey) == 1,
                $"late error ACK leaves the new result and its request intact (compare={compare})");
        }
    }

    private static async Task DelayedCompleteAckAsync(Action<bool, string> check)
    {
        foreach (var missingProgram in new[] { false, true })
        {
            await using var fixture = new Fixture((_, _) => throw new InvalidOperationException("synthetic"));
            if (missingProgram) fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
            ClassroomAgentWorker.Windows = [];
            var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Workshop.WaitForStateAck = state =>
            {
                if (state != "complete") return Task.CompletedTask;
                displayed.TrySetResult();
                return ack.Task;
            };
            var pending = fixture.StartAsync();
            try
            {
                await displayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                fixture.Workshop.WaitForStateAck = null;
                ClassroomMathDialogs.Confirming = () => true;
                ClassroomAgentWorker.Windows = [new("A", "后打开的放映")];
                await fixture.CompareAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                ack.TrySetException(new TimeoutException("synthetic missing ACK after the result was displayed"));
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
            }
            var latest = fixture.Workshop.States.Last();
            check(latest.GetProperty("state").ValueEquals("complete") && latest.GetProperty("hasQuestion").GetBoolean() == !missingProgram &&
                ClassroomMathReviewNotice.Messages.Count == (missingProgram ? 1 : 0) && Analyses(fixture) == (missingProgram ? 1 : 2) &&
                fixture.Workshop.Commands.Count(c => c.Type == "freeze_frame") == 1,
                $"immediate PPT action confirms delivery before the late complete ACK (missingProgram={missingProgram})");
        }
    }

    private static async Task RetryAuthorizationAsync(Action<bool, string> check)
    {
        await using var fixture = new Fixture { Modern = true, ReviewContextCapability = true };
        ClassroomAgentWorker.Windows = [];
        fixture.Workshop.WithEpoch = true;
        fixture.Workshop.EditFrame = WithContext;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var captured = now - 9000;
        await fixture.StartHeldAsync(captured, now);
        await fixture.CompareAsync();
        await fixture.StartHeldAsync(captured, now - 3000);
        await fixture.StartAsync();
        await fixture.StartHeldAsync(captured + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        check(Error(fixture) && Analyses(fixture) == 1 && fixture.PreparedKeys.Count == 1 &&
            fixture.Workshop.Commands.Count(c => c.Type == "freeze_frame") == 1,
            "stale, missing or mismatched retry metadata cannot degrade explicit PPT intent");
        fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
        ClassroomAgentWorker.Windows = [new("B", "重新授权的放映")];
        var observed = ClassroomAgentWorker.Observed;
        var askedBeforeCapture = false;
        ClassroomMathDialogs.Confirming = () =>
        {
            askedBeforeCapture = ClassroomAgentWorker.Observed == observed && ClassroomAgentWorker.Captured.Count == 0;
            return true;
        };
        await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        check(askedBeforeCapture && !Error(fixture) && Analyses(fixture) == 2 && ClassroomAgentWorker.Captured.SequenceEqual(["B"]) &&
            fixture.AnalysisBody!.Value.TryGetProperty("question", out _) && fixture.SpeechCalls == 1 &&
            fixture.Workshop.Commands.Count(c => c.Type == "freeze_frame") == 1,
            "PPT retry after revocation asks before window access and still uses the original answer");
    }

    private static async Task NewSamplesAfterGrantFailureAsync(Action<bool, string> check)
    {
        foreach (var change in new[] { "no new samples", "expired selection", "missing selection", "different timestamp",
            "different image", "different work item", "invalid samples" })
        {
            await using var guarded = new Fixture((_, _) => throw new InvalidOperationException("synthetic"))
                { Modern = true, ReviewContextCapability = true };
            guarded.UpdatePolicy(policy => policy.AllowWindowCapture = false);
            guarded.Workshop.WithEpoch = true;
            guarded.Workshop.EditFrame = frame => { WithContext(frame); frame.Remove("comparisons"); };
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var at = now - 8000;
            await guarded.StartHeldAsync(at, now);
            var prompts = 0;
            ClassroomMathDialogs.Confirming = () => { prompts++; return true; };
            await guarded.CompareAsync();
            guarded.Workshop.EditFrame = frame =>
            {
                WithContext(frame);
                if (change == "no new samples") frame.Remove("comparisons");
                if (change == "different work item") frame["processEpoch"] = 43;
                if (change == "invalid samples") frame["comparisons"] = new JsonArray();
                if (change == "different image")
                {
                    frame["width"] = 13;
                    frame["dataUrl"] = Image(13, 30, SKEncodedImageFormat.Png);
                }
            };
            if (change == "missing selection") await guarded.StartAsync();
            else await guarded.StartHeldAsync(change == "different timestamp" ? at + 1 : at,
                change == "expired selection" ? now - 3000 : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            check(Error(guarded) && guarded.PreparedKeys.Count == 1 && Analyses(guarded) == 1 &&
                prompts == (change == "no new samples" ? 2 : 1) && ClassroomAgentWorker.Observed == 0,
                "a new generation after a failed grant cannot charge for " + change);
            guarded.Workshop.EditFrame = WithContext;
            if (change == "no new samples") guarded.UpdatePolicy(policy => policy.AllowWindowCapture = true);
            await guarded.StartHeldAsync(at, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var retry = guarded.AnalysisBody!.Value;
            var confirmed = change == "no new samples"
                ? retry.TryGetProperty("question", out _) && !retry.TryGetProperty("comparisons", out _) &&
                    guarded.Workshop.Commands.Count(c => c.Type == "freeze_frame") == 2
                : guarded.UploadedSingle && retry.TryGetProperty("comparisons", out var retrySamples) &&
                    retrySamples.GetArrayLength() == 3 && prompts == 1 && ClassroomAgentWorker.Observed == 0;
            check(confirmed && !Error(guarded) && Analyses(guarded) == 2 && guarded.SpeechCalls == 1,
                "retry uses only confirmed comparison options after " + change);
        }

        await using var fixture = new Fixture((_, _) => throw new InvalidOperationException("synthetic"))
            { Modern = true, ReviewContextCapability = true };
        fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
        fixture.Workshop.WithEpoch = true;
        fixture.Workshop.EditFrame = frame => { WithContext(frame); frame.Remove("comparisons"); };
        var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await fixture.StartHeldAsync(captured, captured);
        var original = fixture.AnalysisBody!.Value;
        var confirmations = 0;
        ClassroomMathDialogs.Confirming = () => { confirmations++; return true; };
        await fixture.CompareAsync();
        // The booth can replace completed feedback with an explicitly requested sample comparison.
        fixture.Workshop.EditFrame = WithContext;
        await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var next = fixture.AnalysisBody!.Value;
        check(confirmations == 1 && !Error(fixture) && Analyses(fixture) == 2 && ClassroomAgentWorker.Observed == 0 &&
            !original.TryGetProperty("comparisons", out _) && next.TryGetProperty("comparisons", out var samples) &&
            samples.GetArrayLength() == 3 && fixture.SpeechCalls == 1 &&
            next.GetProperty("answer").GetRawText() == original.GetProperty("answer").GetRawText(),
            "a fresh sample selection on the preserved result is distinct from retrying the failed PPT grant");
    }

    private static async Task PendingSamplesAfterGrantFailureAsync(Action<bool, string> check)
    {
        await using var fixture = new Fixture((_, _) => throw new IOException("synthetic grant save failure"))
            { Modern = true, ReviewContextCapability = true, SupportsProcess = true };
        fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
        fixture.Workshop.IncludeProcess = true;
        fixture.Workshop.EditFrame = frame => { WithContext(frame); frame.Remove("comparisons"); };
        var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        fixture.Workshop.Fire("frame_held", new { generation = 1, workItemId = 42, capturedAt = captured });
        await fixture.StartHeldAsync(captured, captured);
        var original = fixture.AnalysisBody!.Value;
        ClassroomMathDialogs.Confirming = () => true;
        await fixture.CompareAsync();

        fixture.Workshop.EditFrame = WithContext;
        fixture.Workshop.WaitForFreeze = _ => Task.FromException(new TimeoutException("synthetic freeze timeout"));
        await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        check(Error(fixture) && Analyses(fixture) == 1 && fixture.PreparedKeys.Count == 1 &&
            fixture.Workshop.Commands.Count(c => c.Type == "freeze_frame") == 2,
            "a timeout reading the new comparison leaves the original analysis as the only request");

        fixture.UpdatePolicy(policy => policy.AllowWindowCapture = true);
        await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var freezes = fixture.Workshop.Commands.Count(c => c.Type == "freeze_frame");
        check(Error(fixture) && Analyses(fixture) == 1 && fixture.PreparedKeys.Count == 1 &&
            ClassroomAgentWorker.Observed == 0 && freezes == 3,
            $"restored PPT permission cannot bypass a second failed read (freezes={freezes}, analyses={Analyses(fixture)}, PPT captures={ClassroomAgentWorker.Captured.Count})");

        fixture.Workshop.WaitForFreeze = null;
        fixture.ReviewContextCapability = false;
        await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        check(Error(fixture) && Analyses(fixture) == 1 && fixture.PreparedKeys.Count == 2 &&
            fixture.Cancellations.Contains(fixture.PreparedKeys.Last()) && ClassroomAgentWorker.Observed == 0 &&
            fixture.Workshop.Commands.Count(c => c.Type == "freeze_frame") == 4,
            "an unsupported service cancels the preparation after reading the samples without sending the old answer");

        fixture.ReviewContextCapability = true;
        fixture.Workshop.EditFrame = null;
        await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var next = fixture.AnalysisBody!.Value;
        check(!Error(fixture) && fixture.UploadedSingle && Analyses(fixture) == 2 && fixture.PreparedKeys.Count == 3 &&
            fixture.Workshop.Commands.Count(c => c.Type == "freeze_frame") == 4 &&
            ClassroomAgentWorker.Observed == 0 && fixture.SpeechCalls == 1 &&
            next.GetProperty("comparisons").EnumerateArray().Select(image => image.GetProperty("width").GetInt32()).SequenceEqual([8, 7, 11]) &&
            new[] { "answer", "process", "speech", "focus", "detail" }.All(key =>
                next.GetProperty(key).GetRawText() == original.GetProperty(key).GetRawText()),
            "retry after service recovery reuses the confirmed samples and original frozen work once without the later PPT");
    }

    private static async Task WindowChoiceAsync(Action<bool, string> check)
    {
        await using var fixture = new Fixture { Modern = true };
        await fixture.StartAsync();
        await fixture.Review.ContinueAsync();
        ClassroomAgentWorker.Windows = [new("A", "课件一"), new("B", "课件二")];
        fixture.Workshop.WithEpoch = true;
        var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        fixture.Workshop.Fire("frame_held", new { generation = 2, workItemId = 42, capturedAt = captured });
        check(ClassroomAgentWorker.Captured.SequenceEqual(["A"]), "a sole automatic window is never pinned on the next ambiguous freeze");
        ClassroomMathDialogs.Choices.Enqueue("B");
        await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        check(ClassroomMathDialogs.ChoiceCount == 1 && ClassroomAgentWorker.Captured.SequenceEqual(["A", "B"]) &&
            fixture.AnalysisBody!.Value.GetProperty("freshness").GetProperty("questionCaptureStage").ValueEquals("at_review"),
            "the teacher can select B after an automatic A when both windows are now present");
        await fixture.Review.ContinueAsync();
        captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        fixture.Workshop.Fire("frame_held", new { generation = 3, workItemId = 42, capturedAt = captured });
        await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        check(ClassroomMathDialogs.ChoiceCount == 1 && ClassroomAgentWorker.Captured.SequenceEqual(["A", "B", "B", "B"]) &&
            fixture.AnalysisBody!.Value.GetProperty("freshness").GetProperty("questionCaptureStage").ValueEquals("at_freeze"),
            "an explicit B choice under the same consent revision can pin B on the following freeze");
        await fixture.Review.ContinueAsync();
        fixture.UpdatePolicy(policy => policy.AllowWindowCapture = true);
        ClassroomMathDialogs.Choices.Enqueue("A");
        captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var before = ClassroomAgentWorker.Captured.Count;
        fixture.Workshop.Fire("frame_held", new { generation = 4, workItemId = 42, capturedAt = captured });
        await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        check(ClassroomMathDialogs.ChoiceCount == 2 && ClassroomAgentWorker.Captured.Skip(before).SequenceEqual(["A"]),
            "a new consent revision requires a new choice before reading any ambiguous slide");
        await fixture.Review.ContinueAsync();
        ClassroomAgentWorker.Windows = [new("B", "课件二")];
        await fixture.StartAsync();
        await fixture.Review.ContinueAsync();
        ClassroomAgentWorker.Windows = [new("A", "课件一"), new("B", "课件二")];
        ClassroomMathDialogs.Choices.Enqueue("B");
        await fixture.StartAsync();
        check(ClassroomMathDialogs.ChoiceCount == 3 && ClassroomAgentWorker.Captured.TakeLast(2).SequenceEqual(["B", "B"]),
            "a disappeared choice stays forgotten even after its ID reappears beside the automatic replacement");
    }

    private static async Task PublicFeedbackAsync(Action<bool, string> check)
    {
        foreach (var (strength, next, valid) in new[] {
            ("", "", false), (" \t", "　\n", false), ("…", "。", false),
            ("移项对。", "", true), ("", "检查符号。", true), ("x=2", "", true)
        })
        {
            await using var fixture = new Fixture { Feedback = strength, EditResult = result => result["nextStep"] = next };
            await fixture.StartAsync();
            check(Error(fixture) != valid && fixture.Workshop.States.Any(s => s.GetProperty("state").ValueEquals("complete")) == valid,
                $"public review requires visible feedback and accepts short text ({JsonSerializer.Serialize(new[] { strength, next })})");
        }
    }

    private static async Task MalformedFramesAsync(Action<bool, string> check)
    {
        foreach (var (label, edit) in new (string, Action<JsonObject>)[]
        {
            ("unknown frame key", f => f["student"] = "synthetic"),
            ("inconsistent PNG size", f => f["width"] = 13),
            ("wrong rotation", f => f["rotation"] = 45),
            ("new frame with missing orientation", f => { f.Remove("rotation"); f.Remove("mirrored"); }),
            ("focus past the upright right edge", f => f["focus"]!["x"] = 9),
            ("focus in basis points", f => f["focus"]!["y"] = 9000),
            ("overflowing focus", f => f["focus"]!["width"] = int.MaxValue),
            ("fractional focus", f => f["focus"]!["height"] = 0.25),
            ("null focus", f => f["focus"] = null),
            ("extra focus key", f => f["focus"]!["id"] = 1),
            ("empty comparison set", f => f["comparisons"] = new JsonArray()),
            ("repeated sample", f => f["comparisons"]![1] = Sample(8)),
            ("detail also used as a sample", f => f["detail"] = Sample(11)),
            ("four comparisons", f => f["comparisons"]!.AsArray().Add(Sample())),
            ("timestamp on comparison", f => f["comparisons"]![1]!["capturedAt"] = 1),
            ("ID on detail", f => f["detail"]!["studentId"] = 1),
            ("mismatched JPEG size", f => f["detail"]!["height"] = 6),
            ("PNG posing as JPEG", f => f["detail"]!["dataUrl"] = Image(9, 5, SKEncodedImageFormat.Png).Replace("png", "jpeg")),
            ("invalid base64", f => f["comparisons"]![0]!["dataUrl"] = "data:image/jpeg;base64,***"),
            ("oversized JPEG", f => f["detail"]!["dataUrl"] = "data:image/jpeg;base64," + Convert.ToBase64String(new byte[131073])),
            ("oversized edge", f => f["detail"] = Sample(1281)),
            ("null detail", f => f["detail"] = null)
        })
        {
            await using var fixture = new Fixture { ReviewContextCapability = true };
            fixture.Workshop.EditFrame = frame => { WithContext(frame); edit(frame); };
            await fixture.StartAsync();
            check(Error(fixture) && Analyses(fixture) == 0 && fixture.Cancellations.SequenceEqual(fixture.PreparedKeys),
                "receiver blocks before upload and releases preparation for " + label);
        }

        await using (var fixture = new Fixture { ReviewContextCapability = true })
        {
            await fixture.Review.StartAsync(1, JsonSerializer.SerializeToElement(new { generation = 1, detail = Sample() }));
            check(Error(fixture) && fixture.Paths.IsEmpty && ClassroomAgentWorker.Observed == 0,
                "the request event cannot smuggle images into the classroom host");
        }

        foreach (var (label, selection, edit) in new (string, bool, Action<JsonObject>)[]
        {
            ("extra complete field", false, value => value["extra"] = true),
            ("missing observations", false, value => value.Remove("observations")),
            ("empty evidence for correct", false, value => value["observations"] = new JsonArray()),
            ("non-string strength", false, value => value["strength"] = null),
            ("no public feedback", false, value => value["strength"] = ""),
            ("missing hint for incorrect", false, value => value["verdict"] = "incorrect"),
            ("punctuation as the only next step", false, value => { value["verdict"] = "incorrect"; value["nextStep"] = "。"; }),
            ("extra selection field", true, value => value["extra"] = true),
            ("empty selection reason", true, value => value["reason"] = " "),
        })
        {
            await using var fixture = new Fixture { RequireSelection = selection, EditResult = edit };
            await fixture.Review.StartAsync(1, JsonSerializer.SerializeToElement(new { reviewFormat = 2 }));
            check(Error(fixture) && !fixture.Workshop.States.Any(s => s.GetProperty("state").GetString() is "complete" or "awaiting_selection"),
                "invalid results cannot reach the display or request a question crop: " + label);
        }
    }

    private static async Task AuthorizationAndSlidesAsync(Action<bool, string> check)
    {
        await using (var fixture = new Fixture { ReviewContextCapability = true })
        {
            ClassroomAgentWorker.Windows = [];
            fixture.Workshop.EditFrame = WithContext;
            await fixture.StartAsync();
            check(fixture.UploadedSingle && !fixture.Workshop.States.Any(s => s.GetProperty("state").GetString() == "preparing"),
                "automatic discovery with no presentation skips the PPT interruption");
            fixture.Binding.BindingVersion++;
            ClassroomAgentWorker.Windows = [new("A", "原题")];
            await fixture.CompareAsync();
            check(Error(fixture) && Analyses(fixture) == 1 && ClassroomAgentWorker.Captured.Count == 0,
                "a new binding cannot reuse an earlier answer or anonymous samples");
        }

        await using (var fixture = new Fixture { ReviewContextCapability = true, Modern = true })
        {
            ClassroomAgentWorker.Windows = [];
            fixture.Workshop.WithEpoch = true;
            fixture.Workshop.EditFrame = WithContext;
            var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            fixture.Workshop.Fire("frame_held", new { generation = 1, workItemId = 42, capturedAt = captured });
            ClassroomAgentWorker.Windows = [new("B", "后来打开的课件"), new("C", "另一份课件")];
            await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            check(fixture.UploadedSingle && ClassroomMathDialogs.ChoiceCount == 0 && ClassroomAgentWorker.Captured.Count == 0,
                "an answer frozen without a slideshow does not pop up a picker for later slides");
            ClassroomMathDialogs.Choices.Enqueue("C");
            await fixture.CompareAsync();
            check(!Error(fixture) && ClassroomMathDialogs.ChoiceCount == 1 && ClassroomAgentWorker.Captured.SequenceEqual(["C"]) &&
                fixture.AnalysisBody!.Value.GetProperty("focus").GetProperty("y").GetInt32() == 23,
                "explicit comparison still offers the new slides, requires a choice and keeps the original focus");
        }

        await using (var fixture = new Fixture())
        {
            var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            fixture.Workshop.Fire("frame_held", new { generation = 1, workItemId = 42, capturedAt = captured });
            fixture.Workshop.WithEpoch = true;
            fixture.Binding.BindingVersion++;
            await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            check(Error(fixture) && fixture.Paths.IsEmpty && !fixture.Workshop.Commands.Any(command => command.Type == "freeze_frame"),
                "a pinned page and its held answer cannot cross a binding change before preparation");
        }
        await using (var fixture = new Fixture { ReviewContextCapability = true })
        {
            var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            fixture.Workshop.Fire("frame_held", new { generation = 1, workItemId = 42, capturedAt = captured });
            fixture.Workshop.EditFrame = WithContext;
            fixture.Workshop.WithEpoch = true;
            await fixture.StartHeldAsync(captured - 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            check(Error(fixture) && fixture.Paths.IsEmpty, "a mismatched held timestamp cannot bypass the active work item");
        }
        await using (var fixture = new Fixture { Modern = true, ReviewContextCapability = true })
        {
            var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            fixture.Workshop.Fire("frame_held", new { generation = 1, workItemId = 42, capturedAt = captured });
            fixture.Workshop.EditFrame = WithContext;
            fixture.Workshop.WithEpoch = true;
            fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
            await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            check(fixture.UploadedSingle && ClassroomAgentWorker.Captured.SequenceEqual(["A"]),
                "revocation after pinning excludes the original page from the analysis");
            ClassroomAgentWorker.Windows = [new("B", "获准后的放映")];
            ClassroomMathDialogs.Confirming = () => true;
            await fixture.CompareAsync();
            check(!Error(fixture) && ClassroomAgentWorker.Captured.SequenceEqual(["A", "B"]) && Analyses(fixture) == 2 &&
                fixture.AnalysisBody!.Value.GetProperty("freshness").GetProperty("questionCaptureStage").GetString() == "at_review",
                "new explicit consent pairs the current authorized slide and never revives a revoked pin");
        }
        await using (var fixture = new Fixture())
        {
            ClassroomAgentWorker.Windows = [new("A", "原题一"), new("B", "原题二")];
            ClassroomMathDialogs.Choices.Enqueue("A");
            await fixture.StartAsync();
            await fixture.Review.ContinueAsync();
            fixture.UpdatePolicy(policy => policy.AllowWindowCapture = true);
            ClassroomMathDialogs.Choices.Enqueue("B");
            await fixture.StartAsync();
            check(ClassroomMathDialogs.ChoiceCount == 2 && ClassroomAgentWorker.Captured.SequenceEqual(["A", "B"]),
                "a remembered choice among ambiguous slides expires with its authorization revision");
        }
    }

    private static async Task PinnedPageChoicesAsync(Action<bool, string> check)
    {
        static long Pin(Fixture fixture)
        {
            fixture.Workshop.WithEpoch = true;
            var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            fixture.Workshop.Fire("frame_held", new { generation = 1, workItemId = 42, capturedAt = at });
            return at;
        }

        var failures = new List<string>();
        void Verify(bool passed, string message)
        {
            if (passed) check(true, message);
            else failures.Add(message);
        }
        foreach (var choice in new[] { "B", "single", "cancel", "unknown", "revoke", "rebind", "closed", "stop" })
        {
            await using var fixture = new Fixture { Modern = true, SupportsProcess = true, ReviewContextCapability = true };
            fixture.Workshop.EditFrame = WithContext;
            fixture.Workshop.IncludeProcess = true;
            var at = Pin(fixture);
            ClassroomAgentWorker.Windows = [];
            ClassroomMathDialogs.Choices.Enqueue("single");
            await fixture.StartHeldAsync(at, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            check(fixture.UploadedSingle && Analyses(fixture) == 1, "closed A permits a single review before " + choice);
            var original = fixture.AnalysisBody!.Value;
            ClassroomAgentWorker.Windows = [new("B", "合成放映 B")];
            ClassroomMathDialogs.Choices.Enqueue(choice switch { "cancel" => null, "single" or "unknown" => choice, _ => "B" });
            ClassroomMathDialogs.Choosing = () =>
            {
                if (choice == "revoke") fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
                if (choice == "rebind") fixture.Binding.BindingVersion++;
                if (choice == "closed") ClassroomAgentWorker.Windows = [];
                if (choice == "stop") fixture.Workshop.Suspend();
            };
            await fixture.CompareAsync();
            Verify(ClassroomMathDialogs.Pages.Count == 2 && ClassroomMathDialogs.Pages.Last().Alternatives.SequenceEqual(["B"]),
                "explicit comparison offers B alongside the closed pin without silently selecting it: " + choice);
            if (choice == "B")
            {
                var paired = fixture.AnalysisBody!.Value;
                Verify(!Error(fixture) && Analyses(fixture) == 2 && ClassroomAgentWorker.Captured.SequenceEqual(["A", "B"]) &&
                    paired.GetProperty("freshness").GetProperty("questionCaptureStage").ValueEquals("at_review") &&
                    new[] { "answer", "focus", "comparisons", "detail", "process", "speech" }.All(
                        key => paired.GetProperty(key).GetRawText() == original.GetProperty(key).GetRawText()) &&
                    fixture.Workshop.Commands.Count(c => c.Type == "freeze_frame") == 1 && fixture.SpeechCalls == 1,
                    "choosing B captures it once with the original answer, focus, samples, detail, process and speech");
            }
            else
            {
                Verify(Analyses(fixture) == 1 && fixture.PreparedKeys.Count == 1 && ClassroomAgentWorker.Captured.SequenceEqual(["A"]),
                    "no replacement capture, preparation or second charge on " + choice);
                if (choice == "single")
                    Verify(fixture.Workshop.States.Last().GetProperty("state").ValueEquals("complete") &&
                        !fixture.Workshop.States.Last().GetProperty("hasQuestion").GetBoolean(),
                        "choosing work only in explicit comparison keeps the completed single result without a missing-window error");
                if (choice == "cancel")
                    Verify(fixture.Workshop.States.Last().GetProperty("state").ValueEquals("cancelled") &&
                        !fixture.Workshop.Commands.Any(c => c.Type == "resume"), "closing the page chooser keeps the frozen answer");
            }
        }
        foreach (var choice in new[] { "pinned", "single", "cancel", "current", "revoke", "rebind", "lost-authority" })
        {
            await using var fixture = new Fixture { Modern = true };
            var at = Pin(fixture);
            ClassroomAgentWorker.Slide = choice == "lost-authority"
                ? _ => throw new InvalidOperationException("所选窗口或应用许可已变化。") : ClassroomAgentWindows.SolidSlide;
            ClassroomMathDialogs.Choices.Enqueue(choice switch { "cancel" => null, "revoke" or "rebind" => "pinned", _ => choice });
            ClassroomMathDialogs.Choosing = () =>
            {
                if (choice == "revoke") fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
                if (choice == "rebind") fixture.Binding.BindingVersion++;
            };
            await fixture.StartHeldAsync(at, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (choice == "lost-authority")
            {
                Verify(Error(fixture) && ClassroomMathDialogs.Pages.Count == 0 && fixture.Paths.IsEmpty,
                    "window authorization failures never become a blank-page fallback");
                continue;
            }
            Verify(ClassroomMathDialogs.Pages.Count == 1 && !ClassroomMathDialogs.Pages[0].Current &&
                ClassroomMathDialogs.Pages[0].Unreadable && ClassroomMathDialogs.Pages[0].Alternatives.Length == 0,
                "solid pixels offer the original or work only, with no unreadable current page: " + choice);
            if (choice is "single" or "pinned")
                Verify(!Error(fixture) && Analyses(fixture) == 1 && fixture.PreparedKeys.Count == 1 &&
                    (choice == "single" ? fixture.UploadedSingle :
                        fixture.AnalysisBody!.Value.GetProperty("freshness").GetProperty("questionCaptureStage").ValueEquals("at_freeze")),
                    "solid current slide respects the selected input: " + choice);
            else
                Verify(fixture.Paths.IsEmpty && (choice == "cancel"
                    ? fixture.Workshop.States.Last().GetProperty("state").ValueEquals("cancelled") : Error(fixture)),
                    "solid current slide does not permit stale or cancelled submissions: " + choice);
        }
        if (failures.Count != 0) throw new Exception(string.Join(Environment.NewLine, failures));
    }

    private static async Task ReplayAndCancellationAsync(Action<bool, string> check)
    {
        await using (var fixture = new Fixture { Modern = true, ReviewContextCapability = true,
            AnalysisError = System.Net.HttpStatusCode.BadGateway })
        {
            ClassroomAgentWorker.Windows = [];
            fixture.Workshop.EditFrame = WithContext;
            fixture.Workshop.WithEpoch = true;
            var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            fixture.Workshop.Fire("frame_held", new { generation = 1, workItemId = 42, capturedAt = captured });
            await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            check(Error(fixture) && Analyses(fixture) == 1, "a transient error never resubmits selected samples automatically");
            fixture.AnalysisError = null;
            fixture.Workshop.EditFrame = null;
            await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            check(!Error(fixture) && Analyses(fixture) == 2 && fixture.SpeechCalls == 1 &&
                fixture.AnalysisBody!.Value.TryGetProperty("comparisons", out var samples) && samples.GetArrayLength() == 3 &&
                fixture.Workshop.Commands.Count(command => command.Type == "freeze_frame") == 1,
                "a teacher retry of the frozen answer preserves the samples and speech without a second freeze");
            fixture.Workshop.Fire("review_invalidated", new { generation = 3 });
            await fixture.Review.StartAsync(4, JsonSerializer.SerializeToElement(new
            {
                heldAnswer = new { capturedAt = captured, selectedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
            }));
            check(!Error(fixture) && Analyses(fixture) == 3 &&
                !fixture.AnalysisBody!.Value.TryGetProperty("comparisons", out _) &&
                !fixture.AnalysisBody!.Value.TryGetProperty("focus", out _) &&
                !fixture.AnalysisBody!.Value.TryGetProperty("detail", out _),
                "after dismissal the same sheet does not silently reselect earlier context");
        }

        await using (var fixture = new Fixture { Modern = true, ReviewContextCapability = true })
        {
            ClassroomAgentWorker.Windows = [];
            fixture.Workshop.EditFrame = WithContext;
            fixture.Workshop.WithEpoch = true;
            var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            fixture.Workshop.Fire("frame_held", new { generation = 1, workItemId = 42, capturedAt = captured });
            await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var original = fixture.AnalysisBody!.Value;
            await fixture.CompareAsync();
            check(Error(fixture) && Analyses(fixture) == 1, "no second analysis when explicit PPT comparison has no slide");
            await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            check(Error(fixture) && Analyses(fixture) == 1 && fixture.PreparedKeys.Count == 1,
                "retrying a missing PPT never charges for another booth-only review");
            ClassroomAgentWorker.Windows = [new("B", "新放映")];
            await fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var retry = fixture.AnalysisBody!.Value;
            check(!Error(fixture) && Analyses(fixture) == 2 && retry.TryGetProperty("question", out _) && fixture.SpeechCalls == 1 &&
                new[] { "focus", "comparisons", "detail", "answer", "speech" }.All(name =>
                    original.GetProperty(name).GetRawText() == retry.GetProperty(name).GetRawText()),
                "explicit retry once the slide opens restores the same answer, selections and speech");
        }

        await using (var fixture = new Fixture { ReviewContextCapability = true, HoldAnalysis = true })
        {
            fixture.Workshop.EditFrame = WithContext;
            fixture.Workshop.WithEpoch = true;
            var captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            fixture.Workshop.Fire("frame_held", new { generation = 1, workItemId = 42, capturedAt = captured });
            var pending = fixture.StartHeldAsync(captured, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (fixture.AnalysisBody is null) await Task.Delay(10, deadline.Token);
            fixture.Workshop.Fire("frame_released", new { generation = 1 });
            fixture.ReleaseAnalysis.TrySetResult();
            await pending.WaitAsync(deadline.Token);
            check(!fixture.Workshop.States.Any(state => state.GetProperty("state").GetString() == "complete"),
                "releasing the work while analysis is pending blocks a late result");
            while (fixture.Cancellations.IsEmpty) await Task.Delay(10, deadline.Token);
            check(fixture.Cancellations.SequenceEqual(fixture.PreparedKeys), "work release cancels its exact prepared key once");
        }

        await using (var fixture = new Fixture())
        {
            ClassroomMathDialogs.Confirming = () => { fixture.Binding.BindingVersion++; return true; };
            fixture.Workshop.Fire("ppt_authorize", new { generation = 1 });
            check(!ClassroomAgentPolicy.LoadBoothReview(fixture.SettingsRoot).Enabled,
                "standalone authorization cannot be transferred while the confirmation is open");
        }

        await using (var fixture = new Fixture { Modern = true, ReviewContextCapability = true, SpeechText = new string('字', 2_800_000) })
        {
            fixture.Workshop.WithEpoch = true;
            fixture.Workshop.EditFrame = WithContext;
            await fixture.StartAsync();
            check(Error(fixture) && Analyses(fixture) == 0 && fixture.Cancellations.SequenceEqual(fixture.PreparedKeys),
                "the complete UTF-8 request is bounded to 8 MiB before network transfer");
        }
        await using (var fixture = new Fixture { ReviewContextCapability = true, AnalysisError = System.Net.HttpStatusCode.TooManyRequests })
        {
            fixture.Workshop.EditFrame = WithContext;
            await fixture.StartAsync();
            check(Error(fixture) && fixture.Workshop.States.Last().GetProperty("message").GetString()!.Contains("次数") &&
                Analyses(fixture) == 1 && fixture.Cancellations.SequenceEqual(fixture.PreparedKeys),
                "quota rejection is shown without retrying the image upload");
        }
    }
}
