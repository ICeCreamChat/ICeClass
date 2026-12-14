using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ICeClass.Receiver;

internal sealed record PendingEnrollment(string Endpoint, string Proof, string? SchoolCode,
    string? ClassId, string DeviceName, bool StartWithWindows, DateTimeOffset CreatedAtUtc = default)
{
    internal bool IsExpired => DateTimeOffset.UtcNow - CreatedAtUtc >= TimeSpan.FromHours(24);

    internal string? RecoveryProblem(Uri address)
    {
        if (IsExpired) return "上次绑定已超过 24 小时，无法自动核对。请联系管理员核对设备列表后重新绑定。";
        if (!string.Equals(Endpoint, ReceiverConfig.NormalizeEndpoint(address.AbsoluteUri), StringComparison.OrdinalIgnoreCase))
            return "上次绑定使用了另一平台。请改回原网址核对，或放弃上次核对后重新绑定。";
        return null;
    }
}

// Only the local user can reopen the protected device credentials. A device name
// is not an identity. Never copy a journal to a new device or another school.
internal sealed class EnrollmentJournal(string root)
{
    private string PendingPath => Path.Combine(root, "pending.json");
    private string SchoolPath(string endpoint, string school) => Path.Combine(root,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            ReceiverConfig.NormalizeEndpoint(endpoint).ToLowerInvariant() + "\n" + school.ToLowerInvariant()))) + ".json");

    internal static EnrollmentJournal For(Uri endpoint) => new(Path.Combine(
        endpoint.IsLoopback || ReceiverConfig.UsesAcceptanceProfile
            ? ReceiverConfig.InstallationProfileDirectory(AppContext.BaseDirectory) : ReceiverPaths.ReceiverDirectory,
        "Enrollment"));

    private static void Store(string path, string json, bool replace)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, path, replace);
    }

    internal PendingEnrollment? Pending
    {
        get
        {
            if (!File.Exists(PendingPath)) return null;
            try
            {
                var pending = JsonSerializer.Deserialize<PendingEnrollment>(File.ReadAllText(PendingPath));
                if (pending is not null && !string.IsNullOrWhiteSpace(pending.Endpoint))
                {
                    var proof = ReceiverConfig.UnprotectToken(pending.Proof);
                    if (proof.Length == 64 && proof.All(char.IsAsciiHexDigit))
                        return pending with
                        {
                            Proof = proof,
                            // Older journals have no timestamp. Restarting must not extend their lifetime.
                            CreatedAtUtc = pending.CreatedAtUtc == default ? File.GetLastWriteTimeUtc(PendingPath) : pending.CreatedAtUtc
                        };
                }
            }
            catch (JsonException) { }
            throw new InvalidDataException("上次核对记录损坏或无法解密。请联系管理员核对设备列表后重新绑定。");
        }
    }
    internal void Complete() => File.Delete(PendingPath);

    internal async Task<bool> DiscardAsync(Func<Task<bool>> confirm)
    {
        // A damaged record must also be discardable. Never discard a replacement written during confirmation.
        var original = File.ReadAllBytes(PendingPath);
        if (!await confirm()) return false;
        if (!original.AsSpan().SequenceEqual(File.ReadAllBytes(PendingPath)))
            throw new InvalidOperationException("待核对记录已变化，请重新核对。");
        Complete();
        return true;
    }

    internal PendingEnrollment Begin(Uri endpoint, ReceiverConfig? current, string? schoolCode,
        string? classId, string name, bool startup)
    {
        if (current is not null && string.Equals(ReceiverConfig.NormalizeEndpoint(endpoint.AbsoluteUri),
            ReceiverConfig.NormalizeEndpoint(current.Endpoint), StringComparison.OrdinalIgnoreCase))
            Store(SchoolPath(current.Endpoint, EnrollmentWindow.TokenSchool(current.DeviceToken)),
                JsonSerializer.Serialize(ReceiverConfig.ProtectedCopy(current)), replace: true);
        var pending = new PendingEnrollment(ReceiverConfig.NormalizeEndpoint(endpoint.AbsoluteUri),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
            classId is null ? null : schoolCode, classId, name, startup, DateTimeOffset.UtcNow);
        Store(PendingPath, JsonSerializer.Serialize(pending with { Proof = ReceiverConfig.ProtectToken(pending.Proof) }),
            replace: false);
        return pending;
    }

    private static ReceiverConfig? Read(string path)
    {
        if (!File.Exists(path)) return null;
        if (ReceiverConfig.TryRead(path, out var config)) return config;
        throw new InvalidDataException("无法核对本机的绑定记录，请联系管理员，不要重复注册。");
    }

    internal ReceiverConfig? Prior(Uri endpoint, string school)
    {
        var prior = Read(SchoolPath(endpoint.AbsoluteUri, school));
        if (prior is not null && (!string.Equals(ReceiverConfig.NormalizeEndpoint(endpoint.AbsoluteUri),
            ReceiverConfig.NormalizeEndpoint(prior.Endpoint), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(EnrollmentWindow.TokenSchool(prior.DeviceToken), school, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("本机保留的设备与学校不匹配，请联系管理员核对。");
        return prior;
    }
}
