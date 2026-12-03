using System.Text.Json;
using System.Text.Json.Nodes;
using ICeClass.Receiver;

internal static class FileAccessReview
{
    internal static async Task Run(string output)
    {
        output = Path.GetFullPath(output);
        var checks = new List<string>();
        void Check(bool condition, string label) { if (!condition) throw new Exception(label); checks.Add(label); }
        var policyChecks = ComputerControlChecks.Run(Path.Combine(output, "policy-checks"));
        var selected = Path.Combine(output, "selected");
        var outside = Path.Combine(output, "outside");
        var state = Path.Combine(output, "state");
        var fixtureFile = Path.Combine(selected, "lesson.txt");
        var settings = Path.Combine(state, "settings.json");
        Directory.CreateDirectory(selected);
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(state);
        File.WriteAllText(fixtureFile, "synthetic lesson");
        File.WriteAllText(Path.Combine(selected, "inert.ps1"), "fixture only");
        File.WriteAllText(Path.Combine(outside, "other.txt"), "synthetic lesson");

        var binding = new ReceiverConfig { Endpoint = "https://p0-4.invalid", DeviceId = "fixture-device", ClassId = "fixture-class" };
        var prompts = 0;
        var visualRuns = 0;
        var paperWrites = 0;
        var recycleRuns = 0;
        var promptVisible = false;
        bool? promptIncludesInput = null;
        var localApproved = true;
        TaskCompletionSource<bool>? promptOpened = null;
        TaskCompletionSource<bool>? decision = null;
        async Task Confirm(string target, bool includesInput, Func<CancellationToken, Task> approved, CancellationToken token)
        {
            if (target != "synthetic app · worksheet") throw new InvalidOperationException("wrong confirmation target");
            prompts++;
            promptIncludesInput = includesInput;
            promptVisible = true;
            try
            {
                promptOpened?.TrySetResult(true);
                if (!(decision is null ? localApproved : await decision.Task.WaitAsync(token)))
                    throw new InvalidOperationException("local denial fixture");
                await approved(token);
            }
            finally { promptVisible = false; }
        }
        Task<JsonObject> WindowAction(string action, JsonElement args, IReadOnlyList<AgentApplication> applications, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (action == "describe_capture_target") return Task.FromResult(new JsonObject { ["label"] = "synthetic app · worksheet" });
            if (action == "recycle_file")
            {
                recycleRuns++;
                return Task.FromResult(new JsonObject { ["verified"] = true });
            }
            if (action == "capture_window" || ClassroomAgentWindows.IsVisualInput(action))
            {
                if (!promptVisible) throw new InvalidOperationException("vision called outside local confirmation");
                visualRuns++;
            }
            else if (action != "inspect_controls") throw new InvalidOperationException("unexpected fixture action");
            return Task.FromResult(new JsonObject { ["screenshot"] = new JsonObject { ["dataUrl"] = "data:image/png;base64,AA==" } });
        }
        using var agent = new ClassroomAgentService(stateRoot: state, captureApproval: Confirm, windowOperation: WindowAction,
            paperOperation: (_, _, args, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (args.GetProperty("action").GetString() == "paper_collect") paperWrites++;
                return Task.FromResult(new JsonObject { ["verified"] = true });
            });
        JsonElement Command(object parameters, ReceiverConfig? config = null, string? id = null)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return JsonSerializer.SerializeToElement(new { commandId = id ?? Guid.NewGuid().ToString(),
                deviceId = (config ?? binding).DeviceId, classId = (config ?? binding).ClassId, issuedAt = now, expiresAt = now + 25000, parameters });
        }
        Task<JsonObject> RunAction(object parameters, ReceiverConfig? config = null) => agent.ExecuteAsync(Command(parameters, config), config ?? binding, default);
        Task<JsonObject> List(string folder) => RunAction(new { action = "list_files", folderPath = folder });
        static bool Success(JsonObject reply) => reply["success"]?.GetValue<bool>() == true;
        static bool Cancelled(JsonObject reply) => reply["cancelled"]?.GetValue<bool>() == true;
        static bool HasFrame(JsonObject reply) => reply["result"]?["screenshot"]?["dataUrl"] is not null;
        var capture = new { action = "capture_window", targetId = "fixture-window" };
        var click = new { action = "click_window", targetId = "fixture-window", screenshotId = "prior-fixture-frame", x = 0, y = 0 };

        try
        {
            Check(!Success(await List(selected)) && !File.Exists(settings), "unconfigured remote access is denied without writing settings");
            foreach (var legacy in new[] { "{", JsonSerializer.Serialize(new { Enabled = true, AllowInteraction = true, Folders = new[] { selected } }),
                JsonSerializer.Serialize(new { Enabled = true, AllowInteraction = true, AllowAllFolders = true, AllowWindowCapture = true,
                    Applications = new[] { Path.Combine(output, "offline.exe") }, Folders = new[] { selected } }) })
            {
                File.WriteAllText(settings, legacy);
                Check(!Success(await List(selected)) && !Success(await RunAction(capture)), "corrupt or legacy flags cannot grant remote access");
                Check(File.ReadAllText(settings) == legacy, "automatic reads leave the existing file unchanged");
            }
            var policy = agent.LoadLocalPolicy();
            Check(!policy.Enabled && !policy.AllowAllFolders && policy.Folders.SequenceEqual(new[] { selected }) &&
                policy.Applications.Single().EndsWith("offline.exe", StringComparison.Ordinal), "migration preserves the saved application and folder lists");
            policy.Enabled = true;
            agent.SaveLocalPolicy(policy, binding);
            var loaded = agent.LoadLocalPolicy();
            Check(loaded.HasConsent(binding) && loaded.Enabled && !loaded.AllowInteraction && !loaded.AllowAllFolders && !loaded.AllowWindowCapture &&
                loaded.Applications.SequenceEqual(policy.Applications) && loaded.Folders.SequenceEqual(policy.Folders), "explicit local save grants only the chosen permissions");
            var listed = await List(selected);
            Check(Success(listed) && listed["result"]!["files"]!.AsArray().Single()!["name"]!.GetValue<string>() == "lesson.txt", "selection lists only supported files in the chosen folder");
            Check(!Success(await List(outside)), "another local folder is refused");
            var pages = Path.Combine(selected, "pages");
            Directory.CreateDirectory(pages);
            for (var index = 0; index < 85; index++) File.WriteAllText(Path.Combine(pages, $"page-{index:D3}.txt"), "fixture");
            var firstPage = (await List(pages))["result"]!;
            var secondPage = (await RunAction(new { action = "list_files", folderPath = pages, offset = firstPage["nextOffset"]!.GetValue<int>() }))["result"]!;
            Check(firstPage["files"]!.AsArray().Concat(secondPage["files"]!.AsArray()).Select(file => file!["name"]!.GetValue<string>()).Distinct().Count() == 85,
                "the selected directory can be browsed across pages");
            var recursive = (await RunAction(new { action = "list_files", folderPath = selected, query = "page-084", recursive = true }))["result"]!;
            Check(recursive["files"]!.AsArray().Single()!["name"]!.GetValue<string>() == "page-084.txt", "recursive search still finds files in selected subfolders");
            foreach (var unsafePath in new[] { "../outside", selected + "\\..\\outside", selected + ".", @"\\fixture.invalid\share",
                @"\\?\" + selected, @"//?/" + selected, selected + ":stream", Path.GetPathRoot(selected)![..2] + "outside" })
                Check(!Success(await List(unsafePath)), "disallowed path syntax is rejected");
            var junction = Path.Combine(selected, "junction");
            if (Directory.Exists(junction) && (File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0)
            {
                Check(!Success(await List(junction)), "a junction inside a selected folder is refused");
                Check(!new ClassroomAgentPolicy { Folders = [junction] }.FolderAllowed(junction), "a selected root cannot itself be a junction");
                Check(!new ClassroomAgentPolicy { Folders = [Path.Combine(junction, "child")] }.FolderAllowed(Path.Combine(junction, "child")),
                    "a selected root cannot sit below a junction");
            }
            else Console.WriteLine("junction checks need a synthetic selected/junction fixture");
            var hardLink = Path.Combine(selected, "hardlink.txt");
            if (File.Exists(hardLink)) Check(!policy.FileAllowed(hardLink), "a hard link does not import another path's document into a selected folder");

            var otherBinding = new ReceiverConfig { Endpoint = binding.Endpoint, DeviceId = binding.DeviceId, ClassId = "new-class" };
            Check(!Success(await RunAction(new { action = "list_files", folderPath = selected }, otherBinding)), "local consent cannot be reused after rebinding");
            var otherEndpoint = new ReceiverConfig { Endpoint = "https://other.invalid", DeviceId = binding.DeviceId, ClassId = binding.ClassId };
            Check(!Success(await RunAction(new { action = "list_files", folderPath = selected }, otherEndpoint)), "local consent is scoped to the school endpoint");
            foreach (var action in new[] { "shell", "paper_unsupported", "math_capture", "describe_capture_target" })
                Check(!Success(await RunAction(new { action })), "operations absent from the remote allowlist are rejected");
            Check(!Success(await RunAction(capture)) && prompts == 0, "read permission alone cannot capture or prompt");
            Check(!Success(await RunAction(new { action = "paper_collect" })) && paperWrites == 0, "read permission cannot alter the paper classroom");
            Check(Success(await RunAction(new { action = "paper_status" })), "the established paper read remains available with local consent");

            policy.AllowWindowCapture = true;
            agent.SaveLocalPolicy(policy, binding);
            Check(!Success(await RunAction(click)) && visualRuns == 0 && prompts == 0, "visual input also requires interaction permission");
            localApproved = false;
            Check(!Success(await RunAction(capture)) && visualRuns == 0 && prompts == 1, "local refusal keeps the image worker idle");
            localApproved = true;
            var sentUnderNotice = false;
            JsonObject? delivered = null;
            await agent.ExecuteAndReplyAsync(Command(capture), binding, default, (reply, _) =>
            {
                delivered = reply;
                sentUnderNotice = Success(reply) && HasFrame(reply) && promptVisible && promptIncludesInput == false;
                return Task.CompletedTask;
            });
            Check(sentUnderNotice && visualRuns == 1 && !promptVisible && !HasFrame(delivered!), "a one-time local approval stays visible through frame delivery and releases frame data afterward");
            Check(!Success(await RunAction(new { action = "inspect_controls", targetId = "fixture-window" })), "non-visual commands cannot return images even if an adapter returns one");

            policy.AllowInteraction = true;
            agent.SaveLocalPolicy(policy, binding);
            var visualResponse = false;
            await agent.ExecuteAndReplyAsync(Command(click), binding, default, (reply, _) =>
            {
                visualResponse = Success(reply) && HasFrame(reply) && promptVisible && promptIncludesInput == true;
                return Task.CompletedTask;
            });
            Check(visualResponse && visualRuns == 2 && prompts == 3, "visual input and automatic follow-up images require their own local approval");
            var id = Guid.NewGuid();
            var write = new { action = "paper_collect" };
            Check(Success(await agent.ExecuteAsync(Command(write, id: id.ToString("D")), binding, default)), "a supported mutation executes with local permission");
            using (var restarted = new ClassroomAgentService(stateRoot: state, paperOperation: (_, _, _, _) =>
                { paperWrites++; return Task.FromResult(new JsonObject()); }))
                Check(!Success(await restarted.ExecuteAsync(Command(write, id: id.ToString("N")), binding, default)) && paperWrites == 1,
                    "a restarted receiver does not repeat any accepted mutation under another spelling of the same ID");
            Check(Directory.GetFiles(Path.Combine(state, "receipts"), "*.json", SearchOption.AllDirectories).All(file => new FileInfo(file).Length == 0),
                "the replay markers contain no captured data or previous results");

            var earlierListing = Command(new { action = "list_files", folderPath = selected });
            var fileId = (await agent.ExecuteAsync(earlierListing, binding, default))["result"]!["files"]![0]!["id"]!.GetValue<string>();
            var observedAt = File.GetLastWriteTimeUtc(fixtureFile);
            File.Move(fixtureFile, Path.Combine(outside, "previous-lesson.txt"));
            File.WriteAllText(fixtureFile, "synthetic lesson");
            File.SetLastWriteTimeUtc(fixtureFile, observedAt);
            Check(!Success(await RunAction(new { action = "recycle_file", fileId })) && recycleRuns == 0,
                "replacing a file with another of the same length and timestamp invalidates its observed identity");
            policy.Folders = [];
            agent.SaveLocalPolicy(policy, binding);
            Check(!Success(await agent.ExecuteAsync(earlierListing, binding, default)), "a repeated read cannot return an old result after scope revocation");
            Check(!Success(await RunAction(new { action = "recycle_file", fileId })) && recycleRuns == 0, "an old file identity cannot bypass revoked access");

            policy.AllowAllFolders = true;
            agent.SaveLocalPolicy(policy, binding);
            Check(Success(await List(outside)), "explicit all-folders consent permits browsing another ordinary local fixture folder");
            if (Directory.Exists(junction)) Check(!Success(await List(junction)), "all-folders access still rejects junctions");
            if (File.Exists(hardLink)) Check(!policy.FileAllowed(hardLink), "all-folders access also rejects hard links");
            var scripts = (await List(selected))["result"]!["files"]!.AsArray();
            var script = scripts.Single(file => file!["name"]!.GetValue<string>() == "inert.ps1")!;
            Check(script["canOpen"]!.GetValue<bool>() == false && !Success(await RunAction(new { action = "open_file", fileId = script["id"]!.GetValue<string>() })),
                "browsing all folders does not allow scripts to launch as documents");
            Check(!Success(await RunAction(new { action = "open_app", appId = "non-selected-app", arguments = "fixture only" })), "remote parameters cannot select an unapproved executable");

            promptOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = RunAction(capture);
            await promptOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!Success(await List(selected)) && visualRuns == 2, "no second command runs while a prompt awaits local approval");
            policy.AllowWindowCapture = false;
            agent.SaveLocalPolicy(policy, binding);
            Check(Cancelled(await pending) && visualRuns == 2 && !promptVisible, "revoking capture closes an unapproved prompt before the worker runs");
            decision.TrySetResult(true);
            decision = null;
            var lastPrompt = prompts;
            Check(!Success(await RunAction(click)) && prompts == lastPrompt, "interaction and full folder access do not authorize visual input after capture revocation");

            policy.AllowWindowCapture = true;
            agent.SaveLocalPolicy(policy, binding);
            var sendStarted = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sendFinished = false;
            var waitingToSend = agent.ExecuteAndReplyAsync(Command(capture), binding, default, async (reply, token) =>
            {
                sendStarted.TrySetResult(reply);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                sendFinished = true;
            });
            var buffered = await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(HasFrame(buffered) && promptVisible, "the notice remains open while the image reply waits for transport");
            policy.Enabled = false;
            agent.SaveLocalPolicy(policy, binding);
            try { await waitingToSend; throw new Exception("an in-flight image reply was not cancelled"); }
            catch (OperationCanceledException) { }
            Check(!sendFinished && !HasFrame(buffered) && !promptVisible, "master revocation cancels transport and clears buffered frame data");
            Check(!Success(await RunAction(new { action = "stop" })) && !Success(await List(selected)), "disabled remote control rejects new requests including remote stop");

            Console.WriteLine($"{checks.Count} remote permission checks passed in addition to {policyChecks} policy checks.");
        }
        finally { File.WriteAllText(Path.Combine(output, "checks.json"), JsonSerializer.Serialize(new { policyChecks, checks }, new JsonSerializerOptions { WriteIndented = true })); }
    }
}
