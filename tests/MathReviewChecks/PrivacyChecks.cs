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
            check(StoppedBeforePreparation(fixture) && ClassroomAgentWorker.Observed == 0, "unversioned legacy permissions require explicit classroom consent");
        }

        await using (var fixture = new Fixture())
        {
            fixture.Binding.ClassId = "another-class";
            await fixture.StartAsync();
            check(StoppedBeforePreparation(fixture) && ClassroomAgentWorker.Observed == 0, "consent for another class cannot inspect or capture a review");
        }

        await using (var fixture = new Fixture())
        {
            fixture.UpdatePolicy(policy => policy.AllowWindowCapture = false);
            await fixture.StartAsync();
            check(StoppedBeforePreparation(fixture), "view permission alone cannot capture a review");
        }

        await using (var fixture = new Fixture())
        {
            fixture.UpdatePolicy(policy => policy.Applications.Clear());
            await fixture.StartAsync();
            check(StoppedBeforePreparation(fixture), "discovered WPS without an explicit app grant cannot be captured");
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
            fixture.Workshop.OnCommand = (command, _) =>
            {
                if (command == "freeze_frame") fixture.Binding.DeviceToken = "rotated-token";
            };
            await fixture.StartAsync();
            check(ClassroomAgentWorker.Captured.Count == 0 && StoppedBeforeUpload(fixture), "a binding token change during freeze prevents WPS capture");
        }

        await using (var fixture = new Fixture())
        {
            fixture.Workshop.OnCommand = (command, _) =>
            {
                if (command == "freeze_frame") fixture.Policy.SaveLocal(fixture.SettingsRoot, fixture.Binding);
            };
            await fixture.StartAsync();
            check(ClassroomAgentWorker.Captured.Count == 0 && StoppedBeforeUpload(fixture), "a new consent revision during freeze requires a new review");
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
                if (count == 2) fixture.Binding.ClassId = "another-class";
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

    private static bool StoppedBeforeUpload(Fixture fixture) => !fixture.Paths.Any(path => path.EndsWith("/analyse", StringComparison.Ordinal)) &&
        fixture.Cancellations.SequenceEqual(fixture.PreparedKeys) && fixture.Cancellations.Count == 1 && ShowsError(fixture);

    private static bool ShowsError(Fixture fixture) => fixture.Workshop.States.Last().GetProperty("state").GetString() == "error";
}
