using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ICeClass.Receiver;

internal sealed record AgentApplication(string Id, string Name, string Kind, string Path, string? RuntimePath = null)
{
    internal bool MatchesPath(string path) => ClassroomAgentPolicy.SameApplicationPath(Path, path)
        || RuntimePath is not null && ClassroomAgentPolicy.SameApplicationPath(RuntimePath, path);
}

internal sealed record AgentFolder(string Name, string Path);

internal sealed class ClassroomAgentPolicy
{
    private const int CurrentConsentVersion = 1;
    private const string BoothReviewSettings = "video-booth-review.json";
    public bool Enabled { get; set; }
    public bool AllowInteraction { get; set; }
    public bool AllowAllFolders { get; set; }
    public bool AllowWindowCapture { get; set; }
    public int ConsentVersion { get; set; }
    public string? ConsentBinding { get; set; }
    public Guid ConsentRevision { get; set; }
    public List<string> Applications { get; set; } = [];
    public List<string> Folders { get; set; } = [];
    internal static string Root => ReceiverConfig.UsesAcceptanceProfile ? Path.Combine(AppContext.BaseDirectory, "ComputerControl") :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ICeClass", "ComputerControl");
    internal static ClassroomAgentPolicy Load() => LoadFrom(Root);

    internal static ClassroomAgentPolicy LoadFrom(string root) => LoadFrom(root, "settings.json");
    internal static ClassroomAgentPolicy LoadBoothReview(string root) => LoadFrom(root, BoothReviewSettings);

    internal static ClassroomAgentPolicy LoadForMathReview(string root, ReceiverConfig binding)
    {
        var booth = LoadBoothReview(root);
        return booth.CanShareWindows(binding) ? booth : LoadFrom(root);
    }

    internal static void AuthorizeBoothReview(string root, ReceiverConfig binding)
    {
        var installed = LoadFrom(root).Available();
        var apps = installed.Where(app => (app.Kind is "powerpoint" or "wps-presentation" ||
                // Some WPS versions host the presentation editor inside their shared wps.exe.
                app.Kind == "wps-writer" && CanAuthorizeApplication(Path.Combine(Path.GetDirectoryName(app.Path)!, "wpp.exe"))) &&
                CanAuthorizeApplication(app.Path)).Select(app => app.Path).ToList();
        if (apps.Count == 0) throw new InvalidOperationException("未找到可共享的 WPS 演示或 PowerPoint。请安装或打开课件后重试。");
        new ClassroomAgentPolicy { Enabled = true, AllowWindowCapture = true, Applications = apps }
            .SaveLocal(root, binding, BoothReviewSettings);
    }

    internal static void RevokeBoothReview(string root, ReceiverConfig binding)
    {
        if (LoadBoothReview(root).CanShareWindows(binding)) new ClassroomAgentPolicy().SaveLocal(root, binding, BoothReviewSettings);
    }

    private static ClassroomAgentPolicy LoadFrom(string root, string filename)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(root, filename), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var policy = JsonSerializer.Deserialize<ClassroomAgentPolicy>(stream) ?? new();
            policy.Applications = policy.Applications?.Where(p => !string.IsNullOrWhiteSpace(p)).ToList() ?? [];
            policy.Folders = policy.Folders?.Where(p => !string.IsNullOrWhiteSpace(p)).ToList() ?? [];
            if (!policy.HasConsentRecord)
                policy.Enabled = policy.AllowInteraction = policy.AllowAllFolders = policy.AllowWindowCapture = false;
            return policy;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private bool HasConsentRecord => ConsentVersion == CurrentConsentVersion && ConsentRevision != Guid.Empty && !string.IsNullOrEmpty(ConsentBinding);
    internal bool HasConsent(ReceiverConfig? binding) => HasConsentRecord && ConsentBinding == BindingKey(binding);
    internal bool CanShareWindows(ReceiverConfig? binding) => Enabled && AllowWindowCapture && HasConsent(binding);

    internal void RequireWindowSharing(ReceiverConfig? binding)
    {
        if (!Enabled || !HasConsent(binding))
            throw new InvalidOperationException("当前教室的课件共享授权已失效。请重新授权，或在「教室设置 → 管理电脑操作」中检查。");
        if (!AllowWindowCapture)
            throw new InvalidOperationException("本机未允许共享窗口画面，请在「教室设置 → 管理电脑操作」中检查。");
    }

    internal static string? BindingKey(ReceiverConfig? binding) => binding is null || string.IsNullOrWhiteSpace(binding.Endpoint)
        || string.IsNullOrWhiteSpace(binding.DeviceId) || string.IsNullOrWhiteSpace(binding.ClassId) ? null
        : Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { binding.Endpoint.TrimEnd('/'), binding.DeviceId, binding.ClassId })));

    internal void SaveLocal(string root, ReceiverConfig? binding) => SaveLocal(root, binding, "settings.json");

    private void SaveLocal(string root, ReceiverConfig? binding, string filename)
    {
        ConsentBinding = BindingKey(binding);
        if (Enabled && ConsentBinding is null) throw new InvalidOperationException("请先绑定教室，再授权班班电脑控制。");
        ConsentVersion = CurrentConsentVersion;
        ConsentRevision = Guid.NewGuid();
        if (!Enabled) AllowInteraction = AllowAllFolders = AllowWindowCapture = false;
        Directory.CreateDirectory(root);
        var location = Path.Combine(root, filename);
        var pending = location + "." + ConsentRevision.ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(this));
            File.Move(pending, location, true);
        }
        finally { File.Delete(pending); }
    }

    internal static string Identity(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToLowerInvariant())))[..24];
    internal static string ApplicationPath(string path)
    {
        var full = Path.GetFullPath(path);
        var buffer = new StringBuilder(1024);
        var length = GetLongPathName(full, buffer, buffer.Capacity);
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity(checked((int)length + 1));
            length = GetLongPathName(full, buffer, buffer.Capacity);
        }
        return length > 0 ? buffer.ToString() : full;
    }

    internal static bool SameApplicationPath(string approved, string observed)
    {
        var path = ApplicationPath(approved);
        if (string.Equals(path, observed, StringComparison.Ordinal)) return true;
        // Windows can also host case-sensitive directories. For a case-only
        // difference, require that both names refer to the same executable.
        return string.Equals(path, observed, StringComparison.OrdinalIgnoreCase) &&
            SafeLocalPath(observed, false, out var full) && ClassroomAgentFiles.Observe(path) is { } expected && ClassroomAgentFiles.Observe(full) == expected;
    }

    private static string? RegisteredRuntime(string launcher)
    {
        if (!Path.GetFileName(launcher).Equals("swenlauncher.exe", StringComparison.OrdinalIgnoreCase)) return null;
        var root = Path.GetDirectoryName(Path.GetDirectoryName(launcher))! + Path.DirectorySeparatorChar;
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (var location in new[] { @"SOFTWARE\Seewo\EasiNote5", @"SOFTWARE\WOW6432Node\Seewo\EasiNote5" })
        {
            try
            {
                using var key = hive.OpenSubKey(location);
                if (key?.GetValue("ActualExePath") is not string value) continue;
                value = value.Trim('"');
                if (!Path.IsPathFullyQualified(value) || !File.Exists(value)) continue;
                var candidate = ApplicationPath(value);
                // Only the installed whiteboard executable in this launcher's
                // own package is an alias. Unrelated child processes are not.
                if (candidate.StartsWith(root, StringComparison.Ordinal)
                    && Path.GetFileName(candidate).Equals("EasiNote.exe", StringComparison.OrdinalIgnoreCase)
                    && SafeLocalPath(candidate, false, out _)) return candidate;
            }
            catch (System.Security.SecurityException) { }
        }
        return null;
    }
    internal static string Kind(string path) => Path.GetFileNameWithoutExtension(path).ToLowerInvariant() switch
    {
        "powerpnt" => "powerpoint", "winword" => "word", "excel" => "excel", "wpp" => "wps-presentation", "wps" => "wps-writer", "et" => "wps-sheet",
        "easinote" or "easinote5" or "swenlauncher" or "en5" => "seewo",
        "msedge" or "chrome" or "firefox" => "browser", _ => "application"
    };

    internal static bool RestrictedApplication(string name) => name.ToLowerInvariant() is
        "iceclass" or "iceclass.desktop" or "dotnet" or "cmd" or "powershell" or "powershell_ise" or "pwsh" or "windowsterminal" or "wt" or
        "conhost" or "bash" or "wsl" or "wscript" or "cscript" or "mshta" or "rundll32" or "regsvr32" or "msiexec" or "explorer" or
        "regedit" or "schtasks" or "control" or "mmc" or "taskmgr" or "credentialuibroker" or "logonui" or "lockapp" or
        "securityhealthsystray" or "msmpeng" or "bitwarden" or "1password" or "keepass" or "keepassxc";

    internal static bool CanAuthorizeApplication(string path)
    {
        if (!SafeLocalPath(path, false, out var full) || !Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            return !RestrictedApplication(Path.GetFileNameWithoutExtension(ApplicationPath(full)))
                && !RestrictedApplication(Path.GetFileNameWithoutExtension(FileVersionInfo.GetVersionInfo(full).OriginalFilename ?? ""));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    internal IReadOnlyList<AgentApplication> AuthorizedApplications() => DescribeApplications(Applications.Where(CanAuthorizeApplication));

    internal IReadOnlyList<AgentApplication> Available(ReceiverConfig? binding = null)
    {
        var paths = new HashSet<string>(Applications, StringComparer.OrdinalIgnoreCase);
        if (binding is not null)
        {
            try
            {
                var island = new IslandLocalStore(IslandLocalStore.RootFor(binding)).Read<IslandLocalSettings>("local-settings.json");
                foreach (var path in island?.AllowedApplications ?? []) paths.Add(path);
            }
            catch (Exception error) { AppLog.Error("Read allowed classroom applications", error); }
        }
        // App Paths is Windows' standard installed-application catalogue. It
        // lets unfamiliar registered desktop apps use the same UIA executor.
        // Launch arguments and executable names still never come from the LLM.
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (var prefix in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths" })
        {
            try
            {
                using var catalogue = hive.OpenSubKey(prefix);
                if (catalogue is null) continue;
                foreach (var exe in catalogue.GetSubKeyNames().Where(name => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).Take(150))
                {
                    using var key = catalogue.OpenSubKey(exe);
                    if (key?.GetValue("") is string path) paths.Add(Environment.ExpandEnvironmentVariables(path.Trim('"')));
                }
            }
            catch (System.Security.SecurityException) { }
        }
        foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
        foreach (var relative in new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe", @"Mozilla Firefox\firefox.exe",
            @"Microsoft Office\root\Office16\POWERPNT.EXE", @"Seewo\EasiNote5\swenlauncher\swenlauncher.exe", @"Seewo\EasiNote\EasiNote.exe" })
            paths.Add(Path.Combine(folder, relative));
        // WPS often registers only wps.exe although its other editors sit beside it.
        foreach (var path in paths.Where(p => Kind(p).StartsWith("wps-", StringComparison.Ordinal)).ToArray())
            foreach (var exe in new[] { "wps.exe", "wpp.exe", "et.exe" }) paths.Add(Path.Combine(Path.GetDirectoryName(path)!, exe));
        return DescribeApplications(paths.Where(p => Path.IsPathFullyQualified(p) && Path.GetExtension(p).Equals(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(p)));
    }

    private static IReadOnlyList<AgentApplication> DescribeApplications(IEnumerable<string> paths)
    {
        return paths
            .Select(ApplicationPath).Distinct(StringComparer.OrdinalIgnoreCase).Take(80).Select(p =>
            {
                var info = FileVersionInfo.GetVersionInfo(p);
                var name = string.IsNullOrWhiteSpace(info.ProductName) ? Path.GetFileNameWithoutExtension(p) : info.ProductName;
                var kind = Kind(p);
                name = kind switch { "powerpoint" => "PowerPoint", "word" => "Word", "excel" => "Excel",
                    "wps-presentation" => "WPS 演示", "wps-writer" => "WPS 文字", "wps-sheet" => "WPS 表格", "seewo" => "希沃白板", _ => name };
                return new AgentApplication(Identity(p), name[..Math.Min(name.Length, 80)], kind, p, RegisteredRuntime(p));
            }).GroupBy(a => a.RuntimePath ?? a.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(a => a.RuntimePath is not null).First()).ToList();
    }

    internal static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".ppt", ".pptx", ".pps", ".ppsx", ".dps", ".dpt", ".doc", ".docx", ".wps", ".xls", ".xlsx", ".et", ".pdf", ".enb", ".enbx", ".enpx", ".mp4", ".mp3", ".wav", ".png", ".jpg", ".jpeg", ".txt" };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetLongPathName(string path, StringBuilder buffer, int capacity);

    internal IReadOnlyList<AgentFolder> FileLocations()
    {
        var locations = new List<AgentFolder>();
        if (AllowAllFolders)
        {
            foreach (var (name, special) in new[] { ("桌面", Environment.SpecialFolder.DesktopDirectory),
                ("文档", Environment.SpecialFolder.MyDocuments), ("图片", Environment.SpecialFolder.MyPictures),
                ("音乐", Environment.SpecialFolder.MyMusic), ("视频", Environment.SpecialFolder.MyVideos) })
                locations.Add(new(name, Environment.GetFolderPath(special)));
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            using (var shell = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders"))
                if (shell?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") is string redirected)
                    downloads = Environment.ExpandEnvironmentVariables(redirected);
            locations.Add(new("下载", downloads));
        }
        locations.AddRange(Folders.Select(p => new AgentFolder(Path.GetFileName(Path.TrimEndingDirectorySeparator(p)), p)));
        // Search known user and configured folders before broad drive roots.
        if (AllowAllFolders)
            foreach (var drive in DriveInfo.GetDrives())
            {
                try { if (drive.IsReady) locations.Add(new(drive.Name, drive.RootDirectory.FullName)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        var resolved = new List<AgentFolder>();
        foreach (var location in locations)
            if (TryFolder(location.Path, out var path)) resolved.Add(location with { Path = path });
        return resolved.DistinctBy(l => l.Path, StringComparer.Ordinal).ToList();
    }

    internal string ResolveFolder(string value)
    {
        if (Path.IsPathFullyQualified(value)) return value;
        value = value.Trim();
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            ["desktop"] = "桌面", ["documents"] = "文档", ["downloads"] = "下载", ["pictures"] = "图片", ["music"] = "音乐", ["videos"] = "视频" };
        var name = aliases.GetValueOrDefault(value, value);
        var known = FileLocations().FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
        return known?.Path ?? value;
    }

    internal bool FolderAllowed(string path) => TryFolder(path, out _);
    internal bool TryFolder(string path, out string full) => WithinScope(path, true, out full);
    internal bool FileVisible(string path) => ObserveFile(path) is not null;
    internal AgentFileVersion? ObserveFile(string path) => (AllowAllFolders || IsDocument(path)) && WithinScope(path, false, out var full)
        ? ClassroomAgentFiles.Observe(full) : null;
    internal static bool IsDocument(string path) => DocumentExtensions.Contains(Path.GetExtension(path));
    internal bool FileAllowed(string path) => IsDocument(path) && ObserveFile(path) is not null;

    private bool WithinScope(string path, bool directory, out string full)
    {
        full = "";
        if (!TryOrdinaryPath(path, directory, out var candidate)) return false;
        if (!AllowAllFolders && !Folders.Any(folder => TryOrdinaryPath(folder, true, out var root) &&
            (candidate == root || candidate.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + '\\', StringComparison.Ordinal))))
            return false;
        return SafeLocalPath(candidate, directory, out full);
    }

    private static bool TryOrdinaryPath(string? path, bool directory, out string full)
    {
        full = "";
        if (path is null || path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/') ||
            path.AsSpan(2).Contains(':') || path.Any(char.IsControl) || (!directory && Path.EndsInDirectorySeparator(path))) return false;
        var normalized = char.ToUpperInvariant(path[0]) + path[1..].Replace('/', '\\');
        if (directory) normalized = Path.TrimEndingDirectorySeparator(normalized);
        // Reject segments Win32 can reinterpret and keep the spelling used to
        // authorize and access the path, including in case-sensitive folders.
        if (normalized.Length > 3 && normalized[3..].Split('\\').Any(part => part.Length == 0 || part[^1] is '.' or ' ' ||
            part.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 || ReservedName(part))) return false;
        full = normalized;
        return true;
    }

    private static bool ReservedName(string part)
    {
        var dot = part.IndexOf('.');
        var name = (dot < 0 ? part : part[..dot]).TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
            name[3] is (>= '0' and <= '9') or '¹' or '²' or '³';
    }

    internal static bool SafeLocalPath(string path, bool directory, out string full)
    {
        full = "";
        if (!TryOrdinaryPath(path, directory, out var candidate)) return false;
        try
        {
            var prefix = candidate[..3];
            if (new DriveInfo(prefix).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram)) return false;
            // Inspect ancestors from the drive down, before looking through any link.
            var attributes = File.GetAttributes(prefix);
            foreach (var part in candidate.Length == 3 ? Array.Empty<string>() : candidate[3..].Split('\\'))
            {
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) return false;
                prefix = Path.Combine(prefix, part);
                attributes = File.GetAttributes(prefix);
            }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 || directory != attributes.HasFlag(FileAttributes.Directory)) return false;
            full = candidate;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { return false; }
    }
}
