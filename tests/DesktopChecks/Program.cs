using ICeClass.Desktop;
using ICeClass.Updates;
using System.Text;

if (args is ["--self-study-inbox-checks"]) { await SelfStudyInboxChecks.Run(); return; }
if (args is ["--self-study-review", var selfStudyEndpoint, var selfStudyDirectory]) { SelfStudyReview.Run(selfStudyEndpoint, selfStudyDirectory); return; }

if (args is ["--teacher-ui-checks", var teacherUiOutput])
{
    TeacherUiChecks.Run(teacherUiOutput);
    return;
}

if (args is ["--about-animation-checks", var aboutOutput])
{
    AboutAnimationUiChecks.Run(aboutOutput);
    return;
}
if (args is ["--about-animation-preview", var aboutPreviewOutput])
{
    AboutAnimationUiChecks.Run(aboutPreviewOutput, preview: true);
    return;
}

if (args is ["--voice-ui-checks", var voiceUiOutput])
{
    VoiceResourceUiChecks.Run(voiceUiOutput);
    return;
}

if (args is ["--teacher-update-ui-checks", var teacherUpdateOutput])
{
    TeacherUpdateUiChecks.Run(teacherUpdateOutput);
    return;
}

if (args is ["--teacher-startup-checks", var healthyClient, var brokenClient, var startupDirectory])
{
    await TeacherStartupChecks.RunAsync(healthyClient, brokenClient, startupDirectory);
    return;
}

if (args is ["--feedback-opening-checks", var feedbackOutput])
{
    FeedbackOpeningChecks.Run(feedbackOutput);
    return;
}

if (args is ["--voice-transcription-review", var audioPath, var modelFolder, var resultPath])
{
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var text = await ClassroomVoiceTranscriber.TranscribeAsync(File.ReadAllBytes(audioPath), default, modelFolder);
    File.WriteAllText(resultPath, System.Text.Json.JsonSerializer.Serialize(new { text, elapsedMs = clock.ElapsedMilliseconds }), Encoding.UTF8);
    Console.WriteLine(text);
    return;
}

var checks = 0;
void Assert(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }
using (var embedded = typeof(DesktopPageActivity).Assembly.GetManifestResourceStream(DesktopPageActivity.ScriptResource))
    Assert(embedded is { Length: > 0 }, "The teacher package includes the WebView activity script");
var activity = new DesktopPageActivity();
string Report(Guid id, bool busy) => System.Text.Json.JsonSerializer.Serialize(new { type = "iceclass-update-work", id, busy });
var firstFrame = Guid.NewGuid();
var secondFrame = Guid.NewGuid();
Assert(activity.TryApply(Report(firstFrame, true)) && activity.Busy, "Recording blocks updates and voice downloads");
Assert(activity.TryApply(Report(secondFrame, true)) && activity.TryApply(Report(firstFrame, false)) && activity.Busy,
    "Releasing one frame preserves the other active frame");
Assert(!activity.TryApply("[]") && !activity.TryApply("{") && !activity.TryApply(Report(secondFrame, false).Replace("false", "null"))
    && activity.Busy, "Incomplete messages cannot clear activity");
Assert(activity.TryApply(Report(secondFrame, false)) && !activity.Busy, "The last idle report unblocks downloads");
activity.TryApply(Report(secondFrame, true));
activity.Reset();
Assert(!activity.Busy, "Navigation discards the previous document's activity");
void Reject(string address)
{
    try { DesktopSettings.NormalizeEndpoint(address); throw new Exception("Accepted unsafe address: " + address); }
    catch (ArgumentException) { checks++; }
}
Assert(DesktopSettings.NormalizeEndpoint(" HTTPS://ICECLASS.ICECREAMCHAT.TOP:443/ ") == DesktopSettings.DefaultEndpoint, "Canonical school address");
foreach (var value in new[] { "file:///C:/test.html", "http://school.example", "https://user:pass@school.example", "https://school.example/api", "https://school.example/?key=hidden", "https://school.example/#part" }) Reject(value);
Assert(DesktopSettings.NormalizeEndpoint("http://127.0.0.1:8838/") == "http://127.0.0.1:8838", "Local review allowed");
Assert(!DesktopSettings.SameOrigin(DesktopSettings.DefaultEndpoint, "https://iceclass.icecreamchat.top.attacker.example"), "External page cannot use school origin");
Assert(!DesktopSettings.SameOrigin(DesktopSettings.DefaultEndpoint, "http://iceclass.icecreamchat.top"), "No HTTPS downgrade");
Assert(!DesktopSettings.SameOrigin("http://127.0.0.1:8838", "http://127.0.0.1:8844"), "Local ports isolated");
Assert(DesktopSettings.SameOrigin(DesktopSettings.DefaultEndpoint, "https://iceclass.icecreamchat.top/reading/?preview=1"), "School child page allowed");
var temporary = Path.Combine(Path.GetTempPath(), "ICeClass-DesktopChecks-" + Guid.NewGuid().ToString("N"));
try
{
    var settings = new DesktopSettings { Endpoint = "http://127.0.0.1:8838", CloseToTray = true };
    settings.Save(temporary);
    var tools = Directory.CreateDirectory(Path.Combine(temporary, "Resources"));
    var maintenance = ICeClass.Maintenance.ClientMaintenance.InstallTool(temporary);
    Assert(Path.GetDirectoryName(maintenance) == tools.FullName && File.Exists(maintenance) &&
        System.Diagnostics.FileVersionInfo.GetVersionInfo(maintenance).ProductName == "ICeClass Maintenance",
        "Teacher core update restores the independent tool under Resources");
    var restored = DesktopSettings.Load(temporary);
    Assert(restored.Endpoint == settings.Endpoint && restored.CloseToTray, "Settings survive restart");
    restored.CloseToTray = false; restored.Save(temporary);
    Assert(!DesktopSettings.Load(temporary).CloseToTray, "Exit preference saved");
    Assert(DesktopSettings.ProfileDirectory(temporary, DesktopSettings.DefaultEndpoint) != DesktopSettings.ProfileDirectory(temporary, settings.Endpoint), "Production and review logins isolated");
    File.WriteAllText(Path.Combine(temporary, "settings.json"), "not json");
    Assert(DesktopSettings.Load(temporary).Endpoint == DesktopSettings.DefaultEndpoint, "Malformed settings recover");
}
finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
var options = LaunchOptions.Parse(["--server", "http://127.0.0.1:8838", "--data-dir", "C:\\Users\\A B\\预览"]);
Assert(options.InstanceName != LaunchOptions.Parse(["--data-dir", @"C:\Users\A B\另一份预览"]).InstanceName,
    "A second review profile cannot activate a window using another profile");
Assert(options.InstanceName == LaunchOptions.Parse(["--data-dir", @"c:\users\A B\预览\"]).InstanceName,
    "Case and a trailing separator still identify the same review profile");
Assert(LaunchOptions.Parse([]).InstanceName == "ICeClass.Desktop." + Environment.UserName,
    "The installed teacher app keeps its existing single-instance name");
Assert(LaunchOptions.Parse(["--data-dir", LaunchOptions.DefaultDataDirectory]).InstanceName == LaunchOptions.Parse([]).InstanceName,
    "An explicit default directory must not open the same profile twice");
Assert(options.RestartArguments().Contains("\"C:\\Users\\A B\\预览\""), "Restart keeps quoted review profile");
Assert(options.RestartArguments().Contains("http://127.0.0.1:8838"), "Update keeps review server");
Assert(!options.RestartArguments(preserveEndpoint: false).Contains("--server"), "Settings restart uses saved server");
Assert(LaunchOptions.Parse([]).RestartArguments() == "", "Production restart uses saved user settings");
checks += await DownloadChecks.Run();
checks += await TeacherUpdateChecks.Run();
checks += await ClassroomVoiceChecks.Run();
checks += await VoiceTranscriptionChecks.Run();
checks += await FeedbackChecks.Run();
checks += await DiagnosticsChecks.Run();
checks += await SupportDiagnosticChecks.Run();
checks += await ClientDiagnosticChecks.Run();
Console.WriteLine($"Desktop settings, update, classroom voice and feedback checks passed: {checks}");
