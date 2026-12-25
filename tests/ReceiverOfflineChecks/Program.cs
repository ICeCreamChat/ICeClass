using System.Diagnostics;
using System.Text.Json.Nodes;
using ICeClass.Receiver;

if (args.Length == 4 && args[0] == "--iceclass-pipe" && args[2] == "--data") { await WorkshopLifecycleChecks.FakePluginAsync(args[1]); return; }
if (args is ["--workshop-checks"]) { WorkshopLifecycleChecks.Run(); return; }
if (args is ["--workshop-camera-checks", var worksheet]) { WorkshopLifecycleChecks.RunCamera(worksheet); return; }
if (args is ["--workshop-package-checks", var workshopPackage]) { WorkshopLifecycleChecks.Run(workshopPackage); return; }
if (args is ["--workshop-package-checks", var bundledWorkshopPackage, var boothRuntimeCandidate])
{ WorkshopLifecycleChecks.Run(bundledWorkshopPackage, boothRuntimeCandidate); return; }
if (args is ["--math-dialog-checks"]) { MathDialogChecks.Run(); return; }
if (args is ["--connection-checks"]) { CloudConnectionChecks.Run(); return; }
if (args is ["--local-review-checks"]) { CloudConnectionChecks.RunReview(); return; }
if (args is ["--ribbon-rendering-checks"]) { RibbonRenderingChecks.Run(); return; }

if (args is ["--self-study-checks"])
{
    try { SelfStudyChecks.Run(); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--self-study-review", var selfStudyBinding]) { HomeworkReview.Run(selfStudyBinding, selfStudy: true); return; }
if (args is ["--self-study-camera-checks", var cameraOutput]) { SelfStudyCameraChecks.Run(cameraOutput); return; }
if (args is ["--self-study-feedback-checks", var feedbackOutput]) { NativeSelfStudyFeedbackChecks.Run(feedbackOutput); return; }
if (args is ["--self-study-microphone-checks", var microphoneOutput]) { await SelfStudyMicrophoneChecks.Run(microphoneOutput); return; }
if (args is ["--self-study-microphone-checks", var microphoneDiagnosticOutput, var microphoneSeconds]) { await SelfStudyMicrophoneChecks.Run(microphoneDiagnosticOutput, int.Parse(microphoneSeconds)); return; }
if (args is ["--self-study-audio-checks", var selfStudyAudioOutput])
{
    try { SelfStudyAudioChecks.Run(selfStudyAudioOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--self-study-scenario-checks", var selfStudyScenarioOutput])
{
    try { SelfStudyScenarioChecks.Run(selfStudyScenarioOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--homework-review", var homeworkBinding]) { HomeworkReview.Run(homeworkBinding); return; }
if (args is ["--card-quiz-review", var cardQuizBinding]) { CardQuizReview.Run(cardQuizBinding); return; }
if (args is ["--card-quiz-review", var companionBinding, "--companion"]) { CardQuizReview.Run(companionBinding); return; }
if (args is ["--card-quiz-review", var setupBinding, "--setup"]) { CardQuizReview.Run(setupBinding, openSetup: true); return; }
if (args is ["--card-quiz-school-test"])
{
    try { await CardQuizReview.RunSchoolTestAsync(); }
    catch (Exception error) { Console.Error.WriteLine(error.Message); Environment.ExitCode = 1; }
    return;
}
if (args is ["--card-quiz-wheel-checks", var wheelOutput]) { CardQuizWheelChecks.Run(wheelOutput); return; }
if (args is ["--card-quiz-agent-checks", var paperAgentOutput]) { CardQuizWheelChecks.Run(paperAgentOutput, agentOnly: true); return; }
if (args is ["--card-quiz-video-cadence", var cadenceOutput, var cadenceVideo])
{ CardQuizWheelChecks.Run(cadenceOutput,cadenceVideo,videoCadence:true); return; }
if (args is ["--card-quiz-wheel-checks", var videoOutput, var twoCardVideo]) { CardQuizWheelChecks.Run(videoOutput, twoCardVideo); return; }
if (args is ["--card-quiz-wheel-review", var wheelReviewOutput, var wheelVideo])
{ CardQuizWheelChecks.Run(wheelReviewOutput, wheelVideo, collectReview: true); return; }
if (args is ["--card-quiz-lens-review", var lensOutput, var lensVideo])
{ CardQuizWheelChecks.Run(lensOutput, lensVideo, interactive: true); return; }
if (args is [("--card-check-small" or "--card-check-review"), var cardOutput, var cardVideo])
{ CardQuizWheelChecks.Run(cardOutput, cardVideo, smallClass:true, interactive:args[0] == "--card-check-review"); return; }
if (args is ["--homework-review", var compactBinding, "--compact"]) { HomeworkReview.Run(compactBinding, compact: true); return; }
if (args is ["--classroom-home-checks"]) { await ClassroomHomeChecks.Run(); return; }
if (args is ["--classroom-ui-checks", var classroomUiOutput]) { ClassroomUiChecks.Run(classroomUiOutput); return; }
if (args is ["--classroom-webview-checks", var expectedRuntime, var installedCandidate, var runtimeCheckVideo])
{ ClassroomWebViewChecks.Run(expectedRuntime, installedCandidate == "system" ? null : installedCandidate, runtimeCheckVideo); return; }
if (args is ["--classroom-offline-voice-checks"]) { ClassroomWebViewChecks.CheckLocalVoice(); return; }
if (args is ["--classroom-package-update", var releaseEndpoint, var previousVersion, var isolatedBinding])
{ await ClassroomWebViewChecks.UpgradeAsync(releaseEndpoint, previousVersion, isolatedBinding); return; }
if (args is ["--acknowledgements-checks", var acknowledgementsOutput])
{
    try { await AcknowledgementClientChecks.Run(acknowledgementsOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--manual-update-probe", var updateMode, var updateEndpoint, var updatePublicKey, "--incremental-update-started"])
{
    ManualUpdateChecks.Probe(updateMode, updateEndpoint, updatePublicKey); return;
}
if (args is ["--manual-update-checks"]) { try { await ManualUpdateChecks.Run(); } catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; } return; }
if (args is ["--update-activity-checks"]) { UpdateActivityChecks.Run(); return; }
if (args is [("--voice-memory-checks" or "--voice-memory-playback-checks")])
{
    try { VoiceMemoryChecks.Run(args[0] == "--voice-memory-playback-checks"); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--voice-memory-fixture", var voiceMemoryFixture])
{
    try { VoiceMemoryChecks.Fixture(voiceMemoryFixture); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--voice-resource-state-checks"])
{
    try { await VoiceResourceStateChecks.Run(); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--update-resource-checks", var updateRelease, var updateOutput]) { await UpdateResourceChecks.Run(updateRelease, updateOutput); return; }

if (args.Length is 1 or 2 && args[0] == "--ideas-voice-checks")
{
    try { await IdeasVoiceTranscriptionChecks.Run(args.Length == 2 ? args[1] : null); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--ideas-browser-checks", var ideasBinding, var ideasOutput]) { IdeasBrowserChecks.Run(ideasBinding, ideasOutput); return; }

if (args is ["--banban-departure-review", var departureOutput]) { BanbanDepartureReview.Run(departureOutput); return; }

if (args is ["--conversation-checks", var conversationOutput])
{
    try { BanbanConversationChecks.Run(conversationOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--listening-waveform-review", var waveformOutput]) { BanbanListeningWaveformReview.Run(waveformOutput); return; }

if (args is ["--speech-mouth-checks", var mouthOutput])
{
    try { BanbanSpeechMouthChecks.Run(mouthOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--speech-mouth-playback-checks", var mouthPlaybackOutput])
{
    try { BanbanSpeechMouthChecks.Run(mouthPlaybackOutput, playback: true); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--task-stop-checks", var taskStopOutput]) { await TaskStopChecks.Run(taskStopOutput); return; }
if (args is ["--shell-settings-review", var shellSettingsOutput]) { ShellSettingsReview.Run(shellSettingsOutput); return; }

if (args is ["--notification-voice-checks", var notificationVoiceOutput]) { NotificationVoiceChecks.Run(notificationVoiceOutput); return; }

if (args is ["--classroom-banban-review", var classroomBinding, var classroomOutput]) { ClassroomBanbanReview.Run(classroomBinding, classroomOutput); return; }
if (args is ["--banban-call-review", var callBinding, var callOutput]) { BanbanCallReview.Run(callBinding, callOutput); return; }
if (args is ["--banban-background-review", var backgroundBinding, var backgroundOutput]) { BanbanBackgroundReview.Run(backgroundBinding, backgroundOutput); return; }
if (args is ["--banban-background-dialogue-review", var backgroundDialogueBinding, var backgroundDialogueOutput]) { BanbanBackgroundReview.Run(backgroundDialogueBinding, backgroundDialogueOutput, dialogue: true); return; }

if (args is ["--file-access-review", var fileAccessOutput])
{
    try { await FileAccessReview.Run(fileAccessOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--file-recycle-office-review", var recycleOfficeOutput])
{
    try { await FileRecycleOfficeReview.Run(recycleOfficeOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--file-recycle-review", var recycleOutput])
{
    try { await FileRecycleReview.Run(recycleOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--banban-pet-review", var petOutput]) { BanbanPetReview.Run(petOutput); return; }
if (args is ["--banban-pet-settings", var petSettingsOutput]) { BanbanPetSettingsChecks.Run(petSettingsOutput); return; }
if (args is ["--banban-pet-shutdown-checks", var petShutdownOutput]) { Environment.ExitCode = BanbanPetShutdownChecks.Run(petShutdownOutput); return; }
if (args is ["--banban-pet-drag-checks", var petDragOutput]) { BanbanPetDragChecks.Run(petDragOutput); return; }
if (args is ["--banban-pet-playground", var petPlayground]) { BanbanPetReview.Playground(petPlayground); return; }
if (args is ["--banban-pet-size-preview", var petSizePreview]) { BanbanPetReview.Playground(petSizePreview, sizeControls: true); return; }
if (args is ["--banban-bubble-preview", var bubblePreview]) { BanbanPetReview.Playground(bubblePreview, speechBubble: true); return; }
if (args is ["--banban-pet-demo", var petDemo]) { BanbanPetReview.Playground(petDemo, demonstrate: true); return; }
if (args is ["--banban-motion-review", var motionOutput]) { BanbanPetMotionReview.Run(motionOutput); return; }
if (args is ["--banban-motion-playground"]) { BanbanPetMotionReview.Playground(); return; }
if (args is ["--banban-speaking-playground"]) { BanbanPetMotionReview.Playground(speaking: true); return; }
if (args is ["--banban-pointing-playground"]) { BanbanPetMotionReview.Playground(actionId: "point-right"); return; }

if (args is ["--vision-popup-diagnostics", var popupDiagnostics]) { VisionPopupChecks.Diagnose(popupDiagnostics); return; }
if (args is ["--vision-popup-review", var popupOutput]) { VisionPopupChecks.Run(popupOutput); return; }
if (args is ["--vision-control-review", var visionOutput]) { VisionComputerControlReview.Run(visionOutput); return; }
if (args is ["--vision-live-review", var visionBinding, var visionLiveOutput]) { VisionComputerControlReview.Run(visionLiveOutput, visionBinding); return; }

if (args is ["--sensevoice-compare", var comparisonCorpus, var comparisonOutput])
{
    try { SenseVoiceAccuracyReview.Run(comparisonCorpus, comparisonOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--neural-model-review", var modelFolder, var modelOutput])
{
    try { NeuralVoiceChecks.Run(modelOutput, modelFolder); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--neural-voice-checks", var neuralOutput])
{
    try { NeuralVoiceChecks.Run(neuralOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--neural-formula-review", var formulaInput, var formulaOutput])
{
    try { NeuralVoiceChecks.RunFormulaReview(formulaInput, formulaOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--voice-checks", _] or ["--voice-checks", _, "--replay", _])
{
    try { BanbanVoiceChecks.Run(args[1], replayCorpus: args.Length == 4 ? args[3] : null); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--speaker-focus-checks", _] or ["--speaker-focus-checks", _, "--replay", _])
{
    try { SpeakerFocusChecks.Run(args[1], replayCorpus: args.Length == 4 ? args[3] : null); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--speaker-corpus-checks", var speakerCorpus, var speakerCorpusOutput])
{
    try { SpeakerFocusChecks.RunCorpus(speakerCorpus, speakerCorpusOutput); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--voice-boundary-checks", var boundaryOutput])
{
    try { BanbanVoiceChecks.Run(boundaryOutput, boundariesOnly: true); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--asr-model-review", var asrModel, var asrOutput])
{
    try { BanbanVoiceChecks.Run(asrOutput, asrModel); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--voice-dialogue-review", var voiceBinding, var voiceReview]) { NativeVoiceDialogueReview.Run(voiceBinding, voiceReview); return; }
if (args is ["--voice-manual-review", var manualVoiceBinding, var manualVoiceOutput]) { NativeVoiceDialogueReview.Run(manualVoiceBinding, manualVoiceOutput, manual:true); return; }

if (args is ["--island-acceptance", var acceptanceBinding, var acceptanceOutput]) { NativeIslandAcceptanceChecks.Run("acceptance", acceptanceBinding, acceptanceOutput); return; }
if (args is ["--island-restart-write", var restartWriteBinding, var restartWriteOutput]) { NativeIslandAcceptanceChecks.Run("write", restartWriteBinding, restartWriteOutput); return; }
if (args is ["--island-restart-read", var restartReadBinding, var restartReadOutput]) { NativeIslandAcceptanceChecks.Run("read", restartReadBinding, restartReadOutput); return; }
if (args is ["--island-fullscreen-probe", var probeOutput]) { NativeIslandAcceptanceChecks.FullscreenProbe(probeOutput); return; }
if (args is ["--binding-reconnect-checks"]) { NativeIslandChecks.CheckReconnect(); return; }
if (args is ["--native-island", var bindingPath]) { NativeIslandChecks.Run(bindingPath); return; }
if (args is ["--island-visibility", var visibilityOutput]) { NativeIslandVisibilityChecks.Run(visibilityOutput); return; }
if (args is ["--island-ribbon"]) { NativeRibbonChecks.Run(); return; }
if (args is ["--island-ribbon-light"]) { NativeRibbonChecks.Run(light: true); return; }
if (args is ["--island-demo"]) { NativeDemoChecks.Run(); return; }
if (args is ["--island-timetable"]) { NativeTimetableChecks.Run(); return; }
if (args is ["--island-timetable", var timetableOutput]) { NativeTimetableChecks.Run(timetableOutput); return; }
if (args is ["--island-shout"]) { NativeShoutChecks.Run(); return; }
if (args is ["--island-arm-review", var reviewOutput]) { NativeHoldingArmReview.Run(reviewOutput); return; }
if (args is ["--island-layout-review", var layoutOutput]) { NativeIslandLayoutReview.Run(layoutOutput); return; }
if (args is ["--island-material-review"]) { NativeIslandLayoutReview.PreviewMaterial(); return; }
if (args is ["--self-study-island-checks", var noticeOutput]) { NativeSelfStudyNoticeChecks.Run(noticeOutput); return; }
if (args is ["--self-study-island-review", var noticeReviewOutput]) { NativeSelfStudyNoticeChecks.Run(noticeReviewOutput, preview: true); return; }
if (args is ["--island-glass-bounds"]) { NativeIslandGlassChecks.Run(); return; }
if (args is ["--island-material-performance", var materialPerformance]) { IslandMaterialPerformance.Run(materialPerformance); return; }
if (args is ["--island-settings-review", var settingsOutput]) { NativeIslandSettingsReview.Run(settingsOutput); return; }
if (args is ["--computer-control-review", var computerOutput]) { NativeComputerControlReview.Run(computerOutput); return; }
if (args is ["--general-computer-review", var generalOutput]) { GeneralComputerControlReview.Run(generalOutput); return; }
if (args is ["--computer-snapshot", var snapshotOutput]) { await NativeComputerControlReview.Snapshot(snapshotOutput); return; }
if (args is ["--seewo-computer-review", var seewoOutput]) { await NativeComputerControlReview.Seewo(seewoOutput); return; }
if (args is ["--office-computer-review", var officeOutput]) { OfficeComputerControlReview.Run(officeOutput); return; }
if (args is ["--presentation-create-review", var presentationOutput]) { PresentationCreationReview.Run(presentationOutput); return; }
if (args is ["--document-create-review", var documentOutput]) { DocumentCreationReview.Run(documentOutput); return; }
if (args is ["--computer-dialogue-review", var dialogueBinding, var dialogueOutput]) { NativeComputerDialogueReview.Run(dialogueBinding, dialogueOutput); return; }

var root = Path.Combine(Path.GetTempPath(), "ICeClass-offline-check-" + Guid.NewGuid().ToString("N"));
var checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new Exception(description);
    ++checks; Console.WriteLine("PASS " + description);
}
JsonObject Batch() => new() { ["id"] = Guid.NewGuid().ToString(), ["sessionId"] = Guid.NewGuid().ToString(), ["samples"] = new JsonArray(new JsonObject { ["at"] = 1 }) };
if (args is ["--crash-write", var folder])
{
    new ReadingOutbox(folder).Store(Batch());
    Environment.Exit(0); // No disposal, graceful shutdown or network flush.
}
Directory.CreateDirectory(root);
try
{
    await EnrollmentChecks.RunAsync(root, Check);
    var installDir = Directory.CreateDirectory(Path.Combine(root, "install")).FullName;
    var userDir = Path.Combine(root, "user");
    var bindings = new ReceiverConfigStore(installDir, userDir);
    var installedPath = Path.Combine(installDir, "config.json");
    var userPath = Path.Combine(userDir, "config.json");
    ReceiverConfig TestBinding(string name) => new() {
        Endpoint = "https://school.invalid", DeviceId = Guid.NewGuid().ToString(), ClassId = Guid.NewGuid().ToString(),
        ClassName = name, DeviceToken = "offline-test-" + name
    };
    var installed = TestBinding("legacy");
    var userBinding = TestBinding("user");
    Check(!bindings.CanUseDefaultBinding(installed), "a fresh installation has no default binding to reuse");
    var originalLegacy = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(installed);
    File.WriteAllBytes(installedPath, originalLegacy);
    var maintenance = ICeClass.Maintenance.ClientMaintenance.InstallTool(installDir);
    Check(File.Exists(maintenance) && Path.GetDirectoryName(maintenance) == installDir &&
        !Directory.Exists(Path.Combine(installDir, "Resources")) && File.ReadAllBytes(installedPath).SequenceEqual(originalLegacy),
        "legacy classroom update supplies standalone maintenance without moving resources or binding");
    Check(ReceiverConfig.TryRead(installedPath, out var explicitBinding), "the synthetic classroom binding is readable");
    explicitBinding.DeviceToken += "-other";
    Check(bindings.CanUseDefaultBinding(explicitBinding) && !bindings.CanUseDefaultBinding(userBinding) &&
        !File.Exists(userPath) && File.ReadAllBytes(installedPath).SequenceEqual(originalLegacy),
        "a matching legacy binding can reuse normal startup without migrating during lookup");
    bindings.Save(installed);
    Check(bindings.CanUseDefaultBinding(installed), "matching legacy and user bindings can reuse the default process");
    bindings.Save(userBinding);
    var originalUser = File.ReadAllBytes(userPath);
    Check(!bindings.CanUseDefaultBinding(installed) && !bindings.CanUseDefaultBinding(userBinding) &&
        File.ReadAllBytes(installedPath).SequenceEqual(originalLegacy) && File.ReadAllBytes(userPath).SequenceEqual(originalUser),
        "conflicting classroom bindings both stay isolated and both files are preserved byte for byte");
    Check(bindings.TryLoad(out var loaded) && loaded.DeviceId == installed.DeviceId && !File.Exists(installedPath) &&
        ReceiverConfig.TryRead(userPath, out var migrated) && migrated.DeviceId == installed.DeviceId &&
        migrated.ClassId == installed.ClassId && migrated.DeviceToken == installed.DeviceToken, "normal lookup still migrates the legacy binding to the user store");
    var installedKey = CardQuizService.BindingKey(installed);
    Check(installedKey != CardQuizService.BindingKey(userBinding), "distinct bindings have separate paper classroom keys");
    installed.Endpoint += "/";
    var migratedBytes = File.ReadAllBytes(userPath);
    Check(bindings.CanUseDefaultBinding(installed) && !bindings.CanUseDefaultBinding(userBinding) &&
        CardQuizService.BindingKey(installed) == installedKey && File.ReadAllBytes(userPath).SequenceEqual(migratedBytes),
        "a user binding can be reused with a trailing endpoint slash and keeps its classroom key");
    Check(CardQuizService.BindingKey(explicitBinding) == installedKey && bindings.CanUseDefaultBinding(explicitBinding) &&
        bindings.TryLoad(out loaded) && loaded.DeviceToken == installed.DeviceToken,
        "an explicit file with a different token reuses the user binding and its stored credential");
    var adjacentBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(explicitBinding);
    File.WriteAllBytes(installedPath, adjacentBytes);
    Check(bindings.CanUseDefaultBinding(explicitBinding) && bindings.CanUseDefaultBinding(installed) &&
        File.ReadAllBytes(installedPath).SequenceEqual(adjacentBytes) && File.ReadAllBytes(userPath).SequenceEqual(migratedBytes),
        "different tokens for the same binding reuse the default process without changing either file during lookup");
    Check(bindings.TryLoad(out loaded) && loaded.DeviceToken == explicitBinding.DeviceToken && !File.Exists(installedPath) &&
        ReceiverConfig.TryRead(userPath, out var saved) && saved.DeviceToken == explicitBinding.DeviceToken,
        "normal startup still prefers and migrates the adjacent credential for the same classroom");

    var preview = TestBinding("preview");
    preview.Endpoint = "http://127.0.0.1:19301";
    var userBeforePreview = File.ReadAllBytes(userPath);
    bindings.Save(preview);
    var previewBytes = File.ReadAllBytes(installedPath);
    Check(bindings.CanUseDefaultBinding(preview) && !bindings.CanUseDefaultBinding(installed) &&
        bindings.TryLoad(out loaded) && loaded.DeviceId == preview.DeviceId &&
        File.ReadAllBytes(installedPath).SequenceEqual(previewBytes) && File.ReadAllBytes(userPath).SequenceEqual(userBeforePreview),
        "an adjacent loopback binding takes precedence and stays separate from the saved classroom");
    var misplacedPreview = new ReceiverConfigStore(Path.Combine(root, "empty-install"), installDir);
    Check(!misplacedPreview.CanUseDefaultBinding(preview) && !misplacedPreview.TryLoad(out _),
        "a loopback binding in the user directory alone is not a default classroom");

    const string acceptanceVariable = "ICECLASS_ACCEPTANCE_PROFILE";
    var previousAcceptance = Environment.GetEnvironmentVariable(acceptanceVariable);
    try
    {
        Environment.SetEnvironmentVariable(acceptanceVariable, "1");
        var acceptanceDirectory = ReceiverConfig.InstallationProfileDirectory(installDir);
        var acceptance = new ReceiverConfigStore(acceptanceDirectory, acceptanceDirectory);
        Check(!acceptance.TryLoad(out _), "acceptance launch never falls through to the preview or user binding");
        acceptance.Save(userBinding);
        Check(acceptance.TryLoad(out var accepted) && accepted.Endpoint == userBinding.Endpoint && accepted.DeviceId == userBinding.DeviceId &&
            File.ReadAllBytes(installedPath).SequenceEqual(previewBytes) && File.ReadAllBytes(userPath).SequenceEqual(userBeforePreview),
            "acceptance launch reads its own HTTPS binding and preserves the preview and user bindings");
    }
    finally { Environment.SetEnvironmentVariable(acceptanceVariable, previousAcceptance); }

    var store = new ReadingOutbox(root);
    var shared = ReadingOutbox.Open(Path.Combine(root, "shared"));
    var nextBinding = ReadingOutbox.Open(Path.Combine(root, "shared"));
    shared.Store(Batch());
    Check(ReferenceEquals(shared, nextBinding) && nextBinding.Pending == 1, "old and new bindings share the queue while a closing window finishes saving");
    var batch = Batch(); store.Store(batch); store.Store(batch);
    Check(store.Pending == 1, "repeating an unconfirmed local write preserves one record");
    var conflict = batch.DeepClone().AsObject(); conflict["samples"] = new JsonArray();
    try { store.Store(conflict); throw new Exception("Conflicting record accepted"); } catch (InvalidDataException) { }
    Check(store.Peek()[0].ToJsonString() == batch.ToJsonString(), "conflicting local id cannot overwrite recorded data");
    store.SaveContext("{\"classId\":\"original\"}");
    var recovered = new ReadingOutbox(root);
    Check(recovered.Pending == 1 && recovered.LoadContext()!.Contains("original"), "a new store instance recovers queue and cached rules");
    recovered.Acknowledge(["../outside", Guid.NewGuid().ToString()]);
    Check(recovered.Pending == 1, "unknown and invalid acknowledgements do not remove data");
    recovered.MoveToReview(batch["id"]!.GetValue<string>(), "时间异常");
    Check(recovered.Pending == 0 && recovered.ReviewCount == 1, "rejected records remain on disk with an explanation");
    Check(Directory.GetFiles(Path.Combine(root, "review"), "*.reason.txt").Length == 1, "review reason survives restart");
    File.WriteAllText(Path.Combine(root, "pending", Guid.NewGuid() + ".json"), "incomplete{");
    File.WriteAllText(Path.Combine(root, "pending", "abandoned.json.tmp-interrupted"), "unfinished");
    recovered = new ReadingOutbox(root);
    Check(recovered.Peek().Count == 0 && recovered.ReviewCount == 2, "damaged record is retained for review and interrupted temporary write is ignored");
    await Task.WhenAll(Enumerable.Range(0, 120).Select(_ => Task.Run(() => recovered.Store(Batch()))));
    Check(recovered.Pending == 120, "concurrent disk writes retain every independent batch");
    var first = recovered.Peek(60); recovered.Acknowledge(first.Select(b => b["id"]!.GetValue<string>()));
    recovered.Acknowledge(first.Select(b => b["id"]!.GetValue<string>()));
    Check(recovered.Pending == 60, "repeated server acknowledgements remove only confirmed batches");
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(typeof(ReadingOutbox).Assembly.Location.Replace("ICeClass.dll", "ICeClass.ReceiverOfflineChecks.dll"));
    start.ArgumentList.Add("--crash-write"); start.ArgumentList.Add(Path.Combine(root, "crash"));
    using var child = Process.Start(start)!; await child.WaitForExitAsync();
    Check(child.ExitCode == 0 && new ReadingOutbox(Path.Combine(root, "crash")).Pending == 1, "an abruptly exiting process leaves its confirmed write recoverable");
    checks += await UpdateChecks.Run();
    checks += await ManualUpdateChecks.Run();
    checks += IslandChecks.Run(root);
    checks += IslandSpringChecks.Run();
    checks += IslandHoldingArmChecks.Run();
    checks += IslandScheduleChecks.Run(root);
    checks += IslandRibbonChecks.Run();
    checks += IslandDemoChecks.Run();
    checks += ComputerControlChecks.Run(root);
    Console.WriteLine($"{checks} receiver checks passed.");
}
catch (Exception error)
{
    Console.Error.WriteLine("CHECK FAILED: " + error);
    Environment.ExitCode = 1;
}
finally
{
    // Only this test's unique temporary directory is removed.
    Directory.Delete(root, true);
}
