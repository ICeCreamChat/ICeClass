using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using ICeClass.Receiver;

var checks = 0;
void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; Console.WriteLine("PASS " + label); }
static async Task Wait(Func<bool> condition) { using var limit = new CancellationTokenSource(5000); while (!condition()) await Task.Delay(10, limit.Token); }

try
{
await ReviewContextChecks.RunAsync(Check);
await PrivacyChecks.RunAsync(Check);
if (args.Contains("--no-gui")) Console.WriteLine("SKIP NativePrivacyChecks (creates a Win32 test window)");
else NativePrivacyChecks.Run(Check);

await using (var fixture = new Fixture())
{
    ClassroomAgentWorker.Windows = [new("A", "原题A"), new("B", "原题B")];
    ClassroomMathDialogs.Choices.Enqueue("A");
    await fixture.StartAsync(); await fixture.Review.ContinueAsync();
    ClassroomAgentWorker.Windows = [new("B", "原题B")];
    await fixture.StartAsync();
    Check(ClassroomMathDialogs.ChoiceCount == 1, "a single remaining authorized slideshow is selected automatically");
    Check(ClassroomAgentWorker.Captured.SequenceEqual(new[] { "A", "B" }), "the sole authorized replacement is captured");
}

await using (var fixture = new Fixture())
{
    await fixture.StartAsync();
    Check(ClassroomMathDialogs.ChoiceCount == 0 && ClassroomAgentWorker.Captured.SequenceEqual(new[] { "A" }), "one initial window is selected automatically");
    var result = fixture.Workshop.States.Last();
    Check(result.GetProperty("state").GetString() == "complete" && result.GetProperty("verdict").GetString() == "correct", "validated complete result reaches the display");
    Check(!result.TryGetProperty("observations", out _) && !JsonSerializer.Serialize(fixture.Workshop.Commands).Contains("synthetic-token"), "display receives neither internal evidence nor credentials");
    await fixture.Review.ContinueAsync();
    await Wait(() => fixture.Cancellations.Count == 1);
    Check(fixture.Cancellations.Single() == fixture.PreparedKeys.Single(), "continue cancels the exact prepared request key");
}

await using (var fixture = new Fixture { Topics = ["集合", "函数", "分配律", "不等式"] })
{
    await fixture.Review.StartAsync(1, JsonSerializer.SerializeToElement(new { reviewFormat = 2 }));
    var state = fixture.Workshop.States.Last();
    Check(fixture.Format == "2" && state.GetProperty("state").GetString() == "complete" &&
        state.GetProperty("knowledgePoints").GetArrayLength() == 4 && !state.TryGetProperty("observations", out _),
        "a supporting booth receives all four topics without the internal evidence");
    await fixture.Review.ContinueAsync();
    await fixture.Review.StartAsync(2);
    Check(fixture.Format is null && fixture.Workshop.States.Last().GetProperty("state").GetString() == "error",
        "a legacy booth never receives oversized feedback");
}

await using (var fixture = new Fixture { Topics = [], Feedback = new string('字', 160) })
{
    await fixture.Review.StartAsync(1, JsonSerializer.SerializeToElement(new { reviewFormat = 2 }));
    Check(fixture.Workshop.States.Last().GetProperty("state").GetString() == "complete",
        "valid long feedback without optional topics survives the new review path");
}

await using (var fixture = new Fixture { WrongResultId = true })
{
    await fixture.StartAsync();
    Check(!fixture.Workshop.States.Any(state => state.GetProperty("state").GetString() == "complete") && fixture.Workshop.States.Last().GetProperty("state").GetString() == "error", "a response for another review ID never reaches the display");
}

await using (var fixture = new Fixture { RequireSelection = true })
{
    ClassroomMathDialogs.WaitForPhone = true;
    fixture.Workshop.WithEpoch = true;
    var pending = fixture.StartAsync();
    await Wait(() => fixture.Workshop.States.Any(s => s.GetProperty("state").GetString() == "awaiting_selection"));
    var selection = fixture.Workshop.States.Last();
    Check(selection.GetProperty("preview").ValueKind == JsonValueKind.Null, "PPT image is not shared by default");
    var reviewId = selection.GetProperty("reviewId").GetString();
    var crop = new { generation = 1, reviewId, x = 0, y = 0, width = 1, height = 1 };
    fixture.Workshop.Fire("phone_question_share", new { generation = 2, allowed = true });
    Check(fixture.Workshop.States.Last().GetProperty("preview").ValueKind == JsonValueKind.Null, "a different generation cannot enable sharing");
    fixture.Workshop.Fire("phone_question_share", new { generation = 1, allowed = true });
    Check(fixture.Workshop.States.Last().GetProperty("preview").GetProperty("width").GetInt32() == 1,
        "late consent shares the original authorized page while selection is pending");
    var shared = fixture.Workshop.States.Last();
    var refresh = new { generation = 1, reviewId, workItemId = 42 };
    var beforeRefresh = fixture.Workshop.States.Count();
    fixture.Workshop.Fire("phone_question_share", new { generation = 1, reviewId, workItemId = 43 });
    fixture.Workshop.Fire("phone_question_share", new { generation = 1, reviewId = "another-review", workItemId = 42 });
    Check(fixture.Workshop.States.Count() == beforeRefresh, "mismatched work or review cannot refresh the phone invitation");
    fixture.Workshop.Fire("phone_question_share", refresh);
    Check(fixture.Workshop.States.Count() == beforeRefresh + 1 && fixture.Workshop.States.Last().GetRawText() == shared.GetRawText() &&
        shared.GetProperty("workItemId").GetInt64() == 42 && ClassroomAgentWorker.Captured.Count == 1 &&
        fixture.Paths.Count(path => path.EndsWith("/analyse")) == 1, "expanding a pending selection rechecks and resends the same authorized question once");
    fixture.Workshop.Fire("phone_question_share", new { generation = 1, allowed = false });
    fixture.Workshop.Fire("phone_question_share", refresh);
    Check(fixture.Workshop.States.Count() == beforeRefresh + 1, "refresh cannot grant phone access after withdrawal");
    fixture.Workshop.Fire("remote_selection", crop);
    await Task.Delay(100);
    Check(!pending.IsCompleted && fixture.SelectionBody is null, "revoked phone cannot submit a previously shared crop");
    fixture.Workshop.Fire("phone_question_share", new { generation = 1, allowed = true });
    fixture.Workshop.Fire("remote_selection", crop);
    await pending.WaitAsync(TimeSpan.FromSeconds(5));
    Check(fixture.SelectionBody is not null && fixture.PreparedKeys.Count == 1 && ClassroomAgentWorker.Captured.Count == 1,
        "the current phone can finish the original review without re-preparing or re-capturing");
    var finalCount = fixture.Workshop.States.Count();
    fixture.Workshop.Fire("phone_question_share", refresh);
    Check(fixture.Workshop.States.Count() == finalCount, "a completed selection cannot be reopened by a delayed refresh");
}

foreach (var change in new[] { "revoke", "revision", "binding", "cancel" })
{
    await using var fixture = new Fixture { RequireSelection = true };
    ClassroomMathDialogs.WaitForPhone = true;
    fixture.Workshop.WithEpoch = true;
    var pending = fixture.Review.StartAsync(1, JsonSerializer.SerializeToElement(new { allowPhoneQuestion = true }));
    await Wait(() => fixture.Workshop.States.Any(s => s.GetProperty("state").ValueEquals("awaiting_selection")));
    var selection = fixture.Workshop.States.Last();
    var reviewId = selection.GetProperty("reviewId").GetString();
    if (change == "binding") fixture.Binding.BindingVersion++;
    else if (change == "cancel") fixture.Review.Invalidate();
    else fixture.UpdatePolicy(policy => policy.AllowWindowCapture = change != "revoke");
    fixture.Workshop.Fire("phone_question_share", new { generation = 1, reviewId, workItemId = 42 });
    await pending.WaitAsync(TimeSpan.FromSeconds(5));
    Check(selection.GetProperty("preview").ValueKind == JsonValueKind.Object &&
        fixture.Workshop.States.Count(s => s.TryGetProperty("preview", out _)) == 1 && fixture.SelectionBody is null &&
        ClassroomAgentWorker.Captured.Count == 1, "no preview refresh or selection after " + change);
}

await using (var fixture = new Fixture { RequireSelection = true })
{
    ClassroomMathDialogs.Selection = new(0, 0, 1, 1);
    await fixture.StartAsync();
    Check(fixture.Paths.Count(path => path.EndsWith("/selection")) == 1 && fixture.Workshop.Commands.Count(command => command.Type == "freeze_frame") == 1, "selection continues the same review without refreezing");
    Check(fixture.SelectionBody is { } selected && selected.GetProperty("width").GetInt32() == 1 && selected.EnumerateObject().Count() == 4, "selection sends original integer coordinates only");
}

await using (var fixture = new Fixture { RequireSelection = true })
{
    await fixture.StartAsync();
    Check(!fixture.Paths.Any(path => path.EndsWith("/selection")) && !fixture.Workshop.Commands.Any(command => command.Type == "resume") && fixture.Workshop.States.Last().GetProperty("state").GetString() == "cancelled", "cancelled question selection keeps the frozen sheet");
}

await using (var fixture = new Fixture())
{
    ClassroomAgentWorker.QuestionOffset = -3000;
    await fixture.StartAsync();
    Check(!fixture.Paths.Any(path => path.EndsWith("/analyse")) && fixture.Workshop.States.Last().GetProperty("state").GetString() == "error", "mixed-time images are rejected before analysis");
}

await using (var fixture = new Fixture())
{
    var selectedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var capturedAt = selectedAt - 5000;
    fixture.Workshop.FrameCapturedAt = capturedAt;
    var questionCapturedBeforeNetwork = false;
    fixture.Workshop.OnCommand = (command, _) =>
    {
        if (command == "freeze_frame")
            questionCapturedBeforeNetwork = ClassroomAgentWorker.Captured.SequenceEqual(["A"]) && fixture.Paths.IsEmpty;
    };
    fixture.Workshop.Fire("review_requested", new { generation = 7, heldAnswer = new { capturedAt, selectedAt } });
    await Wait(() => fixture.Workshop.States.Any(state => state.GetProperty("state").GetString() is "complete" or "error"));
    Check(fixture.Workshop.States.Last().GetProperty("state").GetString() == "complete", "explicitly held answer can be reviewed after five seconds");
    Check(questionCapturedBeforeNetwork && fixture.RequestedHeldSupport, "current authorized question is captured before school-service preparation");
    Check(fixture.AnalysisBody is { } analysed && analysed.GetProperty("answer").GetProperty("capturedAt").GetInt64() == capturedAt &&
        analysed.GetProperty("heldAnswerSelectedAt").GetInt64() == selectedAt, "held answer retains capture provenance separately from the AI click");
    Check(fixture.Workshop.Commands.Single(command => command.Type == "freeze_frame").Payload.GetProperty("acceptHeldFrame").GetBoolean(),
        "held path explicitly requests its existing frozen frame");
}

await using (var fixture = new Fixture())
{
    ClassroomAgentWorker.Windows = [new("A", "原题A"), new("B", "原题B")];
    ClassroomMathDialogs.Choices.Enqueue("B");
    var selectedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1000;
    await fixture.StartHeldAsync(selectedAt - 5000, selectedAt);
    Check(ClassroomAgentWorker.Captured.SequenceEqual(["B"]) && fixture.AnalysisBody is { } analysed &&
        analysed.GetProperty("heldAnswerSelectedAt").GetInt64() > selectedAt,
        "explicit choice of the question window starts its own two-second pairing window");
}

await using (var fixture = new Fixture { AcceptsHeldAnswer = false })
{
    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    await fixture.StartHeldAsync(now - 100, now);
    Check(!fixture.RequestedHeldSupport && fixture.AnalysisBody is { } analysed && !analysed.TryGetProperty("heldAnswerSelectedAt", out _),
        "a recent held frame still uses the original school-service request shape");
    await fixture.Review.ContinueAsync();
    now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    await fixture.StartHeldAsync(now - 5000, now);
    Check(fixture.RequestedHeldSupport && fixture.Paths.Count(path => path.EndsWith("/analyse")) == 1 &&
        fixture.Workshop.States.Last().GetProperty("message").GetString()!.Contains("更新学校服务", StringComparison.Ordinal),
        "an older school service receives no unsupported analysis and the teacher gets upgrade guidance");
}

await using (var fixture = new Fixture())
{
    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    fixture.Workshop.FrameCapturedAt = now - 5000;
    await fixture.StartAsync();
    Check(fixture.AnalysisBody is null && fixture.Workshop.States.Last().GetProperty("message").GetString()!.Contains("不够新鲜"),
        "an unmarked old frame still fails live freshness checks");
    await fixture.Review.ContinueAsync();
    now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    await fixture.StartHeldAsync(now - 5000, now, now);
    Check(fixture.PreparedKeys.Count == 1 && fixture.AnalysisBody is null &&
        fixture.Workshop.States.Last().GetProperty("message").GetString()!.Contains("定格作答已变化", StringComparison.Ordinal),
        "a different frame cannot replace the explicitly held answer");
    await fixture.Review.ContinueAsync();
    now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    fixture.Workshop.FrameGeneration = 1;
    await fixture.StartHeldAsync(now - 5000, now);
    Check(fixture.PreparedKeys.Count == 1 && fixture.AnalysisBody is null &&
        fixture.Workshop.States.Last().GetProperty("message").GetString()!.Contains("作答画面已变化", StringComparison.Ordinal),
        "an old generation cannot supply a held frame");
}

await using (var fixture = new Fixture())
{
    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    await fixture.StartHeldAsync(now - 7000, now - 2001);
    Check(ClassroomAgentWorker.Observed == 0 && fixture.Paths.IsEmpty, "a delayed held request cannot capture a later question");
    ClassroomAgentWorker.QuestionOffset = 2100;
    now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    await fixture.StartHeldAsync(now - 5000, now);
    Check(fixture.Paths.IsEmpty && !fixture.Workshop.Commands.Any(command => command.Type == "freeze_frame") &&
        fixture.Workshop.States.Last().GetProperty("state").GetString() == "error", "a late question capture never reaches school-service preparation");
}

await using (var fixture = new Fixture())
{
    ClassroomAgentWorker.Windows = [];
    await fixture.StartAsync();
    Check(ClassroomAgentWorker.Observed == 1 && ClassroomAgentWorker.Captured.Count == 0 && fixture.UploadedSingle &&
        !fixture.Workshop.States.Last().GetProperty("hasQuestion").GetBoolean(), "an authorized classroom without a slideshow falls back to the booth frame");
}

await using (var fixture = new Fixture { SupportsSingleImage = false })
{
    fixture.UpdatePolicy(policy => policy.Enabled = false);
    await fixture.StartAsync();
    Check(ClassroomAgentWorker.Observed == 0 && fixture.AnalysisBody is null && fixture.PreparedKeys.Count == 1 &&
        fixture.Workshop.States.Last().GetProperty("message").GetString()!.Contains("更新学校服务"),
        "an older school server receives no single-image upload and the teacher sees upgrade guidance");
}

await using (var fixture = new Fixture { SupportsProcess = true })
{
    fixture.Workshop.IncludeProcess = true;
    ClassroomAgentWorker.Windows = [];
    await fixture.StartAsync();
    var first = fixture.AnalysisBody!.Value;
    var result = fixture.Workshop.States.Last();
    var process = first.GetProperty("process");
    Check(fixture.UploadedSingle && result.GetProperty("processDurationMs").GetInt32() == 9000 &&
        result.GetProperty("hasTranscript").GetBoolean() && fixture.TranscriptCalls == 1, "the advertised server receives a full process and its aligned transcript");
    ClassroomAgentWorker.Windows = [new("A", "课件题图")];
    await fixture.CompareAsync();
    var pair = fixture.AnalysisBody!.Value;
    Check(pair.TryGetProperty("question", out _) && pair.GetProperty("process").GetRawText() == process.GetRawText() &&
        pair.GetProperty("answer").GetRawText() == first.GetProperty("answer").GetRawText() && fixture.TranscriptCalls == 1 &&
        fixture.Workshop.Commands.Count(command => command.Type == "freeze_frame") == 1, "PPT comparison reuses the same answer and process without refreezing or merging audio again");
}

await using (var fixture = new Fixture())
{
    fixture.Workshop.IncludeProcess = true;
    ClassroomAgentWorker.Windows = [];
    await fixture.StartAsync();
    Check(fixture.UploadedSingle && !fixture.AnalysisBody!.Value.TryGetProperty("process", out _) && fixture.TranscriptCalls == 0 &&
        fixture.Workshop.States.Last().GetProperty("state").GetString() == "complete" &&
        !fixture.Workshop.States.Last().TryGetProperty("processDurationMs", out _), "a server without the process capability receives the legacy image request");
}

await using (var fixture = new Fixture { HoldAnalysis = true })
{
    var pending = fixture.StartAsync();
    await Wait(() => fixture.Paths.Any(path => path.EndsWith("/analyse")));
    await fixture.Review.ContinueAsync();
    fixture.ReleaseAnalysis.TrySetResult(); await pending;
    await Wait(() => fixture.Cancellations.Count == 1);
    Check(!fixture.Workshop.States.Any(state => state.GetProperty("state").GetString() == "complete"), "a late analysis cannot overwrite a resumed display");
    fixture.HoldAnalysis = false; await fixture.StartAsync();
    Check(fixture.Workshop.States.Last().GetProperty("state").GetString() == "complete" && fixture.PreparedKeys.Distinct().Count() == 2, "a new generation completes independently after cancellation");
}

await using (var fixture = new Fixture())
{
    var questionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var answerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    ClassroomAgentWorker.WaitForCapture = async token => { questionStarted.TrySetResult(); await release.Task.WaitAsync(token); };
    fixture.Workshop.WaitForFreeze = async token => { answerStarted.TrySetResult(); await release.Task.WaitAsync(token); };
    var pending = fixture.StartAsync();
    try
    {
        await Task.WhenAll(questionStarted.Task, answerStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
        Check(!pending.IsCompleted && fixture.AnalysisBody is null, "both live captures are in flight before either is released");
    }
    finally { release.TrySetResult(); await pending; }
    Check(fixture.Workshop.States.Last().GetProperty("state").GetString() == "complete" && ClassroomAgentWorker.Described == 1,
        "the parallel pair completes with only the final window confirmation");
}

await using (var fixture = new Fixture())
{
    var answerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var answerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    ClassroomAgentWorker.WaitForCapture = async token =>
    {
        await answerStarted.Task.WaitAsync(token);
        throw new InvalidOperationException("放映窗口已变化。");
    };
    fixture.Workshop.WaitForFreeze = async token =>
    {
        answerStarted.TrySetResult();
        try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
        finally { answerCancelled.TrySetResult(); }
    };
    await fixture.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
    Check(answerCancelled.Task.IsCompleted && fixture.AnalysisBody is null &&
        fixture.Workshop.States.Last().GetProperty("message").GetString() == "放映窗口已变化。",
        "a failed window capture cancels the outstanding freeze and retains the original error");
}

await using (var fixture = new Fixture())
{
    await fixture.StartAsync();
    var opened = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    ClassroomMathDialogs.Showing = async (image, token) =>
    {
        Check(image.Width == 1 && image.Height == 1, "the completed review opens its original question image");
        opened.TrySetResult(token);
        try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
        finally { closed.TrySetResult(); }
    };
    fixture.Workshop.Fire("question_requested", new { generation = 1 });
    var dialogToken = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(dialogToken != ClassroomAgentWorker.DescribedToken, "the question viewer has its own lifetime after analysis");
    await fixture.Review.ContinueAsync();
    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(dialogToken.IsCancellationRequested && ClassroomAgentWorker.Resets == 0,
        "resuming closes the local question and leaves an idle worker reusable");
}

foreach (var staleStatus in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
{
    await using var fixture = new Fixture { StaleProofStatus = staleStatus };
    await fixture.StartAsync();
    await fixture.Review.ContinueAsync();
    await fixture.StartAsync();
    Check(fixture.Paths.Count(path => path == "/api/session") == 1, $"same binding reuses the session proof before {(int)staleStatus}");
    await fixture.Review.ContinueAsync();
    fixture.IssuedProof = "rotated-synthetic-csrf";
    await fixture.StartAsync();
    Check(fixture.Paths.Count(path => path == "/api/session") == 2 && fixture.PreparedKeys.Count == 3 &&
        fixture.Workshop.States.Last().GetProperty("state").GetString() == "complete",
        $"HTTP {(int)staleStatus} refreshes a stale cached proof at preparation");
    await fixture.Review.ContinueAsync();
    fixture.Binding.DeviceToken = "replacement-synthetic-token";
    await fixture.StartAsync();
    Check(fixture.Paths.Count(path => path == "/api/session") == 3 && fixture.PreparedKeys.Count == 4,
        "a renewed device binding fetches its own session proof");
    await fixture.Review.ContinueAsync();
    fixture.Binding.BindingVersion++;
    await fixture.StartAsync();
    Check(fixture.Paths.Count(path => path == "/api/session") == 4 && fixture.PreparedKeys.Count == 5,
        "a version-only classroom change refreshes the review proof");
}

foreach (var (status, message) in new[] { (HttpStatusCode.BadGateway, "连接异常"),
    (HttpStatusCode.ServiceUnavailable, "暂不可用"), (HttpStatusCode.GatewayTimeout, "响应超时") })
{
    await using var fixture = new Fixture { AnalysisError = status };
    await fixture.StartAsync();
    Check(fixture.Paths.Count(path => path.EndsWith("/analyse")) == 1 &&
        fixture.Workshop.States.Last().GetProperty("message").GetString()!.Contains(message),
        $"non-JSON HTTP {(int)status} shows its own error without resending images");
}

await using (var fixture = new Fixture())
{
    fixture.Workshop.Fire("review_requested", new { generation = 7 });
    await Wait(() => fixture.Workshop.States.Any(state => state.GetProperty("state").GetString() == "complete"));
    Check(fixture.Workshop.Commands.Where(command => command.Type is "freeze_frame" or "review_state").All(command => command.Payload.GetProperty("generation").GetInt64() == 7), "source generation follows freeze and every display state");
    var commandCount = fixture.Workshop.Commands.Count;
    fixture.Workshop.Fire("resume_requested", new { generation = 6 });
    fixture.Workshop.Fire("review_requested", new { generation = 7 });
    await Task.Delay(40);
    Check(fixture.Workshop.Commands.Count == commandCount && fixture.PreparedKeys.Count == 1, "old source events and duplicate requests cannot replace the current review");
    fixture.Workshop.Fire("resume_requested", new { generation = 8 });
    await Wait(() => fixture.Workshop.Commands.Any(command => command.Type == "resume"));
    Check(fixture.Workshop.Commands.Last(command => command.Type == "resume").Payload.GetProperty("generation").GetInt64() == 8, "resume acknowledges the generation emitted after local clearing");
}

foreach (var code in new[] { "homeroom_teacher_missing", "homeroom_teacher_ambiguous", "classroom_proof_stale", "classroom_binding_invalid" })
{
    await using var fixture = new Fixture { AnalysisError = HttpStatusCode.Unauthorized, ErrorCode = code };
    await fixture.StartAsync();
    Check(fixture.Workshop.Suspended == (code == "classroom_binding_invalid"), "only revoked device binding stops the booth: " + code);
    if (!fixture.Workshop.Suspended)
        Check(fixture.Workshop.States.Last().GetProperty("message").GetString() == "请核对本班班主任设置。", "structured 401 retains the server message");
}

foreach (var choice in new[] { "same", "pinned", "single", "cancel" })
{
    await using var fixture = new Fixture { Modern = true };
    var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    fixture.Workshop.WithEpoch = true;
    fixture.Workshop.Fire("frame_held", new { generation = 1, workItemId = 42L, capturedAt = at });
    await Wait(() => ClassroomAgentWorker.Captured.Count == 1);
    Check(fixture.Paths.IsEmpty, "pinning the authorized page makes no school-service request");
    if (choice != "same")
    {
        ClassroomAgentWorker.Windows = [new("B", "不同的放映")];
        ClassroomMathDialogs.Choices.Enqueue(choice == "cancel" ? null : choice);
    }
    await fixture.StartHeldAsync(at, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    if (choice == "cancel")
    {
        Check(fixture.Paths.IsEmpty && fixture.Workshop.States.Last().GetProperty("state").GetString() == "cancelled", "cancel page choice before charge retains the work");
        continue;
    }
    var body = fixture.AnalysisBody!.Value;
    Check(!body.TryGetProperty("process", out _) && body.GetProperty("speech").GetProperty("segments")[0].GetProperty("phase").GetString() == "frozen",
        "standalone frozen speech works without writing frames");
    var fresh = body.GetProperty("freshness");
    Check(fresh.GetProperty("heldDurationMs").GetInt64() >= 0 && !body.TryGetProperty("heldAnswerSelectedAt", out _) &&
        body.GetProperty("answer").GetProperty("capturedAt").GetInt64() == at, "relative timing preserves original capture time");
    Check(choice == "single" ? fixture.UploadedSingle : fresh.GetProperty("questionCaptureStage").GetString() == "at_freeze" &&
        ClassroomAgentWorker.Captured.All(id => id == "A"), "a different window is not silently substituted: " + choice);
}

Console.WriteLine($"PASS {checks} math review checks");
}
catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }

internal sealed class Fixture : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _server;
    private readonly ConcurrentBag<Task> _handlers = [];
    private readonly ConcurrentDictionary<string, string> _requestVersions = new();
    internal readonly ConcurrentQueue<string> Paths = [], PreparedKeys = [], Cancellations = [];
    internal readonly TaskCompletionSource ReleaseAnalysis = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly ClassroomWorkshopService Workshop = new();
    internal readonly ClassroomMathReview Review;
    internal readonly string SettingsRoot = Directory.CreateTempSubdirectory("iceclass-math-review-").FullName;
    internal ReceiverConfig Binding;
    internal ClassroomAgentPolicy Policy => ClassroomAgentPolicy.LoadFrom(SettingsRoot);
    internal void UpdatePolicy(Action<ClassroomAgentPolicy> change)
    {
        var policy = Policy;
        change(policy);
        policy.SaveLocal(SettingsRoot, Binding);
    }
    private long _generation;
    internal Task StartAsync() => Review.StartAsync(++_generation);
    internal Task CompareAsync() => Review.CompareAsync(_generation);
    internal bool UploadedSingle => AnalysisBody is { } body && body.TryGetProperty("mode", out var mode) && mode.GetString() == "single" &&
        body.TryGetProperty("answer", out _) && !body.TryGetProperty("question", out _);
    internal Task StartHeldAsync(long capturedAt, long selectedAt, long? returnedAt = null)
    {
        Workshop.FrameCapturedAt = returnedAt ?? capturedAt;
        return Review.StartAsync(++_generation, JsonSerializer.SerializeToElement(new { heldAnswer = new { capturedAt, selectedAt } }));
    }
    internal bool WrongResultId, RequireSelection, HoldAnalysis, RequestedHeldSupport;
    internal bool AcceptsHeldAnswer = true, SupportsSingleImage = true;
    internal bool SupportsProcess, Modern;
    internal object? ReviewContextCapability;
    internal Action<JsonObject>? EditResult;
    internal string[] Topics = ["等价变形"];
    internal string Feedback = "等价变形正确。";
    internal string SpeechText = "移项后检查符号";
    internal string? Format;
    internal string? ErrorCode;
    internal int TranscriptCalls, SpeechCalls;
    internal string IssuedProof = "synthetic-csrf";
    internal HttpStatusCode StaleProofStatus = HttpStatusCode.Unauthorized;
    internal HttpStatusCode? AnalysisError;
    internal JsonElement? SelectionBody, AnalysisBody;
    private string _id = "";
    internal Fixture(Action<string, ReceiverConfig>? authorizePpt = null)
    {
        ClassroomAgentWorker.ResetFixture(); ClassroomMathDialogs.ResetFixture();
        using var port = new TcpListener(IPAddress.Loopback, 0); port.Start();
        var endpoint = "http://127.0.0.1:" + ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        _listener.Prefixes.Add(endpoint + "/"); _listener.Start();
        _server = Task.Run(async () => {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); } catch (Exception error) when (error is HttpListenerException or ObjectDisposedException) { break; }
                _handlers.Add(HandleAsync(context));
            }
        });
        Binding = new() { Endpoint = endpoint, DeviceId = "synthetic-device", ClassId = "synthetic-class", DeviceToken = "synthetic-token" };
        var testApplication = Path.Combine(SettingsRoot, "wpp.exe");
        File.Copy(typeof(Fixture).Assembly.Location, testApplication);
        new ClassroomAgentPolicy { Enabled = true, AllowWindowCapture = true, Applications = [testApplication] }.SaveLocal(SettingsRoot, Binding);
        Review = new(Workshop, () => Binding, SettingsRoot, (epoch, start, end, token) =>
        {
            if (end - start != 9000 || epoch != 42) throw new Exception("wrong transcript window");
            TranscriptCalls++;
            return Task.FromResult<ClassroomMathTranscript[]>([new(2300, "两边同时移项")]);
        }, (epoch, _) =>
        {
            SpeechCalls++;
            return Task.FromResult<ClassroomMathSpeech?>(epoch == 42 ? new(3000, [new(1100, SpeechText, true)], false) : null);
        }, authorizePpt);
    }
    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            var path = context.Request.Url!.AbsolutePath; Paths.Enqueue(path);
            if (context.Request.Headers["Authorization"] is not ("Bearer synthetic-token" or "Bearer replacement-synthetic-token") ||
                context.Request.Headers["X-ICeClass-Device"] != "synthetic-device" ||
                context.Request.Headers["X-ICeClass-Class"] is not ("synthetic-class" or "another-class")) throw new Exception("missing device identity");
            using var input = new StreamReader(context.Request.InputStream); var text = await input.ReadToEndAsync();
            using var document = JsonDocument.Parse(text.Length == 0 ? "{}" : text); var body = document.RootElement;
            object response;
            // Cancel is fire-and-forget: it must carry the original request's generation
            // even if the fixture has already received a new binding.
            var expectedVersion = path.EndsWith("/cancel") &&
                _requestVersions.TryGetValue(body.GetProperty("requestKey").GetString()!, out var original)
                ? original : Binding.VersionHeader;
            if (context.Request.Headers["X-ICeClass-Binding"] != expectedVersion)
                throw new Exception("missing or stale review binding generation");
            if (path == "/api/session") response = new { user = new { csrfToken = IssuedProof } };
            else
            {
                var proof = context.Request.Headers["X-CSRF-Token"];
                if (string.IsNullOrEmpty(proof)) throw new Exception("missing csrf");
                if (proof != IssuedProof || path.EndsWith("/analyse") && AnalysisError.HasValue)
                {
                    context.Response.StatusCode = (int)(proof != IssuedProof ? StaleProofStatus : AnalysisError!.Value);
                    context.Response.ContentType = ErrorCode is null ? "text/html" : "application/json";
                    await context.Response.OutputStream.WriteAsync(ErrorCode is null ? "<h1>Fixture response</h1>"u8.ToArray() :
                        JsonSerializer.SerializeToUtf8Bytes(new { code = ErrorCode, error = "请核对本班班主任设置。" }));
                    context.Response.Close();
                    return;
                }
                if (path == "/api/banban/math-reviews")
                {
                    var key = body.GetProperty("requestKey").GetString()!;
                    _requestVersions[key] = expectedVersion;
                    PreparedKeys.Enqueue(key); _id = Guid.NewGuid().ToString("N");
                    RequestedHeldSupport = context.Request.QueryString["heldAnswer"] == "1";
                    var prepared = JsonSerializer.SerializeToNode(new { reviewId = _id, expiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(), quota = new { used = 0 },
                        acceptsHeldAnswer = RequestedHeldSupport && AcceptsHeldAnswer, supportsSingleImage = SupportsSingleImage })!.AsObject();
                    if (SupportsProcess) prepared["supportsProcessReview"] = true;
                    if (Modern) { prepared["supportsRelativeFreshness"] = true; prepared["supportsStandaloneSpeech"] = true; }
                    if (ReviewContextCapability is not null)
                        prepared["supportsReviewContext"] = JsonSerializer.SerializeToNode(ReviewContextCapability);
                    response = prepared;
                }
                else if (path.EndsWith("/cancel")) { Cancellations.Enqueue(body.GetProperty("requestKey").GetString()!); response = new { cancelled = true }; }
                else
                {
                    var id = _id;
                    Format = context.Request.Headers["X-ICeClass-Review-Format"];
                    if (path.EndsWith("/selection")) SelectionBody = body.Clone();
                    if (path.EndsWith("/analyse")) AnalysisBody = body.Clone();
                    if (HoldAnalysis && path.EndsWith("/analyse")) await ReleaseAnalysis.Task;
                    object result = RequireSelection && path.EndsWith("/analyse") ? new { state = "needs_question_selection", reason = "同页多题" }
                        : new { state = "complete", verdict = "correct", strength = Feedback, nextStep = "", knowledgePoints = Topics, observations = new[] { "两边同时减去相同数。" } };
                    if (EditResult is not null)
                    {
                        var edited = JsonSerializer.SerializeToNode(result)!.AsObject();
                        EditResult(edited);
                        result = edited;
                    }
                    response = new { reviewId = WrongResultId ? Guid.NewGuid().ToString("N") : id, result, quota = new { used = 1 } };
                }
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(response); context.Response.ContentType = "application/json"; context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes); context.Response.Close();
        }
        catch (Exception error) when (error is HttpListenerException or IOException or ObjectDisposedException) { }
    }
    public async ValueTask DisposeAsync()
    {
        ReleaseAnalysis.TrySetResult(); Review.Dispose(); await Task.Delay(20); _listener.Close(); await _server; await Task.WhenAll(_handlers);
        Directory.Delete(SettingsRoot, recursive: true);
    }
}

namespace ICeClass.Receiver
{
    internal class ReceiverConfig
    {
        public string Endpoint = "", DeviceId = "", ClassId = "", DeviceToken = "", ClassName = "", DeviceName = "";
        public long BindingVersion;
        internal ReceiverConfig Snapshot() => (ReceiverConfig)MemberwiseClone();
        internal string VersionHeader => BindingVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        internal static bool UsesAcceptanceProfile => false;
        internal static bool TryLoad(out ReceiverConfig config) => throw new NotSupportedException("Use isolated test bindings.");
    }
    internal sealed class IslandLocalSettings { public List<string> AllowedApplications { get; } = []; }
    internal sealed class IslandLocalStore
    {
        internal IslandLocalStore(string root) => throw new NotSupportedException(root);
        internal static string RootFor(ReceiverConfig config) => throw new InvalidOperationException("Review may only use explicitly authorized apps.");
        internal T? Read<T>(string name) => throw new NotSupportedException();
    }
    internal static class AppLog
    {
        internal static void Error(string message, Exception error) => throw new InvalidOperationException(message, error);
        internal static void Info(string message) => throw new NotSupportedException(message);
    }
    internal static class ClassroomAgentService
    {
        internal static string Text(JsonElement args, string name, int max, bool required = true) => throw new NotSupportedException();
    }
    internal record ClassroomQuestionWindow(string Id, string Title);
    internal record ClassroomQuestionSelection(int X, int Y, int Width, int Height);
    internal static class ClassroomMathReviewNotice
    {
        internal static readonly List<string> Messages = [];
        internal static void Show(string message) => Messages.Add(message);
    }
    internal static class ClassroomMathDialogs
    {
        internal static readonly Queue<string?> Choices = new(); internal static int ChoiceCount; internal static ClassroomQuestionSelection? Selection;
        internal static readonly List<(bool Current, bool Unreadable, string[] Alternatives)> Pages = [];
        internal static Action? Choosing, Selecting;
        internal static bool WaitForPhone;
        internal static Func<bool>? Confirming;
        internal static Func<ClassroomMathImage, CancellationToken, Task>? Showing;
        internal static void ResetFixture()
        {
            WaitForPhone = false; Choices.Clear(); Pages.Clear(); ChoiceCount = 0; Selection = null;
            Choosing = Selecting = null; Showing = null; Confirming = null;
            ClassroomMathReviewNotice.Messages.Clear();
        }
        internal static Task<bool> ConfirmPptComparisonAsync(CancellationToken token) => Task.FromResult(Confirming?.Invoke() ?? false);
        internal static Task<string?> ChoosePageAsync(bool currentAvailable, CancellationToken token,
            bool unreadable = false, IReadOnlyList<ClassroomQuestionWindow>? alternatives = null)
        {
            Pages.Add((currentAvailable, unreadable, alternatives?.Select(window => window.Id).ToArray() ?? []));
            Choosing?.Invoke();
            return Task.FromResult(Choices.Dequeue());
        }
        internal static Task<string?> ChooseWindowAsync(IReadOnlyList<ClassroomQuestionWindow> windows, CancellationToken token)
        {
            ChoiceCount++;
            Choosing?.Invoke();
            return Task.FromResult(Choices.TryDequeue(out var choice) ? choice : windows.First().Id);
        }
        internal static Task ShowQuestionAsync(ClassroomMathImage image, CancellationToken token) => Showing?.Invoke(image, token) ?? Task.CompletedTask;
        internal static Task<ClassroomQuestionSelection?> SelectQuestionAsync(ClassroomMathImage image, CancellationToken token)
        {
            Selecting?.Invoke();
            if (WaitForPhone) return new TaskCompletionSource<ClassroomQuestionSelection?>().Task.WaitAsync(token);
            return Task.FromResult(Selection);
        }
    }
    internal sealed record ClassroomPluginMessage(JsonElement Payload);
    internal class ClassroomWorkshopService
    {
        internal event Action<string, JsonElement>? ActionRequested;
        internal event Action? ReviewInvalidated;
        internal readonly List<(string Type, JsonElement Payload)> Commands = [];
        internal Action<string, JsonElement>? OnCommand;
        internal Action<JsonObject>? EditFrame;
        internal Func<CancellationToken, Task>? WaitForFreeze;
        internal Func<string, Task>? WaitForStateAck;
        internal long? FrameCapturedAt, FrameGeneration;
        internal bool IncludeProcess, WithEpoch, Suspended;
        internal IEnumerable<JsonElement> States => Commands.Where(command => command.Type == "review_state").Select(command => command.Payload);
        internal bool IsRunning => true;
        internal void Fire(string type, object payload) => ActionRequested?.Invoke(type, JsonSerializer.SerializeToElement(payload));
        internal async Task<ClassroomPluginMessage> CommandAsync(string type, object payload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var data = JsonSerializer.SerializeToElement(payload);
            Commands.Add((type, data));
            OnCommand?.Invoke(type, data);
            if (type == "review_state" && WaitForStateAck is { } ack) await ack(data.GetProperty("state").GetString()!);
            if (type == "freeze_frame" && WaitForFreeze is { } wait) await wait(token);
            var frame = JsonSerializer.SerializeToNode(ClassroomAgentWorker.Image())!.AsObject();
            if (data.TryGetProperty("generation", out var generation)) frame["generation"] = FrameGeneration ?? generation.GetInt64();
            if (FrameCapturedAt is { } capturedAt) frame["capturedAt"] = capturedAt;
            if (WithEpoch) frame["processEpoch"] = 42L;
            if (IncludeProcess)
            {
                using var bitmap = new SkiaSharp.SKBitmap(10, 8);
                bitmap.Erase(SkiaSharp.SKColors.White);
                using var jpeg = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 80);
                var time = frame["capturedAt"]!.GetValue<long>();
                frame["process"] = JsonSerializer.SerializeToNode(new { durationMs = 9000, frames = new[] {
                    new { dataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg.ToArray()), width = 10, height = 8, capturedAt = time - 9000 }
                }, pauses = new[] { new { startMs = 0, endMs = 8000 } } });
                frame["processEpoch"] = 42L;
            }
            if (type == "freeze_frame") EditFrame?.Invoke(frame);
            return new ClassroomPluginMessage(JsonSerializer.SerializeToElement(frame));
        }
        internal void Suspend() { Suspended = true; ReviewInvalidated?.Invoke(); }
    }
    internal sealed partial class ClassroomAgentWindows
    {
        internal static JsonObject SolidSlide(CancellationToken token)
        {
            using var bitmap = new SkiaSharp.SKBitmap(64, 32);
            bitmap.Erase(SkiaSharp.SKColors.White);
            return EncodeMathPage(bitmap.GetPixels(), 64, 32, token);
        }
    }
    internal class ClassroomAgentWorker
    {
        internal static ClassroomQuestionWindow[] Windows = [];
        internal static readonly List<string> Captured = [];
        internal static int QuestionOffset, Observed, Described, Resets;
        internal static CancellationToken DescribedToken;
        internal static Action<int>? OnDescribe;
        internal static Func<CancellationToken, Task>? WaitForCapture;
        internal static Func<CancellationToken, JsonObject>? Slide;
        internal static void ResetFixture()
        {
            Windows = [new("A", "原题A")]; Captured.Clear(); QuestionOffset = Observed = Described = Resets = 0; OnDescribe = null;
            WaitForCapture = null; Slide = null;
        }
        internal static object Image(int offset = 0) => new { dataUrl = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWQ0AAAAASUVORK5CYII=", width = 1, height = 1, capturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + offset };
        internal Task<JsonObject> MathWindowsAsync(IReadOnlyList<AgentApplication> apps, string consentBinding, Guid consentRevision, CancellationToken token)
        {
            Observed++;
            return Task.FromResult(JsonSerializer.SerializeToNode(new
            {
                windows = (apps.Count == 0 ? [] : Windows).Select(window => new { id = window.Id, title = window.Title })
            })!.AsObject());
        }
        internal async Task<JsonObject> MathCaptureAsync(string id, IReadOnlyList<AgentApplication> apps, CancellationToken token, Action? onAuthorized = null)
        {
            CheckTarget(id, apps, token);
            onAuthorized?.Invoke();
            if (WaitForCapture is { } wait) await wait(token);
            CheckTarget(id, apps, token);
            Captured.Add(id);
            return Slide?.Invoke(token) ?? JsonSerializer.SerializeToNode(Image(QuestionOffset))!.AsObject();
        }
        internal Task<JsonObject> OperateAsync(string action, JsonElement args, IReadOnlyList<AgentApplication> apps, CancellationToken token)
        {
            if (action != "describe_capture_target") throw new NotSupportedException(action);
            var window = CheckTarget(args.GetProperty("targetId").GetString(), apps, token);
            Described++;
            DescribedToken = token;
            OnDescribe?.Invoke(Described);
            return Task.FromResult(new JsonObject { ["label"] = window.Title });
        }
        private static ClassroomQuestionWindow CheckTarget(string? id, IReadOnlyList<AgentApplication> apps, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (apps.Count != 0 && Windows.SingleOrDefault(window => window.Id == id) is { } target) return target;
            throw new InvalidOperationException("The selected window is no longer available or authorized.");
        }
        internal void Reset() { Resets++; }
    }
}
