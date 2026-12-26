using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ICeClass.VideoBooth.Transport;

namespace ICeClass.Receiver;

/// <summary>Reviews the frozen booth frame with an optional, explicitly authorized presentation image.</summary>
internal sealed class ClassroomMathReview : IDisposable
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2) }) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly JsonSerializerOptions RequestJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly ClassroomWorkshopService _workshop;
    private readonly Func<ReceiverConfig?> _binding;
    private readonly string _policyRoot;
    private readonly Action<string, ReceiverConfig> _authorizePpt;
    private readonly Func<long, long, long, CancellationToken, Task<ClassroomMathTranscript[]>>? _transcript;
    private readonly Func<long, CancellationToken, Task<ClassroomMathSpeech?>>? _speech;
    private sealed record PinnedPage(string Target, ClassroomMathImage Image, long Gap, Guid Revision);
    private sealed record HeldWork(long Epoch, long CapturedAt, long Tick, ReceiverConfig Binding,
        CancellationTokenSource Cancel, Task<(PinnedPage? Page, bool NoPresentation)> Presentation);
    private HeldWork? _held;
    private readonly ClassroomAgentWorker _windows = new();
    private Review? _current;
    private SessionProof? _session;
    private ClassroomMathImage? _question;
    private (string Id, Guid Revision)? _chosenTarget;
    private long _generation;
    private long _pluginGeneration;
    private bool _disposed;
    private sealed record SessionProof(ReceiverConfig Binding, string Csrf);
    private sealed record FrozenInput(ClassroomMathAnswer Answer, ReviewFrameContext Context)
    {
        internal ClassroomMathTranscript[]? Transcript;
        internal ClassroomMathSpeech? Speech;
        internal bool SpeechRead;
    }
    private enum SingleResultState { None, Published, Acknowledged }
    private enum ReviewIntent { Automatic, PendingOptions, ComparePpt }
    private sealed class Review(long generation, long pluginGeneration, ReceiverConfig binding)
    {
        internal readonly long Generation = generation;
        internal readonly long PluginGeneration = pluginGeneration;
        internal readonly ReceiverConfig Binding = binding;
        internal readonly string RequestKey = Guid.NewGuid().ToString("N");
        internal CancellationTokenSource? Lifetime = new();
        internal CancellationTokenSource? QuestionDialog;
        internal Guid? ConsentRevision;
        internal SingleResultState SingleResult;
        internal Dictionary<string, object>? SingleFeedback;
        internal FrozenInput? Frozen;
        internal bool SupportsContext, SupportsProcess, SupportsSpeech, Relative, SpeechSent, AllowPhoneQuestion, ExtendedFeedback;
        internal ReviewIntent Intent;
        internal bool ExplicitComparison => Intent == ReviewIntent.ComparePpt;
        internal bool RetryReady;
        internal long ActionTick = Environment.TickCount64;
        internal long AnswerTick, QuestionTick;
        internal bool ConfirmedPinned;
        internal HeldWork? Work;
        internal PinnedPage? Page;
        internal TaskCompletionSource<ClassroomQuestionSelection?>? RemoteChoice;
        internal bool ProcessSent;
        internal SessionProof? Session;
        internal string? ReviewId;
        internal bool PrepareRequested;
        internal int CancelSent;
    }
    internal ClassroomMathReview(ClassroomWorkshopService workshop, Func<ReceiverConfig?> binding, string? policyRoot = null,
        Func<long, long, long, CancellationToken, Task<ClassroomMathTranscript[]>>? transcript = null,
        Func<long, CancellationToken, Task<ClassroomMathSpeech?>>? speech = null,
        Action<string, ReceiverConfig>? authorizePpt = null)
    {
        _workshop = workshop; _binding = binding;
        _policyRoot = policyRoot ?? ClassroomAgentPolicy.Root;
        _authorizePpt = authorizePpt ?? ClassroomAgentPolicy.AuthorizeBoothReview;
        _transcript = transcript; _speech = speech;
        workshop.ActionRequested += ActionRequested;
        workshop.ReviewInvalidated += EndSession;
    }
    private async void ActionRequested(string action, JsonElement payload)
    {
        try
        {
            if (action == "open_workshop") return;
            if (!payload.TryGetProperty("generation", out var source) || !source.TryGetInt64(out var generation) ||
                generation is <= 0 or > 9007199254740991) return;
            if (generation < _pluginGeneration) return;
            if (action == "frame_released") { ReleaseWork(); Invalidate(); return; }
            if (action == "frame_held")
            {
                var epoch = payload.GetProperty("workItemId").GetInt64();
                var time = payload.GetProperty("capturedAt").GetInt64();
                if (epoch is <= 0 or > 9007199254740991 || time is <= 0 or > 9007199254740991 ||
                    Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - time) > 2000 || _binding()?.Snapshot() is not { } binding) return;
                ReleaseWork();
                if (_current is not null) Invalidate();
                var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var tick = Environment.TickCount64;
                _held = new(epoch, time, tick, binding, cancel, PinPageAsync(binding, tick, cancel.Token));
                return;
            }
            if (action == "ppt_authorize")
            {
                if (payload.EnumerateObject().Count() != 1) return;
                var owner = _generation;
                try
                {
                    if (_binding()?.Snapshot() is { } original)
                        await ConfirmPptAuthorizationAsync(original, CancellationToken.None);
                    else ClassroomMathReviewNotice.Show("请先绑定教室，再授权共享课件。");
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    if (!_disposed && _workshop.IsRunning && owner == _generation)
                        ClassroomMathReviewNotice.Show(error is PptAuthorizationException ? error.Message :
                            "课件共享授权未完成，请核对教室绑定后重试。");
                }
                return;
            }
            if (action == "phone_question_share")
            {
                if (_current is not { } owner || owner.PluginGeneration != generation) return;
                if (payload.TryGetProperty("allowed", out var allowed))
                {
                    if (payload.EnumerateObject().Count() != 2) return;
                    owner.AllowPhoneQuestion = allowed.ValueKind == JsonValueKind.True;
                }
                else if (!owner.AllowPhoneQuestion || payload.EnumerateObject().Count() != 3 ||
                    !payload.TryGetProperty("reviewId", out var id) || id.GetString() != owner.ReviewId ||
                    !payload.TryGetProperty("workItemId", out var work) || !work.TryGetInt64(out var epoch) ||
                    epoch <= 0 || owner.Frozen?.Answer.ProcessEpoch != epoch) return;
                if (owner.AllowPhoneQuestion && owner.RemoteChoice is { Task.IsCompleted: false } && _question is { } question)
                {
                    RequireWindowSharing(owner, owner.Lifetime!.Token);
                    await ShowSelectionAsync(owner, question);
                }
                return;
            }
            if (action == "remote_selection")
            {
                if (_current is not { RemoteChoice: { } choice, AllowPhoneQuestion: true } owner || owner.PluginGeneration != generation ||
                    owner.ReviewId != payload.GetProperty("reviewId").GetString() || _question is not { } page) return;
                RequireWindowSharing(owner, owner.Lifetime!.Token);
                var x = payload.GetProperty("x").GetInt32(); var y = payload.GetProperty("y").GetInt32();
                var w = payload.GetProperty("width").GetInt32(); var h = payload.GetProperty("height").GetInt32();
                if (x >= 0 && y >= 0 && w > 0 && h > 0 && w <= page.Width - x && h <= page.Height - y)
                    choice.TrySetResult(new(x, y, w, h));
                return;
            }
            if (action is "question_requested" or "compare_review_requested")
            {
                if (_current?.PluginGeneration != generation || payload.EnumerateObject().Count() != 1) return;
            }
            else
            {
                if (generation <= _pluginGeneration) return;
                _pluginGeneration = generation;
            }
            switch (action)
            {
                case "review_requested": await StartAsync(generation, payload); break;
                case "compare_review_requested": await CompareAsync(generation); break;
                case "resume_requested": await ContinueAsync(generation); break;
                case "review_invalidated": Invalidate(); break;
                case "question_requested":
                    if (_question is { } image && _current is { QuestionDialog: null } current)
                    {
                        RequireWindowSharing(current, CancellationToken.None);
                        using var dialog = new CancellationTokenSource();
                        current.QuestionDialog = dialog;
                        try { await ClassroomMathDialogs.ShowQuestionAsync(image, dialog.Token); }
                        finally { current.QuestionDialog = null; }
                    }
                    break;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { /* A disconnect cannot publish an old result. */ }
    }

    private void ReleaseWork()
    {
        var old = _held; _held = null;
        old?.Cancel.Cancel(); old?.Cancel.Dispose();
    }

    private async Task<(PinnedPage? Page, bool NoPresentation)> PinPageAsync(ReceiverConfig binding, long tick, CancellationToken token)
    {
        try
        {
            var policy = ClassroomAgentPolicy.LoadForMathReview(_policyRoot, binding);
            if (!policy.CanShareWindows(binding)) return (null, true);
            var apps = PresentationApplications(policy);
            if (apps.Length == 0) return (null, true);
            var targets = await _windows.MathWindowsAsync(apps, policy.ConsentBinding!, policy.ConsentRevision, token);
            token.ThrowIfCancellationRequested();
            var ids = targets["windows"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()).ToArray();
            var remembered = RememberedTarget(policy.ConsentRevision, ids);
            var target = ids.Length == 1 ? ids[0] : remembered;
            // Multiple candidates still require a choice. A later slideshow cannot be the page of a slide-free freeze.
            if (target is null) return (null, ids.Length == 0);
            var capture = new Review(0, 0, binding) { ConsentRevision = policy.ConsentRevision };
            using var lifetime = capture.Lifetime;
            var image = await CaptureQuestionAsync(capture, target, apps, token);
            var gap = Environment.TickCount64 - tick;
            return (gap <= 2000 ? new(target, image, gap, policy.ConsentRevision) : null, false);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return (null, false); }
    }

    private bool Current(Review review) => !_disposed && ReferenceEquals(_current, review) && review.Generation == _generation;
    private string? RememberedTarget(Guid revision, IEnumerable<string> candidates)
    {
        if (_chosenTarget is not { } chosen) return null;
        if (chosen.Revision == revision && candidates.Contains(chosen.Id, StringComparer.Ordinal)) return chosen.Id;
        _chosenTarget = null;
        return null;
    }
    internal static bool SameBinding(ReceiverConfig expected, ReceiverConfig? current) => current is not null &&
        expected.Endpoint.TrimEnd('/') == current.Endpoint.TrimEnd('/') && expected.DeviceId == current.DeviceId &&
        expected.ClassId == current.ClassId && expected.DeviceToken == current.DeviceToken &&
        expected.BindingVersion == current.BindingVersion;

    private ReceiverConfig RequireBinding(Review review, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var binding = _binding();
        if (!SameBinding(review.Binding, binding) || string.IsNullOrWhiteSpace(review.Binding.DeviceToken))
        {
            if (_session is { } session && !SameBinding(session.Binding, binding)) _session = null;
            throw new InvalidOperationException("教室绑定已变化，请重新开始点评。");
        }
        return binding!;
    }

    private void RequireWindowSharing(Review review, CancellationToken token)
    {
        var binding = RequireBinding(review, token);
        var policy = ClassroomAgentPolicy.LoadForMathReview(_policyRoot, binding);
        policy.RequireWindowSharing(binding);
        if (review.ConsentRevision != policy.ConsentRevision)
            throw new InvalidOperationException("本机授权已变化，请重新开始点评。");
    }

    private void RequireReviewAuthorization(Review review, CancellationToken token)
    {
        if (review.ConsentRevision.HasValue) RequireWindowSharing(review, token);
        else RequireBinding(review, token);
    }

    private static AgentApplication[] PresentationApplications(ClassroomAgentPolicy policy) => policy.AuthorizedApplications()
        .Where(ClassroomAgentWindows.IsMathPresentationApplication).ToArray();

    private async Task<ClassroomMathImage> CaptureAnswerAsync(Review review, ClassroomMathHeldAnswer? held, CancellationToken token)
    {
        if (held is { } cached && review.Frozen is { Answer: var frozen })
        {
            RequireReviewAuthorization(review, token);
            if (frozen.Image.CapturedAt != cached.CapturedAt) throw new InvalidDataException("定格作答已变化，请重新定格后点评。");
            return frozen.Image;
        }
        review.Frozen = await ReadAnswerAsync(review, held, token);
        return review.Frozen.Answer.Image;
    }

    private async Task<FrozenInput> ReadAnswerAsync(Review review, ClassroomMathHeldAnswer? held, CancellationToken token)
    {
        RequireReviewAuthorization(review, token);
        object request = held.HasValue
            ? new { generation = review.PluginGeneration, acceptHeldFrame = true, supportsReviewContext = true }
            : new { generation = review.PluginGeneration, supportsReviewContext = true };
        var captured = await _workshop.CommandAsync("freeze_frame", request, token);
        review.AnswerTick = Environment.TickCount64;
        RequireReviewAuthorization(review, token);
        if (!captured.Payload.TryGetProperty("generation", out var frameGeneration) ||
            !frameGeneration.TryGetInt64(out var sourceGeneration) || sourceGeneration != review.PluginGeneration)
            throw new InvalidDataException("作答画面已变化，请继续展示后重新点评。");
        var frozenAnswer = ClassroomMathAnswer.FromPayload(captured.Payload);
        var answer = frozenAnswer.Image;
        if (review.Work is { } work && work.Epoch != frozenAnswer.ProcessEpoch)
            throw new InvalidDataException("作业已更换，请重新定格。");
        if (held is { } selected && answer.CapturedAt != selected.CapturedAt)
            throw new InvalidDataException("定格作答已变化，请重新定格后点评。");
        if (!held.HasValue && Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - answer.CapturedAt) > 2000)
            throw new InvalidOperationException("视频画面不够新鲜，请恢复画面后继续展示再点评。");
        var context = ReviewFrameContext.Parse(captured.Payload, allowLegacyOrientation: true);
        return new(frozenAnswer, context);
    }

    private async Task AddFrozenInputsAsync(Review review, Dictionary<string, object> images, CancellationToken token)
    {
        RequireReviewAuthorization(review, token);
        if (review.Frozen is not { Answer: var frozen } input) throw new InvalidDataException("作答画面已变化，请重新定格。");
        if (review.Work is { } work && work.Epoch != frozen.ProcessEpoch)
            throw new InvalidDataException("作业已更换，请重新定格。");
        input.Context.AddTo(images, review.SupportsContext);
        if (review.SupportsSpeech && _speech is not null && frozen.ProcessEpoch > 0 && !input.SpeechRead)
        {
            input.Speech = await _speech(frozen.ProcessEpoch, token);
            input.SpeechRead = true;
        }
        if (review.SupportsSpeech && input.Speech is { Segments.Length: > 0 } speech)
        {
            images["speech"] = new { durationMs = speech.DurationMs, truncated = speech.Truncated,
                segments = speech.Segments.Select(item => new { offsetMs = item.OffsetMs, text = item.Text,
                    phase = item.Frozen ? "frozen" : "live" }).ToArray() };
            review.SpeechSent = true;
        }
        if (review.SupportsProcess && frozen.Process is { } process)
        {
            if (!review.SupportsSpeech && input.Transcript is null)
            {
                var answerAt = frozen.Image.CapturedAt;
                input.Transcript = _transcript is null ? [] :
                    await _transcript(frozen.ProcessEpoch, answerAt - process.DurationMs, answerAt, token);
            }
            images["process"] = new { durationMs = process.DurationMs, frames = process.Frames, pauses = process.Pauses,
                transcript = review.SupportsSpeech ? [] : (input.Transcript ?? []).Select(segment => segment.Payload()).ToArray() };
            review.ProcessSent = true;
        }
        token.ThrowIfCancellationRequested();
    }

    private static void AddFreshness(Review review, Dictionary<string, object> images,
        ClassroomMathHeldAnswer? held, ClassroomMathImage? question = null)
    {
        if (!review.Relative) return;
        images.Remove("heldAnswerSelectedAt");
        var age = new Dictionary<string, object>();
        var now = Environment.TickCount64;
        if (held is { } selected)
        {
            var duration = review.Work is { } work ? review.ActionTick - work.Tick : selected.SelectedAt - selected.CapturedAt;
            if (duration is < 0 or > 900000) throw new InvalidOperationException("定格已超过 15 分钟，请重新定格。");
            age["heldDurationMs"] = duration;
            age["actionAgeMs"] = now - review.ActionTick;
        }
        else age["answerAgeMs"] = now - review.AnswerTick;
        if (question is not null)
        {
            var gap = review.Page?.Gap ?? Math.Abs(review.QuestionTick - (held.HasValue ? review.ActionTick : review.AnswerTick));
            if (gap > 2000) throw new InvalidOperationException("两次取图间隔过长，请重新点评。");
            age["pairGapMs"] = gap;
            age["questionCaptureStage"] = review.Page is null ? "at_review" : "at_freeze";
        }
        images["freshness"] = age;
    }

    private async Task<ClassroomMathImage> CaptureQuestionAsync(Review review, string targetId, IReadOnlyList<AgentApplication> apps,
        CancellationToken token, Action? onAuthorized = null) =>
        await ReadQuestionPageAsync(review, targetId, apps, token, onAuthorized) ??
            throw new InvalidOperationException("放映窗口未返回可读的题目画面，请检查放映后重试。");

    private async Task<ClassroomMathImage?> ReadQuestionPageAsync(Review review, string targetId, IReadOnlyList<AgentApplication> apps,
        CancellationToken token, Action? onAuthorized = null)
    {
        RequireWindowSharing(review, token);
        var payload = await _windows.MathCaptureAsync(targetId, apps, token, onAuthorized);
        review.QuestionTick = Environment.TickCount64;
        RequireWindowSharing(review, token);
        if (payload.Count == 1 && payload["unreadable"]?.GetValue<bool>() == true) return null;
        return ClassroomMathImage.FromPayload(payload);
    }

    private async Task<(ClassroomMathImage Question, ClassroomMathImage Answer)> CaptureLivePairAsync(Review review, string targetId,
        IReadOnlyList<AgentApplication> apps, CancellationToken token)
    {
        using var pair = CancellationTokenSource.CreateLinkedTokenSource(token);
        var authorized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var question = CaptureQuestionAsync(review, targetId, apps, pair.Token, () => authorized.TrySetResult());
        // A failed target check must not freeze the display. Once authorized, PrintWindow and freeze can overlap.
        if (await Task.WhenAny(authorized.Task, question) == question) await question;
        var answer = CaptureAnswerAsync(review, null, pair.Token);
        try
        {
            var first = await Task.WhenAny(question, answer);
            await first;
            return (await question, await answer);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            pair.Cancel();
            try { await Task.WhenAll(question, answer); }
            catch (Exception sibling) when (sibling is not OutOfMemoryException) { }
            throw;
        }
    }

    private async Task LoadSessionAsync(Review review, CancellationToken token)
    {
        var session = await Request(review, "/api/session", null, token, 10);
        RequireReviewAuthorization(review, token);
        var proof = session.GetProperty("user").GetProperty("csrfToken").GetString();
        if (string.IsNullOrWhiteSpace(proof)) throw new InvalidOperationException("教室身份未就绪，请检查连接。");
        review.Session = _session = new(review.Binding, proof);
    }

    private async Task PrepareAsync(Review review, bool requireHeldSupport, CancellationToken token, bool single = false)
    {
        RequireReviewAuthorization(review, token);
        var cached = _session is { } session && SameBinding(session.Binding, review.Binding);
        if (cached) review.Session = _session;
        else
        {
            _session = null;
            await LoadSessionAsync(review, token);
        }
        var path = requireHeldSupport ? "/api/banban/math-reviews?heldAnswer=1" : "/api/banban/math-reviews";
        Task<JsonElement> Prepare() => Request(review, path, new { requestKey = review.RequestKey }, token, 15, () =>
        {
            RequireReviewAuthorization(review, token);
            review.PrepareRequested = true;
        });
        JsonElement prepared;
        try { prepared = await Prepare(); }
        catch (ReviewRequestException error) when (error.Code == "classroom_proof_stale" || (cached && error.Code is null && error.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        {
            // Preparing is idempotent and does not charge. An old teacher proof can be refreshed once.
            review.Session = null;
            RequireReviewAuthorization(review, token);
            await LoadSessionAsync(review, token);
            prepared = await Prepare();
        }
        review.ReviewId = prepared.GetProperty("reviewId").GetString();
        if (!Guid.TryParseExact(review.ReviewId, "N", out _)) throw new InvalidDataException("点评会话编号无效，请重新开始。");
        if (requireHeldSupport && (!prepared.TryGetProperty("acceptsHeldAnswer", out var accepts) || accepts.ValueKind != JsonValueKind.True))
            throw new InvalidOperationException("当前学校服务暂不支持长时间定格点评，请更新学校服务后重试。");
        if (single && (!prepared.TryGetProperty("supportsSingleImage", out var supported) || supported.ValueKind != JsonValueKind.True))
            throw new InvalidOperationException("当前学校服务暂不支持展台单图点评，请更新学校服务后重试。");
        review.Relative = prepared.TryGetProperty("supportsRelativeFreshness", out var relative) && relative.ValueKind == JsonValueKind.True;
        review.SupportsContext = prepared.TryGetProperty("supportsReviewContext", out var context) &&
            context.ValueKind == JsonValueKind.True && prepared.EnumerateObject().Count(field => field.NameEquals("supportsReviewContext")) == 1;
        review.SupportsSpeech = prepared.TryGetProperty("supportsStandaloneSpeech", out var speech) && speech.ValueKind == JsonValueKind.True;
        review.SupportsProcess = prepared.TryGetProperty("supportsProcessReview", out var process) && process.ValueKind == JsonValueKind.True;
        token.ThrowIfCancellationRequested();
        review.Lifetime!.CancelAfter(TimeSpan.FromMinutes(5));
    }

    internal Task StartAsync(long pluginGeneration, JsonElement? request = null) => StartReviewAsync(pluginGeneration, request);

    private sealed class PptAuthorizationException(string message) : InvalidOperationException(message);

    private async Task<bool> ConfirmPptAuthorizationAsync(ReceiverConfig original, CancellationToken token)
    {
        var owner = _generation;
        if (!await ClassroomMathDialogs.ConfirmPptComparisonAsync(token) || _disposed ||
            !_workshop.IsRunning || owner != _generation) return false;
        token.ThrowIfCancellationRequested();
        if (!SameBinding(original, _binding()))
            throw new InvalidOperationException("教室绑定已变化，请重新开始点评。");
        try { _authorizePpt(_policyRoot, original); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Never include local paths or a raw storage exception in the notice or IPC response.
            throw new PptAuthorizationException(error switch
            {
                InvalidOperationException => "未找到可共享的 WPS 演示或 PowerPoint。请安装或打开课件后重试。",
                IOException or UnauthorizedAccessException => "本机未能保存课件共享授权。请检查可用空间和写入权限后重试。",
                _ => "课件共享授权未完成，请检查本机设置后重试。"
            });
        }
        return true;
    }

    internal async Task CompareAsync(long pluginGeneration)
    {
        if (_current is not { QuestionDialog: null, SingleResult: not SingleResultState.None, Frozen: { } input } previous ||
            previous.PluginGeneration != pluginGeneration || !Current(previous)) return;
        // A comparison from the completed view proves that the booth received the result, even before its ACK.
        previous.SingleResult = SingleResultState.Acknowledged;
        using var confirmation = new CancellationTokenSource();
        previous.QuestionDialog = confirmation;
        try
        {
            var binding = RequireBinding(previous, confirmation.Token);
            var policy = ClassroomAgentPolicy.LoadForMathReview(_policyRoot, binding);
            if (!policy.CanShareWindows(binding) || PresentationApplications(policy).Length == 0)
            {
                if (!await ConfirmPptAuthorizationAsync(previous.Binding, confirmation.Token)) return;
            }
            if (!Current(previous)) return;
            previous.QuestionDialog = null;
            var held = new { capturedAt = input.Answer.Image.CapturedAt, selectedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            await StartReviewAsync(pluginGeneration, JsonSerializer.SerializeToElement(new {
                heldAnswer = held, allowPhoneQuestion = previous.AllowPhoneQuestion,
                reviewFormat = previous.ExtendedFeedback ? 2 : 1 }), compare: true);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!Current(previous)) return;
            if (error is PptAuthorizationException)
            {
                // The completed view still allows adding samples unless it already compares work.
                previous.Intent = input.Context.Comparisons is null ? ReviewIntent.PendingOptions : ReviewIntent.ComparePpt;
                previous.RetryReady = true;
                ClassroomMathReviewNotice.Show(error.Message);
            }
            else
            {
                previous.Intent = ReviewIntent.ComparePpt;
                await ReportError(previous, error);
            }
        }
        finally { previous.QuestionDialog = null; }
    }

    private async Task StartReviewAsync(long pluginGeneration, JsonElement? request, bool compare = false)
    {
        if (_disposed || pluginGeneration is <= 0 or > 9007199254740991 || pluginGeneration < _pluginGeneration) return;
        _pluginGeneration = pluginGeneration;
        var previous = _current;
        var retrySource = compare || previous is { RetryReady: true } ? previous : null;
        var intent = compare ? ReviewIntent.ComparePpt : retrySource?.Intent ?? ReviewIntent.Automatic;
        var requiresOriginal = intent != ReviewIntent.Automatic;
        var previousAnswer = retrySource?.Frozen;
        var completedSingle = compare ? previous?.SingleFeedback : null;
        if (_current is { } current)
        {
            if (current.PluginGeneration == pluginGeneration && !compare) return;
            Invalidate();
        }
        var binding = requiresOriginal ? previous?.Binding : _binding();
        if (binding is null) return;
        var review = new Review(++_generation, pluginGeneration, binding.Snapshot())
        {
            Intent = intent,
            Frozen = requiresOriginal ? previousAnswer : null
        };
        _current = review;
        var lifetime = review.Lifetime!;
        var token = lifetime.Token;
        try
        {
            if (request is { } metadata) ReviewFrameContext.CheckRequest(metadata);
            RequireBinding(review, token);
            review.AllowPhoneQuestion = request is { } original && original.TryGetProperty("allowPhoneQuestion", out var allow) && allow.ValueKind == JsonValueKind.True;
            review.ExtendedFeedback = request is { } source && source.TryGetProperty("reviewFormat", out var format)
                && format.ValueKind == JsonValueKind.Number && format.TryGetInt32(out var revision) && revision == 2;
            var held = ClassroomMathHeldAnswer.FromRequest(request);
            // An invalid or delayed retry must not turn a PPT comparison into another single-image charge.
            if (requiresOriginal && (held is null || previousAnswer?.Answer.Image.CapturedAt != held.Value.CapturedAt))
                throw new InvalidDataException("作答画面已变化，请重新定格。");
            if (held is { } retry && previous is not null && previousAnswer?.Answer.Image.CapturedAt == retry.CapturedAt)
            {
                if (!SameBinding(previous.Binding, review.Binding))
                    throw new InvalidOperationException("教室绑定已变化，请重新定格后点评。");
                review.Frozen = previousAnswer;
            }
            held?.RequireRecentSelection(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var noPresentation = false;
            if (held is { } fixedAnswer && _held is { } work)
            {
                if (work.CapturedAt != fixedAnswer.CapturedAt) throw new InvalidDataException("定格作答已变化，请重新定格后点评。");
                if (!SameBinding(work.Binding, review.Binding)) throw new InvalidOperationException("教室绑定已变化，请重新定格后点评。");
                review.Work = work;
                (review.Page, noPresentation) = await work.Presentation.WaitAsync(token);
            }
            // An error clears the displayed result, but cannot resolve which comparison the teacher chose.
            // Keep the intent pending across retries until the booth confirms the same frozen work.
            if (review.Intent == ReviewIntent.PendingOptions)
            {
                var selectedInput = await ReadAnswerAsync(review, held, token);
                if (previousAnswer is null || selectedInput.Answer.Image != previousAnswer.Answer.Image ||
                    selectedInput.Answer.ProcessEpoch != previousAnswer.Answer.ProcessEpoch)
                    throw new InvalidDataException("定格作答已变化，请重新定格后点评。");
                if (selectedInput.Context.Comparisons is null) review.Intent = ReviewIntent.ComparePpt;
                else
                {
                    review.Frozen = previousAnswer with { Context = selectedInput.Context };
                    review.Intent = ReviewIntent.Automatic;
                }
            }
            var currentBinding = RequireBinding(review, token);
            var policy = ClassroomAgentPolicy.LoadForMathReview(_policyRoot, currentBinding);
            if (review.ExplicitComparison && !compare &&
                (!policy.CanShareWindows(currentBinding) || PresentationApplications(policy).Length == 0))
            {
                if (!await ConfirmPptAuthorizationAsync(review.Binding, token))
                {
                    await CancelToFrozenAsync(review);
                    return;
                }
                currentBinding = RequireBinding(review, token);
                policy = ClassroomAgentPolicy.LoadForMathReview(_policyRoot, currentBinding);
                review.ActionTick = Environment.TickCount64;
                held = held!.Value with { SelectedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            }
            if (review.Page is { } originalPage && originalPage.Revision != policy.ConsentRevision)
            {
                // Revocation discards the pin. Only an explicit comparison can request a fresh target under a new grant.
                review.Page = null;
                noPresentation = true;
            }
            var apps = (review.ExplicitComparison || !noPresentation) && policy.CanShareWindows(currentBinding) ? PresentationApplications(policy) : [];
            string? targetId = null;
            var choseSingle = false;
            if (apps.Length != 0)
            {
                review.ConsentRevision = policy.ConsentRevision;
                if (review.ExplicitComparison) await State(review, new { state = "preparing", message = "正在查找放映题目…" });
                RequireWindowSharing(review, token);
                var observed = await _windows.MathWindowsAsync(apps, policy.ConsentBinding!, policy.ConsentRevision, token);
                RequireWindowSharing(review, token);
                var candidates = observed["windows"]!.AsArray().Select(window => new ClassroomQuestionWindow(window!["id"]!.GetValue<string>(), window["title"]!.GetValue<string>())).ToArray();
                var remembered = RememberedTarget(policy.ConsentRevision, candidates.Select(window => window.Id));
                if (review.Page is { } pinned)
                {
                    // A different window is eligible only when the teacher explicitly requests and selects it.
                    var present = candidates.Any(window => window.Id == pinned.Target);
                    var alternatives = review.ExplicitComparison ? candidates.Where(window => window.Id != pinned.Target).ToArray() : [];
                    var currentPage = present ? await ReadQuestionPageAsync(review, pinned.Target, apps, token) : null;
                    if (!Current(review)) return;
                    targetId = pinned.Target;
                    if (currentPage?.DataUrl != pinned.Image.DataUrl || alternatives.Length != 0)
                    {
                        var choice = await ClassroomMathDialogs.ChoosePageAsync(currentPage is not null, token,
                            present && currentPage is null, alternatives);
                        if (!Current(review)) return;
                        RequireWindowSharing(review, token);
                        if (choice is null) { await CancelToFrozenAsync(review); return; }
                        if (choice == "pinned") review.ConfirmedPinned = true;
                        else
                        {
                            review.Page = null;
                            if (choice == "single") { targetId = null; choseSingle = true; }
                            else if (choice == "current" && currentPage is not null) targetId = pinned.Target;
                            else if (alternatives.Any(window => window.Id == choice))
                            {
                                targetId = choice;
                                _chosenTarget = (choice, policy.ConsentRevision);
                            }
                            else throw new InvalidOperationException("所选的放映窗口已变化，请重新开始点评。");
                        }
                        review.ActionTick = Environment.TickCount64;
                        if (held is { } selected) held = selected with { SelectedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                    }
                }
                else if (candidates.Length == 1 && (review.Work is null || review.ExplicitComparison || Environment.TickCount64 - review.Work.Tick <= 2000)) targetId = candidates[0].Id;
                else if (candidates.Length > 1)
                {
                    targetId = remembered;
                    if (targetId is null)
                    {
                        targetId = await ClassroomMathDialogs.ChooseWindowAsync(candidates, token);
                        if (!Current(review)) return;
                        if (targetId is null) { await CancelToFrozenAsync(review); return; }
                        RequireWindowSharing(review, token);
                        if (targetId == "") { targetId = null; choseSingle = true; }
                        else if (!candidates.Any(window => window.Id == targetId))
                            throw new InvalidOperationException("所选的放映窗口已变化，请重新开始点评。");
                        else _chosenTarget = (targetId, policy.ConsentRevision);
                        review.ActionTick = Environment.TickCount64;
                        if (held is { } selected) held = selected with { SelectedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                    }
                }
            }
            if (!Current(review)) return;
            JsonElement? result;
            var hasQuestion = targetId is not null;
            if (targetId is null)
            {
                review.ConsentRevision = null;
                if (review.ExplicitComparison && choseSingle)
                {
                    // The work-only result was already delivered. Declining PPT must never buy a second single review.
                    if (completedSingle is null) { await CancelToFrozenAsync(review); return; }
                    review.Intent = ReviewIntent.Automatic;
                    review.SingleResult = SingleResultState.Published;
                    review.SingleFeedback = completedSingle;
                    await State(review, completedSingle);
                    return;
                }
                if (review.ExplicitComparison) throw new InvalidOperationException("未找到已授权的放映窗口。请开始 WPS 演示或 PowerPoint 放映后重试。");
                result = await AnalyseSingleAsync(review, held, token);
            }
            else
            {
                RequireWindowSharing(review, token);
                result = await AnalysePairAsync(review, targetId, apps, held, token);
            }
            if (!Current(review) || result is not { } completed) return;
            RequireReviewAuthorization(review, token);
            var verdict = completed.GetProperty("verdict").GetString();
            var strength = completed.GetProperty("strength").GetString() ?? "";
            var nextStep = completed.GetProperty("nextStep").GetString() ?? "";
            var knowledge = completed.GetProperty("knowledgePoints").EnumerateArray().Select(point => point.GetString() ?? "").ToArray();
            var detailed = review.ProcessSent || review.SpeechSent;
            var characterLimit = (detailed ? 160 : 120) + (review.ExtendedFeedback ? 40 : 0);
            var sentenceLimit = (detailed ? 3 : 2) + (review.ExtendedFeedback ? 1 : 0);
            static bool HasText(string value) => value.EnumerateRunes().Any(Rune.IsLetterOrDigit);
            if (verdict is not ("correct" or "incorrect" or "incomplete" or "uncertain") ||
                !HasText(nextStep) && (verdict != "correct" || !HasText(strength)) ||
                (strength + nextStep).EnumerateRunes().Count() > characterLimit ||
                new[] { strength, nextStep }.Sum(text => Regex.Split(text, @"[。！？!?]+|(?<!\d)\.+|\.+(?!\d)")
                    .Count(part => !string.IsNullOrWhiteSpace(part))) > sentenceLimit ||
                knowledge.Length > (review.ExtendedFeedback ? 12 : 2) ||
                (!review.ExtendedFeedback && verdict != "uncertain" && knowledge.Length == 0))
                throw new InvalidDataException("点评结果格式无效，请重试。");
            var completedState = new Dictionary<string, object> { ["state"] = "complete", ["verdict"] = verdict,
                ["strength"] = strength, ["nextStep"] = nextStep, ["knowledgePoints"] = knowledge, ["hasQuestion"] = hasQuestion };
            if (review.ProcessSent && review.Frozen?.Answer.Process is { } process)
            {
                completedState["processDurationMs"] = process.DurationMs;
                completedState["hasTranscript"] = !review.SupportsSpeech && review.Frozen.Transcript is { Length: > 0 };
            }
            if (review.SpeechSent) completedState["hasTranscript"] = true;
            if (!hasQuestion)
            {
                review.SingleResult = SingleResultState.Published;
                review.SingleFeedback = completedState;
            }
            try { await State(review, completedState); }
            catch (Exception error) when (error is not OutOfMemoryException && review.SingleResult == SingleResultState.Acknowledged)
            { /* A late IPC failure must not replace the result or interrupt the teacher's consent dialog. */ }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { await ReportError(review, error); }
        finally
        {
            review.Lifetime = null;
            lifetime.Dispose();
        }
    }

    private async Task<JsonElement?> AnalyseSingleAsync(Review review, ClassroomMathHeldAnswer? held, CancellationToken token)
    {
        var answer = await CaptureAnswerAsync(review, held, token);
        await State(review, new { state = "analysing", message = "正在点评展台画面…" });
        await PrepareAsync(review, requireHeldSupport: false, token, single: true);
        var images = new Dictionary<string, object> { ["mode"] = "single", ["answer"] = answer.Payload() };
        if (held is { } selected) images["heldAnswerSelectedAt"] = selected.SelectedAt;
        await AddFrozenInputsAsync(review, images, token);
        AddFreshness(review, images, held);
        var analysed = await Request(review, "/api/banban/math-reviews/" + review.ReviewId + "/analyse", images, token, 70,
            () => RequireBinding(review, token));
        return ResultFor(review, analysed);
    }

    private async Task<JsonElement?> AnalysePairAsync(Review review, string targetId, AgentApplication[] apps, ClassroomMathHeldAnswer? held,
        CancellationToken token)
    {
        ClassroomMathImage question, answer;
        long? heldAnswerSelectedAt = null;
        if (held is { } frozen && review.Page is { } page)
        {
            question = page.Image;
            answer = await CaptureAnswerAsync(review, frozen, token);
            await PrepareAsync(review, false, token);
            if (!review.Relative) ClassroomMathImage.ValidatePair(question, answer, question.CapturedAt, null);
        }
        else if (held is { } heldAnswer)
        {
            // Read the question before any school-service round trips while the held answer stays fixed.
            heldAnswer.RequireRecentSelection(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            question = await CaptureQuestionAsync(review, targetId, apps, token);
            heldAnswer.RequireRecentSelection(question.CapturedAt);
            answer = await CaptureAnswerAsync(review, heldAnswer, token);
            ClassroomMathImage.ValidatePair(question, answer, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), held);
            if (question.CapturedAt - answer.CapturedAt > ClassroomMathHeldAnswer.SelectionWindowMs)
                heldAnswerSelectedAt = heldAnswer.SelectedAt;
            await PrepareAsync(review, heldAnswerSelectedAt.HasValue, token);
        }
        else
        {
            await PrepareAsync(review, false, token);
            if (!Current(review)) return null;
            (question, answer) = await CaptureLivePairAsync(review, targetId, apps, token);
            ClassroomMathImage.ValidatePair(question, answer, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null);
        }
        if (!Current(review)) return null;
        await State(review, new { state = "analysing", message = "正在阅读题目与作答…" });
        // The source can close or be replaced while the plugin acknowledges the new display state.
        RequireWindowSharing(review, token);
        if (!review.ConfirmedPinned)
            await _windows.OperateAsync("describe_capture_target", JsonSerializer.SerializeToElement(new { targetId }), apps, token);
        if (!Current(review)) return null;
        if (question.DataUrl.Length + answer.DataUrl.Length > 6 * 1024 * 1024 - 512)
            throw new InvalidDataException("本次双图过大，请调整展示范围后重试。");
        var images = new Dictionary<string, object> { ["question"] = question.Payload(), ["answer"] = answer.Payload() };
        if (heldAnswerSelectedAt is { } selectedAt) images["heldAnswerSelectedAt"] = selectedAt;
        await AddFrozenInputsAsync(review, images, token);
        AddFreshness(review, images, held, question);
        var analysed = await Request(review, "/api/banban/math-reviews/" + review.ReviewId + "/analyse", images, token, 70, () =>
            {
                RequireWindowSharing(review, token);
                if (!review.Relative && review.Page is null) ClassroomMathImage.ValidatePair(question, answer, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), held);
                _question = question;
            });
        if (!Current(review)) return null;
        var result = ResultFor(review, analysed, allowSelection: true);
        if (result.GetProperty("state").GetString() != "needs_question_selection") return result;

        RequireWindowSharing(review, token);
        using var dialog = CancellationTokenSource.CreateLinkedTokenSource(token);
        var choice = review.RemoteChoice = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ClassroomQuestionSelection? selection;
        try
        {
            await ShowSelectionAsync(review, question);
            var local = ClassroomMathDialogs.SelectQuestionAsync(question, dialog.Token);
            var chosen = Task.WhenAny(local, choice.Task);
            while (!chosen.IsCompleted)
            {
                await Task.WhenAny(chosen, Task.Delay(500, token));
                RequireWindowSharing(review, token);
            }
            selection = await await chosen;
        }
        finally { review.RemoteChoice = null; dialog.Cancel(); }
        if (!Current(review)) return null;
        if (selection is null) { await CancelToFrozenAsync(review); return null; }
        RequireWindowSharing(review, token);
        await State(review, new { state = "analysing", message = "正在点评所选题目…" });
        var resumed = await Request(review, "/api/banban/math-reviews/" + review.ReviewId + "/selection",
            new { x = selection.X, y = selection.Y, width = selection.Width, height = selection.Height }, token, 70,
            () => RequireWindowSharing(review, token));
        return ResultFor(review, resumed);
    }

    private Task ShowSelectionAsync(Review review, ClassroomMathImage question) =>
        State(review, new { state = "awaiting_selection", message = "请框选本次题目，确定后再判断作答。",
            reviewId = review.ReviewId, workItemId = review.Frozen?.Answer.ProcessEpoch,
            preview = review.AllowPhoneQuestion ? question.Payload() : null });

    private async Task CancelToFrozenAsync(Review review)
    {
        if (!Current(review)) return;
        await State(review, new { state = "cancelled" });
        if (Current(review)) Invalidate();
    }

    private async Task ReportError(Review review, Exception error)
    {
        if (!Current(review)) return;
        _question = null;
        review.SingleResult = SingleResultState.None;
        review.QuestionDialog?.Cancel();
        if (error is ReviewRequestException { Status: HttpStatusCode.Unauthorized, Code: "classroom_binding_invalid" }) { _workshop.Suspend(); return; }
        var message = error switch
        {
            OperationCanceledException => "本次点评已超时，请重试。",
            HttpRequestException => "暂时无法连接学校服务，请检查网络后重试。",
            JsonException or KeyNotFoundException => "点评结果格式无效，请重试。",
            InvalidOperationException or InvalidDataException => error.Message,
            _ => "本次点评未完成，请重试。"
        };
        if (message.EnumerateRunes().Count() > 120) message = "本次点评未完成，请重试。";
        await CancelRemoteAsync(review);
        if (!Current(review)) return;
        // The booth can display the error and start its next generation before the IPC ACK comes back.
        // The old invocation still owns and disposes its own lifetime in finally.
        review.RetryReady = true;
        try { await _workshop.CommandAsync("review_state", new { generation = review.PluginGeneration, state = "error", message }, CancellationToken.None); }
        catch (Exception stateError) when (stateError is not OutOfMemoryException) { }
    }
    private Task State(Review review, object payload)
    {
        if (!Current(review)) return Task.CompletedTask;
        var state = JsonSerializer.SerializeToNode(payload)!.AsObject();
        state["generation"] = review.PluginGeneration;
        return _workshop.CommandAsync("review_state", state, review.Lifetime!.Token);
    }

    private static JsonElement ResultFor(Review review, JsonElement response, bool allowSelection = false)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("reviewId", out var id) ||
            response.EnumerateObject().Count(field => field.NameEquals("reviewId")) != 1 || id.ValueKind != JsonValueKind.String ||
            !string.Equals(id.GetString(), review.ReviewId, StringComparison.Ordinal))
            throw new InvalidDataException("点评结果不属于本次作答，请继续展示后重新开始。");
        static bool Text(JsonElement text, int limit) => text.ValueKind == JsonValueKind.String &&
            text.GetString() is { } value && !string.IsNullOrWhiteSpace(value) && value.EnumerateRunes().Count() <= limit;
        static InvalidDataException Invalid() => new("点评结果格式无效，请重试。");
        if (response.EnumerateObject().Count(field => field.NameEquals("result")) != 1 ||
            response.GetProperty("result") is not { ValueKind: JsonValueKind.Object } result ||
            !result.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String) throw Invalid();
        var count = result.EnumerateObject().Count();
        if (allowSelection && state.ValueEquals("needs_question_selection"))
        {
            if (count != 2 || !result.TryGetProperty("reason", out var reason) || !Text(reason, 80)) throw Invalid();
            return result;
        }
        if (!state.ValueEquals("complete") || count != 6 ||
            !result.TryGetProperty("verdict", out var verdict) || verdict.ValueKind != JsonValueKind.String ||
            !result.TryGetProperty("strength", out var strength) || strength.ValueKind != JsonValueKind.String ||
            !result.TryGetProperty("nextStep", out var next) || next.ValueKind != JsonValueKind.String ||
            !result.TryGetProperty("knowledgePoints", out var topics) || topics.ValueKind != JsonValueKind.Array ||
            topics.EnumerateArray().Any(item => !Text(item, 24)) ||
            !result.TryGetProperty("observations", out var observations) || observations.ValueKind != JsonValueKind.Array ||
            observations.GetArrayLength() > 3 || observations.EnumerateArray().Any(item => !Text(item, 100)) ||
            observations.GetArrayLength() == 0 && verdict.GetString() is "correct" or "incorrect") throw Invalid();
        return result;
    }

    internal async Task ContinueAsync(long? pluginGeneration = null)
    {
        var generation = pluginGeneration ?? _current?.PluginGeneration;
        Invalidate();
        if (_workshop.IsRunning && generation is not null) await _workshop.CommandAsync("resume", new { generation }, CancellationToken.None);
    }
    internal void Invalidate()
    {
        var old = _current; _current = null; _question = null; ++_generation;
        if (old is null) return;
        old.Frozen = null;
        old.SingleFeedback = null;
        old.Lifetime?.Cancel();
        old.QuestionDialog?.Cancel();
        _ = CancelRemoteAsync(old);
    }
    private void EndSession() { ReleaseWork(); _chosenTarget = null; _pluginGeneration = 0; _session = null; Invalidate(); }
    private async Task CancelRemoteAsync(Review review)
    {
        if (!review.PrepareRequested || review.Session is null || Interlocked.Exchange(ref review.CancelSent, 1) != 0) return;
        try { using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await Request(review, "/api/banban/math-reviews/cancel", new { requestKey = review.RequestKey }, limit.Token, 8); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    private async Task<JsonElement> Request(Review review, string path, object? body, CancellationToken token, int seconds, Action? beforeSend = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token); limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, review.Binding.Endpoint.TrimEnd('/') + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", review.Binding.DeviceToken);
        request.Headers.Add("X-ICeClass-Device", review.Binding.DeviceId); request.Headers.Add("X-ICeClass-Class", review.Binding.ClassId);
        request.Headers.Add("X-ICeClass-Binding", review.Binding.VersionHeader);
        if (review.ExtendedFeedback && (path.EndsWith("/analyse", StringComparison.Ordinal) || path.EndsWith("/selection", StringComparison.Ordinal)))
            request.Headers.Add("X-ICeClass-Review-Format", "2");
        var session = review.Session;
        if (session is not null) request.Headers.Add("X-CSRF-Token", session.Csrf);
        if (body is not null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(body, RequestJson);
            if (bytes.Length > 8 * 1024 * 1024)
                throw new InvalidDataException("本次点评图片过大，请缩小展示范围或减少对比图片后重试。");
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }
        beforeSend?.Invoke();
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        var status = response.StatusCode;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && ReferenceEquals(_session, session)) _session = null;
        if ((!response.IsSuccessStatusCode &&
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)))
            throw new ReviewRequestException(status, RequestError(status));
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            using var memory = new MemoryStream();
            var buffer = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(buffer, limit.Token)) > 0)
            {
                if (memory.Length + read > 65536) throw new InvalidDataException("点评服务响应过大，请重新开始。");
                memory.Write(buffer, 0, read);
            }
            using var document = JsonDocument.Parse(memory.GetBuffer().AsMemory(0, (int)memory.Length));
            if (response.IsSuccessStatusCode) return document.RootElement.Clone();
            var root = document.RootElement;
            var message = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var value) &&
                value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 240 } text ? text : RequestError(status);
            var code = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var reason) &&
                reason.ValueKind == JsonValueKind.String ? reason.GetString() : null;
            throw new ReviewRequestException(status, message, code);
        }
        catch (Exception error) when (!response.IsSuccessStatusCode && error is JsonException or InvalidDataException)
        {
            throw new ReviewRequestException(status, RequestError(status));
        }
    }
    private static string RequestError(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => "教室身份已失效，请检查班级绑定后重新点评。",
        HttpStatusCode.Forbidden => "当前教室无权继续本次点评，请检查绑定和班主任设置。",
        HttpStatusCode.TooManyRequests => "本月班班次数已用完。",
        HttpStatusCode.BadGateway => "学校点评服务连接异常，请稍后重试。",
        HttpStatusCode.ServiceUnavailable => "学校点评服务暂不可用，请稍后重试。",
        HttpStatusCode.GatewayTimeout => "学校点评服务响应超时，请稍后重试。",
        _ => "本次点评未完成，请继续展示后重试。"
    };

    private sealed class ReviewRequestException(HttpStatusCode status, string message, string? code = null) : InvalidOperationException(message)
    {
        internal HttpStatusCode Status { get; } = status;
        internal string? Code { get; } = code;
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        _workshop.ActionRequested -= ActionRequested; _workshop.ReviewInvalidated -= EndSession; EndSession();
        _windows.Reset();
    }
}
