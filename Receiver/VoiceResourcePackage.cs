using System.Security.Cryptography;
using System.Text.Json;
using ICeClass.Updates;

namespace ICeClass.Receiver;

internal static class VoiceResourcePackage
{
    internal static bool TryRun(string[] args)
    {
        if (args is not ["--classroom-install-catalog", var directory, "offline" or "light"]) return false;
        try
        {
            Console.WriteLine(ReadCatalog(directory, args[2] == "offline"));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 1;
        }
        return true;
    }

    private static string ReadCatalog(string directory, bool offline)
    {
        var voice = new List<VoiceResourceFile>();
        if (offline)
        {
            voice.AddRange(VoiceResourceFiles.Resources.Files);
            foreach (var group in new[] { "", "Asr/", "Tts/", "Vad/", "Speaker/" })
            {
                var path = "VoiceResources/" + group + "manifest.json";
                using var manifest = typeof(VoiceResourcePackage).Assembly.GetManifestResourceStream(VoiceResources.LogicalName(path))
                    ?? throw new InvalidDataException("缺少语音资源清单。");
                voice.Add(new(path, manifest.Length, Convert.ToHexString(SHA256.HashData(manifest))));
            }
        }

        const string executable = "ICeClass.exe";
        var manifestPath = IncrementalUpdates.SafePath(directory, "update-plan.json");
        var signaturePath = IncrementalUpdates.SafePath(directory, "update-plan.sig");
        var planFiles = new Dictionary<string, UpdateFile>(StringComparer.Ordinal);
        if (Path.Exists(manifestPath) || Path.Exists(signaturePath))
        {
            var plan = UpdateTrust.Pinned.Verify(Convert.ToBase64String(ReadSmallFile(manifestPath, 128 * 1024)),
                System.Text.Encoding.ASCII.GetString(ReadSmallFile(signaturePath, 2048)), executable);
            if (IncrementalUpdates.ParseVersion(plan.Version) != typeof(VoiceResourcePackage).Assembly.GetName().Version)
                throw new InvalidDataException("发布清单与安装程序的版本不一致。");
            planFiles = plan.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
            foreach (var file in voice)
                if (!planFiles.TryGetValue(file.Path, out var signed) ||
                    !IncrementalUpdates.MatchesReleaseFile(file.Size, file.Sha256, signed.Size, signed.Sha256))
                    throw new InvalidDataException("语音资源与签名发布清单不一致。");
        }

        return JsonSerializer.Serialize(new
        {
            program = planFiles.GetValueOrDefault(executable),
            videoBooth = planFiles.GetValueOrDefault("VoiceResources/VideoBooth.zip"),
            webView2 = planFiles.GetValueOrDefault("VoiceResources/WebView2-x64.cab"),
            voice,
        }, IncrementalUpdates.Json);
    }

    private static byte[] ReadSmallFile(string path, int maxSize)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 || stream.Length > maxSize)
            throw new InvalidDataException("发布清单或签名的长度无效。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
