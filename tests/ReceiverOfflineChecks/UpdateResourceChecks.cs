using System.Net;
using System.Text.Json;
using ICeClass.Receiver;
using ICeClass.Updates;

internal static class UpdateResourceChecks
{
    internal static async Task Run(string releaseDirectory, string output)
    {
        const string executableName = "ICeClass.exe";
        const string previousVersion = "0.0.0";
        var manifest = File.ReadAllBytes(Path.Combine(releaseDirectory, "update-plan.json"));
        var signedManifest = Convert.ToBase64String(manifest);
        var signature = File.ReadAllText(Path.Combine(releaseDirectory, "update-plan.sig")).Trim();
        var signed = UpdateTrust.Pinned.Verify(signedManifest, signature, executableName);
        var plan = new UpdatePlan
        {
            Available = true,
            Version = signed.Version,
            SignedManifest = signedManifest,
            Signature = signature,
            Files = signed.Files.Select(file => file with
            {
                DownloadUrl = "/payload/" + file.Sha256,
                Deltas = file.Deltas.Select(delta => delta with { DownloadUrl = "/payload/" + delta.Sha256 }).ToList(),
            }).ToList(),
        };
        var install = Path.GetFullPath(output);
        Directory.CreateDirectory(install);
        if (Directory.EnumerateFileSystemEntries(install).Any())
            throw new InvalidOperationException("Use a new empty resource review directory.");
        var existing = Path.Combine(install, executableName);
        const string installedContents = "previous full offline application";
        File.WriteAllText(existing, installedContents);
        var transport = new Payloads(Path.GetFullPath(Path.Combine(releaseDirectory, "payloads")));
        using var client = new HttpClient(transport);
        var prepared = await IncrementalUpdates.PrepareAsync(new Uri("https://school.example/"), plan, install,
            executableName, previousVersion, client, "fixture", VoiceResourceFiles.OpenUpdateResource, null, default);
        var application = plan.Files.Single(f => f.Path == executableName);
        var runtime = plan.Files.SingleOrDefault(f => f.Path == ClassroomWebViewPackage.UpdatePath);
        var videoBooth = plan.Files.SingleOrDefault(f => f.Path == ClassroomPluginPackage.BundledArchivePath);
        var expectedDownloads = plan.Files.Where(f => f == application || f == runtime || f == videoBooth)
            .Select(f => f.DownloadUrl);
        if (!transport.Requests.SequenceEqual(expectedDownloads))
            throw new Exception("Expected only the application and the supplied WebView2 and VideoBooth packages to download.");
        if (prepared.Files.Count != plan.Files.Count || File.ReadAllText(existing) != installedContents)
            throw new Exception("Resource preparation changed installed files or lost a required file.");
        foreach (var file in prepared.Files)
        {
            if (!await IncrementalUpdates.MatchesAsync(file.StagedPath ?? Path.Combine(install, file.Path), file.Size, file.Sha256, default))
                throw new Exception($"{file.Path} did not match its signed release payload.");
        }
        if (UpdateInstaller.LoadPending(install, executableName, previousVersion)?.Version != plan.Version)
            throw new Exception("The prepared update was not ready for the next startup.");
        var resources = plan.Files.Where(f => f != application && f != runtime && f != videoBooth);
        var report = new {
            passed = true, version = plan.Version, requiredFiles = plan.Files.Count,
            modelRequests = 0, applicationRequests = 1, runtimeRequests = runtime is null ? 0 : 1,
            videoBoothRequests = videoBooth is null ? 0 : 1, reusedResourceBytes = resources.Sum(f => f.Size),
            applicationBytes = application.Size, preservedOriginal = true, readyForNextStartup = true,
        };
        File.WriteAllText(Path.Combine(install, "resource-review.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(report));
    }

    private sealed class Payloads(string directory) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Headers.Authorization?.ToString() != "Bearer fixture") throw new Exception("Missing classroom authentication.");
            Requests.Add(request.RequestUri!.AbsolutePath);
            var hash = request.RequestUri!.AbsolutePath["/payload/".Length..];
            if (!IncrementalUpdates.ValidHash(hash)) throw new Exception("Invalid review payload.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(Path.Combine(directory, hash))) });
        }
    }
}
