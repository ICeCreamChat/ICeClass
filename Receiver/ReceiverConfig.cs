using System.Text.Json;
using System.Security.Cryptography;

namespace ICeClass.Receiver;

public sealed class ReceiverConfig
{
    public const string DefaultEndpoint = "https://iceclass.icecreamchat.top";
    public string Endpoint { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string DeviceToken { get; set; } = "";
    public long BindingVersion { get; set; }
    internal ReceiverConfig Snapshot() => (ReceiverConfig)MemberwiseClone();
    internal bool SameClassroom(ReceiverConfig other) =>
        NormalizeEndpoint(Endpoint) == NormalizeEndpoint(other.Endpoint) && DeviceId == other.DeviceId &&
        DeviceToken == other.DeviceToken && ClassId == other.ClassId && BindingVersion == other.BindingVersion;
    internal string VersionHeader => BindingVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
    internal void ScopeRequest(System.Net.Http.HttpRequestMessage request)
    {
        request.Headers.Add("X-ICeClass-Class", ClassId);
        request.Headers.Add("X-ICeClass-Binding", VersionHeader);
    }
    public string ClassId { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string DeviceName { get; set; } = "教室电脑";
    public bool StartWithWindows { get; set; } = true;

    internal static bool UsesAcceptanceProfile => Environment.GetEnvironmentVariable("ICECLASS_ACCEPTANCE_PROFILE") == "1";
#if ICECLASS_FIELD_TRIAL
    internal static bool FieldTrial => true;
#else
    internal static bool FieldTrial => false;
#endif
    internal static bool AllowsInstallIntegration => !UsesAcceptanceProfile && !FieldTrial;
    internal const string LocalReviewEndpoint = "http://127.0.0.1:8838";
    internal static bool LocalReview => UsesAcceptanceProfile && !FieldTrial &&
        Environment.GetEnvironmentVariable("ICECLASS_LOCAL_REVIEW") == "1";
    // Ordinary acceptance copies may carry a school binding. Never bring them online.
    internal bool AllowsClassroomConnection => !UsesAcceptanceProfile ||
        (LocalReview && NormalizeEndpoint(Endpoint) == LocalReviewEndpoint);
    internal static string InstallationProfileDirectory(string installation) => UsesAcceptanceProfile
        ? Path.Combine(installation, "AcceptanceProfile") : installation;
    private static ReceiverConfigStore Store => new(FieldTrial && !UsesAcceptanceProfile ? null : InstallationProfileDirectory(AppContext.BaseDirectory),
        UsesAcceptanceProfile ? InstallationProfileDirectory(AppContext.BaseDirectory) : ReceiverPaths.ReceiverDirectory);

    public static string? TryLoadDefaultEndpoint()
    {
        if (LocalReview) return LocalReviewEndpoint;
        foreach (var path in new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Resources", "cloud-url.txt"),
            Path.Combine(AppContext.BaseDirectory, "cloud-url.txt"),
            Path.Combine(AppContext.BaseDirectory, "receiver-defaults.json"),
        })
        {
            try
            {
                if (!File.Exists(path)) continue;
                var value = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? JsonSerializer.Deserialize<ReceiverDefaults>(File.ReadAllText(path))?.Endpoint
                    : File.ReadAllText(path).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                var endpoint = NormalizeEndpoint(value ?? "");
                if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
                {
                    return endpoint;
                }
            }
            catch
            {
                // A malformed optional defaults file should fall back to the editable setup form.
            }
        }
        return DefaultEndpoint;
    }

    public static bool TryLoad(out ReceiverConfig config)
    {
        if (!Store.TryLoad(out config)) return false;
        return true;
    }

    internal static ReceiverConfig SavePreferences(ReceiverConfig expected, string deviceName, bool startup)
    {
        var saved = Store.SavePreferences(expected, deviceName, startup);
        if (AllowsInstallIntegration) StartupManager.SetEnabled(saved);
        return saved;
    }

    internal static bool CanUseDefaultBinding(ReceiverConfig requested) => Store.CanUseDefaultBinding(requested);

    internal static bool HasBindingFile() => Store.HasBindingFile();

    internal static bool IsCurrentIdentity(ReceiverConfig config) => Store.IsCurrentIdentity(config);
    internal static bool TrySaveBindingUpdate(ReceiverConfig config) => Store.TrySaveBindingUpdate(config);

    public static void Save(ReceiverConfig config, bool updateStartup = true)
    {
        Store.Save(config);
        if (updateStartup && AllowsInstallIntegration) StartupManager.SetEnabled(config);
    }

    public static string NormalizeEndpoint(string endpoint) => endpoint.Trim().TrimEnd('/');

    internal static ReceiverConfig ProtectedCopy(ReceiverConfig config) => new()
    {
        Endpoint = NormalizeEndpoint(config.Endpoint),
        DeviceId = config.DeviceId,
        DeviceToken = ProtectToken(config.DeviceToken),
        BindingVersion = config.BindingVersion,
        ClassId = config.ClassId,
        ClassName = config.ClassName,
        DeviceName = config.DeviceName,
        StartWithWindows = config.StartWithWindows,
    };

    internal static bool IsPreview(ReceiverConfig config) => UsesAcceptanceProfile ||
        Uri.TryCreate(config.Endpoint, UriKind.Absolute, out var uri) && uri.IsLoopback;

    internal static bool TryRead(string path, out ReceiverConfig config)
    {
        config = new ReceiverConfig();
        try
        {
            if (!File.Exists(path)) return false;
            var loaded = JsonSerializer.Deserialize<ReceiverConfig>(File.ReadAllText(path));
            if (loaded is null || string.IsNullOrWhiteSpace(loaded.DeviceId) ||
                !Uri.TryCreate(loaded.Endpoint, UriKind.Absolute, out var endpoint) ||
                !(endpoint.Scheme == Uri.UriSchemeHttps || (endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback))) return false;
            if (LocalReview && !loaded.AllowsClassroomConnection) return false;
            loaded.DeviceToken = UnprotectToken(loaded.DeviceToken);
            if (string.IsNullOrWhiteSpace(loaded.DeviceToken)) return false;
            config = loaded;
            return true;
        }
        catch { return false; }
    }

    internal static string ProtectToken(string token)
    {
        if (!OperatingSystem.IsWindows() || token.StartsWith("dpapi:", StringComparison.Ordinal)) return token;
        var protectedBytes = ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser);
        return "dpapi:" + Convert.ToBase64String(protectedBytes);
    }

    internal static string UnprotectToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return "";
        if (!token.StartsWith("dpapi:", StringComparison.Ordinal)) return token;
        if (!OperatingSystem.IsWindows()) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(token[6..]), null, DataProtectionScope.CurrentUser);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return "";
        }
    }

    private sealed class ReceiverDefaults
    {
        public string Endpoint { get; set; } = "";
    }
}

internal sealed class ReceiverConfigStore(string? installationDirectory, string userDataDirectory)
{
    private static readonly object Sync = new();
    private string? LegacyPath => installationDirectory is null ? null : Path.Combine(installationDirectory, "config.json");
    private string UserPath => Path.Combine(userDataDirectory, "config.json");

    public bool HasBindingFile() => (LegacyPath is { } legacy && IsPresent(legacy)) || IsPresent(UserPath);

    private static bool IsPresent(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static bool SameBinding(ReceiverConfig first, ReceiverConfig second) =>
        ReceiverConfig.NormalizeEndpoint(first.Endpoint) == ReceiverConfig.NormalizeEndpoint(second.Endpoint) &&
        first.DeviceId == second.DeviceId && first.ClassId == second.ClassId;

    public bool CanUseDefaultBinding(ReceiverConfig requested)
    {
        lock (Sync)
        {
            if (LegacyPath is not { } legacyPath || !ReceiverConfig.TryRead(legacyPath, out var legacy))
                return ReceiverConfig.TryRead(UserPath, out var user) && !ReceiverConfig.IsPreview(user) && SameBinding(user, requested);

            if (!SameBinding(legacy, requested)) return false;
            // Normal startup migrates a non-preview legacy file over the user file.
            return ReceiverConfig.IsPreview(legacy) || !File.Exists(UserPath) ||
                (ReceiverConfig.TryRead(UserPath, out var destination) && SameBinding(destination, requested));
        }
    }

    public bool TryLoad(out ReceiverConfig config)
    {
        lock (Sync)
        {
            if (LegacyPath is { } legacyPath && ReceiverConfig.TryRead(legacyPath, out config))
            {
                // Local QA copies keep their separate configuration and never replace a real classroom's binding.
                if (ReceiverConfig.IsPreview(config)) return true;
                try
                {
                    Write(UserPath, config);
                    if (ReceiverConfig.TryRead(UserPath, out var verified) &&
                        verified.DeviceId == config.DeviceId && verified.DeviceToken == config.DeviceToken)
                        File.Delete(legacyPath);
                }
                catch (Exception error) { AppLog.Error("Migrate classroom configuration failed; original retained", error); }
                return true;
            }
            return ReceiverConfig.TryRead(UserPath, out config) && !ReceiverConfig.IsPreview(config);
        }
    }

    public void Save(ReceiverConfig config)
    {
        lock (Sync)
            Write(ReceiverConfig.IsPreview(config) && LegacyPath is { } legacyPath ? legacyPath : UserPath, config);
    }

    // A notification from the old socket can arrive while the settings window is switching schools.
    // Compare the credential too: same-school re-enrollment keeps the device id but rotates its token.
    private bool ReadCurrent(ReceiverConfig expected, out ReceiverConfig current)
    {
        if (LegacyPath is not { } legacy || !ReceiverConfig.TryRead(legacy, out current))
        {
            if (!ReceiverConfig.TryRead(UserPath, out current) || ReceiverConfig.IsPreview(current)) return false;
        }
        return ReceiverConfig.NormalizeEndpoint(current.Endpoint) == ReceiverConfig.NormalizeEndpoint(expected.Endpoint) &&
            current.DeviceId == expected.DeviceId && current.DeviceToken == expected.DeviceToken;
    }

    public bool IsCurrentIdentity(ReceiverConfig config)
    {
        lock (Sync) return ReadCurrent(config, out var current) && current.ClassId == config.ClassId &&
            current.BindingVersion == config.BindingVersion;
    }

    public ReceiverConfig SavePreferences(ReceiverConfig expected, string deviceName, bool startup)
    {
        lock (Sync)
        {
            if (!ReadCurrent(expected, out var current) || current.ClassId != expected.ClassId ||
                current.BindingVersion != expected.BindingVersion)
                throw new InvalidOperationException("班级绑定已更新，请关闭并重新打开教室设置，核对班级后再保存。");
            if (deviceName != expected.DeviceName) current.DeviceName = deviceName;
            current.StartWithWindows = startup;
            Save(current);
            return current;
        }
    }

    public bool TrySaveBindingUpdate(ReceiverConfig config)
    {
        lock (Sync)
        {
            if (!ReadCurrent(config, out var current) || config.BindingVersion < current.BindingVersion ||
                (current.BindingVersion != 0 && current.BindingVersion == config.BindingVersion && current.ClassId != config.ClassId))
                return false;
            current.BindingVersion = config.BindingVersion;
            current.ClassId = config.ClassId;
            current.ClassName = config.ClassName;
            current.DeviceName = config.DeviceName;
            Save(current);
            return true;
        }
    }

    private static void Write(string path, ReceiverConfig config)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        var persisted = ReceiverConfig.ProtectedCopy(config);
        var json = JsonSerializer.Serialize(persisted, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(temporary, json);
        File.Move(temporary, path, true);
    }
}
