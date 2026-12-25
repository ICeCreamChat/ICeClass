#nullable disable
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
#if NET8_0_OR_GREATER
using System.Text.Json;
#else
using System.Web.Script.Serialization;
#endif
using static ICeClass.Maintenance.WindowsInstall;

namespace ICeClass.Maintenance
{
    internal enum Operation { Reset, KeepData, Uninstall }

    // Make an inventory first. Never recursively delete a parent supplied by the user,
    // the registry, a manifest, an update journal or a shortcut.
    internal sealed class RemovalPlan
    {
        private readonly HashSet<string> files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Action> integrations = new List<Action>();
        internal int Count => files.Count;
        internal string OwnTool { get; private set; }
        internal string OwnFolder { get; private set; }

        private void FileOnly(string path)
        {
            CheckPath(path);
            var attr = Inspect(path);
            if (attr == null) return;
            if ((attr & (FileAttributes.Directory | FileAttributes.ReadOnly)) != 0)
                throw new IOException("请检查只读文件或同名目录 " + path);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            files.Add(path);
        }

        private void Named(string root, params string[] names)
        {
            foreach (var name in names) FileOnly(Path.Combine(root, name));
        }

        private void PrivateTree(string path)
        {
            CheckPath(path);
            if (Inspect(path) == null) return;
            if (!Directory.Exists(path)) throw new IOException("请检查目录 " + path);
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                if ((Inspect(entry) & FileAttributes.Directory) != 0) PrivateTree(entry);
                else FileOnly(entry);
            folders.Add(path);
        }

        private void MatchingFiles(string root, string pattern)
        {
            CheckPath(root);
            if (!Directory.Exists(root)) return;
            foreach (var path in Directory.EnumerateFiles(root))
                if (Regex.IsMatch(Path.GetFileName(path), pattern, RegexOptions.CultureInvariant)) FileOnly(path);
            folders.Add(root);
        }

        private static bool HasFields(string path, params string[] keys)
        {
            CheckPath(path);
            if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) return false;
            try
            {
#if NET8_0_OR_GREATER
                var fields = JsonSerializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
#else
                var fields = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
#endif
                return fields != null && keys.All(key => fields.ContainsKey(key));
            }
#if NET8_0_OR_GREATER
            catch (JsonException) { return false; }
#endif
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException) { return false; }
        }

        // Discovery and deletion use the same list. Never infer installed clients
        // from the shared profile root (it also holds signing and operations data).
        private static void ProfileItems(string data, bool teacher, Action<string, string> file, Action<string, string> tree)
        {
            void Files(string root, string label, params string[] names)
            {
                foreach (var name in names) file(Path.Combine(root, name), label);
            }
            void Trees(string root, string label, params string[] names)
            {
                foreach (var name in names) tree(Path.Combine(root, name), label);
            }
            if (teacher)
            {
                var desktop = Path.Combine(data, "Desktop");
                Trees(desktop, "登录资料目录", "Profiles");
                Files(desktop, "设置", "settings.json", "settings.json.tmp");
                Trees(desktop, "网页组件", "Runtime");
                Files(desktop, "运行日志", "desktop.log", "desktop.log.1",
                    "desktop-activity.jsonl", "desktop-activity.jsonl.1", "desktop-activity.jsonl.tmp");
                Files(desktop, "诊断资料", "diagnostic-device-id.txt", "diagnostic-outbox.json", "diagnostic-outbox.json.tmp");
                return;
            }

            var receiver = Path.Combine(data, "Receiver");
            Files(receiver, "教室绑定文件", "config.json", "config.json.tmp");
            Trees(receiver, "配对目录", "Enrollment");
            Trees(receiver, "展台与插件", "VideoBooth", "Plugins");
            Trees(receiver, "网页组件", "Runtime");
            Files(receiver, "诊断资料", "diagnostic-device-id.txt", "diagnostic-outbox.json", "diagnostic-outbox.json.tmp");
            foreach (var name in new[] { "banban-pet", "banban-voice", "island-settings" })
                Files(receiver, "设置", name + ".json", name + ".json.tmp");
            Trees(data, "课堂资料与缓存", "BanbanVoice", "CardQuiz", "CardQuizBrowser", "ClassroomHome", "ComputerControl",
                "Ideas", "IslandData", "Reading", "ReadingAssets", "ReadingData", "SelfStudyCamera");
            Files(data, "早读提醒", "reading-reminders.json", "reading-reminders.json.tmp");
            Files(data, "运行日志", @"logs\receiver.log", @"logs\receiver.log.1");
            Trees(Path.Combine(data, "Voice"), "教室语音资源", "campplus-zh-en-20261027", "melo-zh-en-20261025",
                "silero-vad-v5-20261025", "wenetspeech-kws-20240101");
        }

        internal static string DescribeProfile(string data, bool teacher)
        {
            var labels = new List<string>();
            ProfileItems(data, teacher,
                (path, label) => { if (File.Exists(path)) labels.Add(label); },
                (path, label) => { if (Directory.Exists(path)) labels.Add(label); });
            if (!teacher && File.Exists(Path.Combine(data, @"icons\app-icon-rounded.ico"))) labels.Add("快捷方式图标");
            return string.Join("、", labels.Distinct());
        }

        private readonly HashSet<bool> profiles = new HashSet<bool>();
        internal void AddProfile(string data, bool teacher)
        {
            if (!profiles.Add(teacher)) return;
            CheckPath(data);
            ProfileItems(data, teacher, (path, _) => FileOnly(path), (path, _) => PrivateTree(path));
            folders.Add(Path.Combine(data, teacher ? "Desktop" : "Receiver"));
            if (!teacher) folders.Add(Path.Combine(data, "logs"));
        }

        internal static IEnumerable<string> OldBindings(string root)
        {
            // The old config wins over the profile on first launch. Only recognize a classroom credential here.
            foreach (var name in new[] { "config.json", "config.json.tmp" })
            {
                var path = Path.Combine(root, name);
                if (HasFields(path, "Endpoint", "DeviceId", "DeviceToken")) yield return path;
            }
        }

        private void ClassroomConnection(string root)
        {
            foreach (var path in OldBindings(root)) FileOnly(path);
            var defaults = Path.Combine(root, "receiver-defaults.json");
            if (HasFields(defaults, "Endpoint")) FileOnly(defaults);
            foreach (var name in new[] { "cloud-url.txt", @"Resources\cloud-url.txt" })
            {
                var path = Path.Combine(root, name);
                CheckPath(path);
                if (File.Exists(path) && new FileInfo(path).Length < 8192 &&
                    Uri.TryCreate(File.ReadLines(path).FirstOrDefault(line => line.Length > 0)?.Trim(), UriKind.Absolute, out var uri) &&
                    (uri.Scheme == "https" || uri.IsLoopback)) FileOnly(path);
            }
            var journal = Path.Combine(root, "Enrollment");
            CheckPath(journal);
            if (Directory.Exists(journal))
            {
                foreach (var path in Directory.EnumerateFiles(journal, "*.json*"))
                    if (HasFields(path, "Endpoint", "Proof") || HasFields(path, "Endpoint", "DeviceId", "DeviceToken"))
                        FileOnly(path);
                folders.Add(journal);
            }
        }

        private void Updates(string root, bool teacher, bool uninstall)
        {
            var updates = Path.Combine(root, ".updates");
            CheckPath(updates);
            if (!Directory.Exists(updates)) return;
            foreach (var name in new[] { "applying.json", "install-journal.json" })
                if (Inspect(Path.Combine(updates, name)) != null)
                    throw new IOException("更新或回退尚未完成，请先完成更新。");
            foreach (var name in new[] { "install.lock", ".classroom-install.lock" })
            {
                var path = Path.Combine(updates, name);
                if (Inspect(path) != null)
                    using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            }
            if (!uninstall) return;
            Named(updates, "install.lock", ".classroom-install.lock", "pending.json", "rejected-pending.json",
                "last-error.txt", "apply-incremental-update.ps1", "incremental-started.ok", "incremental-healthy.ok");
            MatchingFiles(updates, @"^(pending\.json\.[a-f0-9]{32}\.next|installed-[a-f0-9]{32}\.ok)$");
            foreach (var stage in Directory.EnumerateDirectories(updates))
            {
                var name = Path.GetFileName(stage);
                if (name == "previous" || Regex.IsMatch(name, @"^\d+\.\d+\.\d+-[a-f0-9]{16}$"))
                {
                    var directory = name == "previous" ? stage : Path.Combine(stage, "files");
                    Named(directory, ProgramName(teacher));
                    VoiceFiles(directory);
                    folders.Add(directory);
                    MatchingFiles(stage, @"^[a-fA-F0-9]{64}\.download$");
                }
            }
            MatchingFiles(Path.Combine(updates, "voice-resources"), @"^[a-fA-F0-9]{64}\.(cache|part|tmp|download)$");
            folders.Add(updates);
        }

        private void VoiceFiles(string directory)
        {
            var voice = Path.Combine(directory, "VoiceResources");
            Named(voice, "WebView2-x64.cab", "VideoBooth.zip", "manifest.json", "tokens.txt",
                @"Asr\manifest.json", @"Asr\model.int8.onnx", @"Asr\tokens.txt",
                @"Speaker\manifest.json", @"Speaker\speaker.onnx", @"Vad\manifest.json", @"Vad\silero_vad_v5.onnx",
                @"Tts\manifest.json", @"Tts\voice-01.pack", @"Tts\voice-02.pack", @"Tts\voice-03.pack");
            foreach (var part in new[] { "decoder", "encoder", "joiner" })
                Named(voice, part + "-epoch-12-avg-2-chunk-16-left-64.int8.onnx");
            foreach (var group in new[] { "Asr", "Speaker", "Vad", "Tts" }) folders.Add(Path.Combine(voice, group));
            folders.Add(voice);
        }

        private void ProgramFiles(string root, bool teacher, string self)
        {
            var resources = Path.Combine(root, "Resources");
            CheckPath(resources);
            var package = Directory.Exists(resources) ? resources : root;
            VoiceFiles(package);
            if (package != root)
            {
                Updates(package, teacher, true);
                if (teacher && HasFields(Path.Combine(package, "voice-resources.json"), "files"))
                    Named(package, "一步使用说明.txt", "voice-resources.json");
                if (!teacher && HasFields(Path.Combine(package, "program-manifest.json"), "version", "size", "sha256"))
                    Named(package, "一步使用说明.txt", "program-manifest.json", "VideoBooth.json",
                        "VideoBooth.sig", "update-plan.json", "update-plan.sig");
                folders.Add(package);
            }
            else
            {
                var runtime = Path.Combine(root, "WebView2");
                CheckPath(runtime);
                if (Directory.Exists(runtime))
                {
                    Named(runtime, ".install.lock");
                    foreach (var version in Directory.EnumerateDirectories(runtime))
                    {
                        CheckPath(version);
                        if (File.Exists(Path.Combine(version, ".iceclass-cab-sha256"))) PrivateTree(version);
                    }
                    folders.Add(runtime);
                }
                var legacy = Path.Combine(root, "Uninstall.ps1");
                CheckPath(legacy);
                if (teacher && File.Exists(legacy) && new FileInfo(legacy).Length < 32768 &&
                    File.ReadAllText(legacy).Contains("ICeClass.Desktop.exe")) FileOnly(legacy);
            }
            var helper = Path.Combine(package, ToolName);
            CheckPath(helper);
            if (Same(helper, self))
            {
                if ((Inspect(helper) & FileAttributes.ReadOnly) != 0) throw new IOException("工具为只读，请检查 " + helper);
                OwnTool = helper;
                OwnFolder = root;
            }
            else if (File.Exists(helper) && FileVersionInfo.GetVersionInfo(helper).ProductName == Product) FileOnly(helper);
            var previous = Path.Combine(root, ProgramName(teacher) + ".previous");
            CheckPath(previous);
            if (File.Exists(previous) && FileVersionInfo.GetVersionInfo(previous).CompanyName == "ICeCreamChat")
                FileOnly(previous);
            Named(root, ProgramName(teacher));
            folders.Add(root);
        }

        internal void Add(string exe, string data, bool teacher, Operation mode, string self, RegistryKey user, string[] menus)
        {
            var root = Path.GetDirectoryName(exe);
            CheckPath(exe);
            CheckPath(data);
            if (Path.GetDirectoryName(root) == null || Same(root, data) ||
                root.StartsWith(data + @"\", StringComparison.OrdinalIgnoreCase) ||
                File.Exists(Path.Combine(root, ProgramName(!teacher))))
                throw new IOException("请使用两端各自独立的程序目录，不能使用磁盘根目录或用户资料目录。");
            var uninstall = mode != Operation.Reset;
            Updates(root, teacher, uninstall);
            if (mode != Operation.KeepData)
            {
                AddProfile(data, teacher);
                if (!teacher) ClassroomConnection(root);
            }
            if (uninstall)
            {
                ProgramFiles(root, teacher, self);
                foreach (var menu in menus) Shortcuts(menu, exe, teacher);
                using var key = user.OpenSubKey(Key(teacher));
                if (!teacher && (key == null || Same(key.GetValue("InstallLocation") as string, root)))
                {
                    AddIcon(data);
                }
            }
            integrations.Add(() => RemoveEntries(user, teacher, root, exe, uninstall));
        }

        internal void AddIcon(string data)
        {
            Named(data, @"icons\app-icon-rounded.ico");
            folders.Add(Path.Combine(data, "icons"));
        }

        internal void AddMissing(string exe, bool teacher, string self, RegistryKey user, string[] menus, bool defaultLocation)
        {
            CheckPath(exe);
            if (Inspect(exe) != null) throw new IOException("程序位置已变化，请重新检测。");
            var root = Path.GetDirectoryName(exe);
            if (File.Exists(Path.Combine(root, ProgramName(!teacher))))
                throw new IOException("同一目录中还有另一端，已停止清理。");
            if (!teacher && defaultLocation && OldBindings(root).Any())
            {
                Updates(root, false, false);
                foreach (var path in OldBindings(root)) FileOnly(path);
            }
            using var key = user.OpenSubKey(Key(teacher));
            var helper = Discovery.CommandPath(key?.GetValue("UninstallString") as string);
            // Only the registered, verifiable helper can establish ownership of a broken package.
            if (Same(key?.GetValue("InstallLocation") as string, root) &&
                Same(key.GetValue("Publisher") as string, "ICeCreamChat") &&
                Same(helper, Path.Combine(Directory.Exists(Path.Combine(root, "Resources")) ?
                    Path.Combine(root, "Resources") : root, ToolName)) && File.Exists(helper))
            {
                CheckPath(helper);
                if (FileVersionInfo.GetVersionInfo(helper).ProductName == Product)
                {
                    Updates(root, teacher, true);
                    if (!teacher) ClassroomConnection(root);
                    ProgramFiles(root, teacher, self);
                }
            }
            foreach (var menu in menus) Shortcuts(menu, exe, teacher);
            integrations.Add(() => RemoveEntries(user, teacher, root, exe, true));
        }

        private void Shortcuts(string folder, string exe, bool teacher)
        {
            foreach (var link in Discovery.Shortcuts(folder, teacher))
                if (Same(Discovery.LinkTarget(link), exe)) FileOnly(link);
        }

        private static void RemoveEntries(RegistryKey user, bool teacher, string root, string exe, bool uninstall)
        {
            if (!teacher)
            {
                using var run = user.OpenSubKey(Run, true);
                foreach (var name in new[] { "ICeClass", "ICeCreamShouter", "CloudRemoteShouter" })
                {
                    var command = (run?.GetValue(name) as string)?.Trim();
                    if (string.IsNullOrEmpty(command)) continue;
                    var target = Discovery.CommandPath(command);
                    if (Same(target, exe) || Same(target, Path.Combine(root, name + ".exe"))) run.DeleteValue(name, false);
                }
            }
            if (!uninstall) return;
            using (var key = user.OpenSubKey(Key(teacher)))
                if (!Same(key?.GetValue("InstallLocation") as string, root) || key.SubKeyCount != 0) return;
            user.DeleteSubKey(Key(teacher), false);
        }

        internal void Apply()
        {
            foreach (var file in files)
            {
                CheckPath(file);
                File.Delete(file);
                if (Inspect(file) != null) throw new IOException("未能移除 " + file);
            }
            foreach (var folder in folders.OrderByDescending(path => path.Length))
            {
                CheckPath(folder);
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder, false);
            }
            foreach (var action in integrations) action();
        }
    }
}
