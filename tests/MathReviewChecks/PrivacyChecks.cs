using System.Text.Json;
using ICeClass.Receiver;

internal static class PrivacyChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        await using (var fixture = new Fixture())
        {
            var legacy = new { Enabled = true, AllowWindowCapture = true, fixture.Policy.Applications };
            File.WriteAllText(Path.Combine(fixture.SettingsRoot, "settings.json"), JsonSerializer.Serialize(legacy));
            await fixture.StartAsync();
            check(SingleWithoutWindowAccess(fixture), "unversioned legacy permissions permit booth-only review without window access");
        }

        await using (var fixture = new Fixture())
        {
            fixture.Binding.ClassId = "another-class";
            await fixture.StartAsync();
            check(SingleWithoutWindowAccess(fixture), "consent for another class cannot inspect or capture windows during booth-only review");
        }

        await using (var fixture = new Fixture())
        {
            fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
            await fixture.StartAsync();
            check(SingleWithoutWindowAccess(fixture), "view permission alone cannot capture windows during booth-only review");
        }

        await using (var fixture = new Fixture())
        {
            fixture.UpdatePolicy(policy => policy.Applications.Clear());
            await fixture.StartAsync();
            check(SingleWithoutWindowAccess(fixture), "installed presentations without an app grant cannot be observed during booth-only review");
        }

        await using (var fixture = new Fixture())
        {
            var writer = Path.Combine(fixture.SettingsRoot, "winword.exe");
            File.Copy(typeof(Fixture).Assembly.Location, writer);
            fixture.UpdatePolicy(policy => { policy.AllowWindowCapture = false; policy.AllowInteraction = true; policy.Applications.Add(writer); });
            var generalRevision = fixture.Policy.ConsentRevision;
            var confirmations = 0;
            ClassroomMathDialogs.Confirming = () => { confirmations++; return confirmations == 2; };
            await fixture.StartAsync();
            check(confirmations == 0 && SingleWithoutWindowAccess(fixture), "first click opens a single-image review with zero consent prompts and window probes");
            var answer = fixture.AnalysisBody!.Value.GetProperty("answer");
            fixture.Workshop.FrameCapturedAt = answer.GetProperty("capturedAt").GetInt64();
            await fixture.CompareAsync();
            check(confirmations == 1 && SingleWithoutWindowAccess(fixture) &&
                !ClassroomAgentPolicy.LoadBoothReview(fixture.SettingsRoot).Enabled, "keeping booth-only feedback saves no authorization and opens no windows");
            await fixture.CompareAsync();
            var granted = ClassroomAgentPolicy.LoadBoothReview(fixture.SettingsRoot);
            check(granted is { Enabled: true, AllowWindowCapture: true, AllowInteraction: false, AllowAllFolders: false, ConsentVersion: 1 } &&
                granted.HasConsent(fixture.Binding) && granted.ConsentRevision != Guid.Empty && granted.Folders.Count == 0 &&
                granted.Applications.Contains(fixture.Policy.Applications[0]) && !granted.Applications.Contains(writer) &&
                granted.Applications.All(ClassroomAgentPolicy.CanAuthorizeApplication) && fixture.Policy.ConsentRevision == generalRevision &&
                !fixture.Policy.AllowWindowCapture && fixture.Policy.AllowInteraction, "the one-click grant saves only presentation sharing and preserves general computer settings");
            check(fixture.AnalysisBody is { } pair && pair.TryGetProperty("question", out _) &&
                pair.GetProperty("answer").GetRawText() == answer.GetRawText() &&
                fixture.Workshop.States.Last().GetProperty("hasQuestion").GetBoolean() && ClassroomAgentWorker.Captured.SequenceEqual(["A"]),
                "allowing comparison continues with the original frozen answer and the authorized slideshow");
            await fixture.Review.ContinueAsync();
            fixture.Workshop.FrameCapturedAt = null;
            await fixture.StartAsync();
            check(confirmations == 2 && ClassroomAgentWorker.Captured.SequenceEqual(["A", "A"]), "the same binding remembers authorization for the next review");
            ClassroomAgentPolicy.RevokeBoothReview(fixture.SettingsRoot, fixture.Binding);
            await fixture.Review.ContinueAsync();
            int observed = ClassroomAgentWorker.Observed;
            await fixture.StartAsync();
            check(fixture.UploadedSingle && ClassroomAgentWorker.Observed == observed, "revoking the booth grant returns to single-image review");
        }

        await using (var fixture = new Fixture())
        {
            fixture.UpdatePolicy(policy => policy.Enabled = false);
            await fixture.StartAsync();
            ClassroomMathDialogs.Confirming = () => { fixture.Binding.ClassId = "changed-during-confirmation"; return true; };
            await fixture.CompareAsync();
            check(!ClassroomAgentPolicy.LoadBoothReview(fixture.SettingsRoot).Enabled && ClassroomAgentWorker.Observed == 0 && ShowsError(fixture),
                "changing classroom binding during the consent dialog prevents saving or observing windows");
        }

        await using (var fixture = new Fixture())
        {
            var powerPoint = Path.Combine(fixture.SettingsRoot, "powerpnt.exe");
            File.Copy(typeof(Fixture).Assembly.Location, powerPoint);
            fixture.UpdatePolicy(policy => policy.Applications = [powerPoint]);
            await fixture.StartAsync();
            check(fixture.AnalysisBody is not null, "an exact PowerPoint application grant can run the native review path");
        }

        await using (var fixture = new Fixture())
        {
            ClassroomAgentWorker.Windows = [new("A", "题目 A"), new("B", "题目 B")];
            ClassroomMathDialogs.Choosing = () => fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
            await fixture.StartAsync();
            check(StoppedBeforePreparation(fixture), "sharing revoked while choosing prevents preparing or freezing a review");
        }

        await using (var fixture = new Fixture())
        {
            ClassroomAgentWorker.Windows = [new("A", "题目 A"), new("B", "题目 B")];
            ClassroomMathDialogs.Choices.Enqueue("A");
            ClassroomMathDialogs.Choosing = () => ClassroomAgentWorker.Windows = [new("B", "题目 B")];
            await fixture.StartAsync();
            check(!fixture.Workshop.Commands.Any(command => command.Type == "freeze_frame") &&
                ClassroomAgentWorker.Captured.Count == 0 && StoppedBeforeUpload(fixture), "a window lost while choosing stops before freezing either image");
        }

        await using (var fixture = new Fixture())
        {
            var frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ClassroomAgentWorker.WaitForCapture = token => frozen.Task.WaitAsync(token);
            fixture.Workshop.OnCommand = (command, _) =>
            {
                if (command != "freeze_frame") return;
                fixture.Binding.DeviceToken = "rotated-token";
                frozen.TrySetResult();
            };
            await fixture.StartAsync();
            check(frozen.Task.IsCompleted && StoppedBeforeUpload(fixture), "a binding token change during parallel capture blocks upload");
        }

        await using (var fixture = new Fixture())
        {
            var frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ClassroomAgentWorker.WaitForCapture = token => frozen.Task.WaitAsync(token);
            fixture.Workshop.OnCommand = (command, _) =>
            {
                if (command != "freeze_frame") return;
                fixture.Policy.SaveLocal(fixture.SettingsRoot, fixture.Binding);
                frozen.TrySetResult();
            };
            await fixture.StartAsync();
            check(frozen.Task.IsCompleted && StoppedBeforeUpload(fixture), "a new consent revision during parallel capture blocks upload");
        }

        await using (var fixture = new Fixture())
        {
            fixture.Workshop.OnCommand = (command, _) =>
            {
                if (command == "freeze_frame") fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
            };
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await fixture.StartHeldAsync(now - 5000, now);
            check(ClassroomAgentWorker.Captured.Count == 1 && fixture.Paths.IsEmpty && ShowsError(fixture),
                "consent revoked after held-path local capture blocks all upload and preparation");
        }

        await using (var fixture = new Fixture())
        {
            fixture.Workshop.OnCommand = (command, payload) =>
            {
                if (command == "review_state" && payload.GetProperty("state").GetString() == "analysing")
                    fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
            };
            await fixture.StartAsync();
            check(ClassroomAgentWorker.Captured.Count == 1 && StoppedBeforeUpload(fixture), "revoking sharing after capture discards the pair before HTTP upload");
        }

        await using (var fixture = new Fixture())
        {
            fixture.Workshop.OnCommand = (command, payload) =>
            {
                if (command == "review_state" && payload.GetProperty("state").GetString() == "analysing")
                    ClassroomAgentWorker.Windows = [new("B", "原题A")];
            };
            await fixture.StartAsync();
            check(ClassroomAgentWorker.Captured.SequenceEqual(["A"]) && StoppedBeforeUpload(fixture),
                "a replacement window with the same label cannot carry the selected window's image to upload");
        }

        await using (var fixture = new Fixture())
        {
            ClassroomAgentWorker.OnDescribe = count =>
            {
                if (count == 1) fixture.Binding.ClassId = "another-class";
            };
            await fixture.StartAsync();
            check(ClassroomAgentWorker.Captured.Count == 1 && StoppedBeforeUpload(fixture), "binding is checked again at HTTP send after the final window check");
        }

        await using (var fixture = new Fixture { RequireSelection = true })
        {
            ClassroomMathDialogs.Selection = new(0, 0, 1, 1);
            ClassroomMathDialogs.Selecting = () => fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
            await fixture.StartAsync();
            check(fixture.Paths.Count(path => path.EndsWith("/analyse", StringComparison.Ordinal)) == 1 &&
                !fixture.Paths.Any(path => path.EndsWith("/selection", StringComparison.Ordinal)) &&
                fixture.Cancellations.SequenceEqual(fixture.PreparedKeys) && ShowsError(fixture), "revocation while cropping stops follow-up processing of the saved pair");
        }
    }

    private static bool StoppedBeforePreparation(Fixture fixture) => fixture.Paths.IsEmpty &&
        !fixture.Workshop.Commands.Any(command => command.Type == "freeze_frame") && ClassroomAgentWorker.Captured.Count == 0 && ShowsError(fixture);

    private static bool SingleWithoutWindowAccess(Fixture fixture) => fixture.UploadedSingle && ClassroomAgentWorker.Observed == 0 &&
        ClassroomAgentWorker.Captured.Count == 0 && !fixture.Workshop.States.Last().GetProperty("hasQuestion").GetBoolean();

    private static bool StoppedBeforeUpload(Fixture fixture) => !fixture.Paths.Any(path => path.EndsWith("/analyse", StringComparison.Ordinal)) &&
        fixture.Cancellations.SequenceEqual(fixture.PreparedKeys) && fixture.Cancellations.Count == 1 && ShowsError(fixture);

    private static bool ShowsError(Fixture fixture) => fixture.Workshop.States.Last().GetProperty("state").GetString() == "error";
}
