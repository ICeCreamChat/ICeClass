#nullable disable
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using static ICeClass.Maintenance.WindowsInstall;

namespace ICeClass.Maintenance
{
    // One choice per client, even when several versions share this user's profile.
    internal sealed class Client
    {
        internal readonly bool IsTeacher;
        internal readonly List<string> Programs = new List<string>();
        internal readonly List<string> Missing = new List<string>();
        internal bool Preferred;
        internal string Profile;
        internal bool HasProfile => !string.IsNullOrEmpty(Profile);
        internal bool HasIdentity;
        internal bool Running;
        internal string Title => Name(IsTeacher);
        internal string MutexName => IsTeacher ? @"Local\ICeClass.Desktop." + Environment.UserName : "ICeClass.Receiver.SingleInstance";
        internal bool Installed => Programs.Count > 0;
        internal bool Found => Installed || HasProfile || Missing.Count > 0;
        internal string Version;
        internal Client(bool teacher) { IsTeacher = teacher; }
    }

    internal sealed class Discovery
    {
        internal readonly RegistryKey User;
        internal readonly string Data, Tool;
        internal readonly string[] Menus;
        private readonly string local;
        private readonly Func<Client, string> running;
        private readonly Dictionary<bool, string> observed = new Dictionary<bool, string>();
        internal bool Incomplete { get; private set; }

        internal static Discovery Current(string tool)
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            return new Discovery(Registry.CurrentUser, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    string.IsNullOrEmpty(programs) ? null : Path.Combine(programs, "ICeClass") }, tool, RunningProgram);
        }

        internal Discovery(RegistryKey user, string local, string[] menus, string tool, Func<Client, string> running)
        {
            if (string.IsNullOrWhiteSpace(local) || !Path.IsPathRooted(local)) throw new IOException("无法定位当前用户的资料。");
            User = user;
            this.local = local;
            Data = Path.Combine(local, "ICeClass");
            Menus = menus;
            Tool = tool;
            this.running = running;
        }

        internal static string CommandPath(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;
            command = command.Trim();
            if (command.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = command.IndexOf('"', 1);
                return end < 0 ? null : command.Substring(1, end - 1);
            }
            return command.Split(' ', ',')[0];
        }

        internal static IEnumerable<string> Shortcuts(string folder, bool teacher)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) yield break;
            var names = teacher ? new[] { "班伴工作台", "班伴教师端", "ICeClass 班伴 教师端" }
                                : new[] { "班伴教室端", "ICeClass 班伴 教室端" };
            foreach (var name in names)
            {
                var path = Path.Combine(folder, name + ".lnk");
                if (File.Exists(path)) yield return path;
            }
        }

        internal static string LinkTarget(string path)
        {
            CheckPath(path);
            object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            try
            {
                object link = ((dynamic)shell).CreateShortcut(path);
                try { return (string)((dynamic)link).TargetPath; }
                finally { Marshal.FinalReleaseComObject(link); }
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }

        private static string RunningProgram(Client client)
        {
            // Review clients use a separate mutex. Never infer an installation from a
            // process name when several copies (e.g. review and regular) coexist.
            if (!Mutex.TryOpenExisting(client.MutexName, out var guard)) return null;
            using (guard)
            using (var current = Process.GetCurrentProcess())
            {
                string path = null;
                foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ProgramName(client.IsTeacher))))
                    using (process)
                    {
                        if (process.HasExited || process.SessionId != current.SessionId) continue;
                        if (path != null) return null;
                        path = process.MainModule?.FileName;
                    }
                return path;
            }
        }

        private static bool OptionalError(Exception e) => e is IOException || e is UnauthorizedAccessException ||
            e is ArgumentException || e is NotSupportedException || e is System.Security.SecurityException ||
            e is System.ComponentModel.Win32Exception || e is InvalidOperationException || e is COMException;

        private void TryRead(Action action)
        {
            try { action(); }
            catch (Exception e) when (OptionalError(e)) { Incomplete = true; }
        }

        internal Client[] Scan()
        {
            Incomplete = false;
            return new[] { Find(false), Find(true) };
        }

        private string DefaultFolder(bool teacher) => Path.Combine(local, "Programs", teacher ? "ICeClassDesktop" : "ICeClass");

        private Client Find(bool teacher)
        {
            var client = new Client(teacher) {
                Profile = RemovalPlan.DescribeProfile(Data, teacher),
                HasIdentity = teacher ? Directory.Exists(Path.Combine(Data, "Desktop", "Profiles"))
                    : File.Exists(Path.Combine(Data, "Receiver", "config.json"))
            };
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var home = new FileInfo(Tool).Directory;
            if (Same(home.Name, "Resources") && home.Parent != null) home = home.Parent;
            string name = ProgramName(teacher);
            void Candidate(string path, bool hasEntry = false)
            {
                if (string.IsNullOrWhiteSpace(path) || path.Length < 4 || path[1] != ':' ||
                    path[2] != '\\' || !Same(Path.GetFileName(path), name)) return;
                path = Path.GetFullPath(path);
                if (path.IndexOf(':', 2) >= 0 || !candidates.Add(path)) return;
                CheckPath(path);
                var root = Path.GetDirectoryName(path);
                if (Path.GetDirectoryName(root) == null || Same(root, Data) || root.StartsWith(Data + @"\", StringComparison.OrdinalIgnoreCase)
                    || Directory.Exists(Path.Combine(root, "AcceptanceProfile")) || File.Exists(Path.Combine(root, "portable-only.txt"))) return;
                if (Inspect(path) == null)
                {
                    // A broken link is evidence for removing that link only, never its whole folder.
                    bool oldBinding = !teacher && Same(root, DefaultFolder(false)) && RemovalPlan.OldBindings(root).Any();
                    client.HasIdentity |= oldBinding;
                    if (hasEntry || oldBinding)
                        client.Missing.Add(path);
                    else candidates.Remove(path);
                    return;
                }
                client.Version = Validate(path, teacher);
                client.Programs.Add(path);
                if (Same(root, home.FullName)) client.Preferred = true;
            }
            void Folder(string folder, bool registered = false)
            {
                if (!string.IsNullOrWhiteSpace(folder)) TryRead(() => Candidate(Path.Combine(folder, name), registered));
            }

            // Inspect the containing client only. Sibling subdirectories in a new
            // distribution are not installed applications.
            Folder(home.FullName);
            TryRead(() =>
            {
                using var key = User.OpenSubKey(Key(teacher));
                if (key == null) return;
                Folder(key.GetValue("InstallLocation") as string, Same(key.GetValue("Publisher") as string, "ICeCreamChat"));
                Candidate(CommandPath(key.GetValue("DisplayIcon") as string));
                foreach (var folder in key.GetValue(Locations) as string[] ?? Array.Empty<string>()) Folder(folder);
            });
            Folder(DefaultFolder(teacher));
            if (!teacher) TryRead(() =>
            {
                using var key = User.OpenSubKey(Run);
                Candidate(CommandPath(key?.GetValue("ICeClass") as string), true);
            });
            foreach (var menu in Menus)
                foreach (var link in Shortcuts(menu, teacher))
                    TryRead(() => Candidate(LinkTarget(link), true));
            TryRead(() =>
            {
                var active = running(client);
                if (active != null) observed[teacher] = active;
                // When the user exits an old, unregistered client, keep its verified location for this window.
                if (observed.TryGetValue(teacher, out var path)) Candidate(path);
                client.Running = active != null && client.Programs.Any(p => Same(p, active));
            });
            return client;
        }

        private static string Validate(string path, bool teacher)
        {
            CheckPath(path);
            if (!Same(Path.GetFileName(path), ProgramName(teacher)) || !File.Exists(path))
                throw new IOException("客户端位置已变化，请重新检测。");
            var info = FileVersionInfo.GetVersionInfo(path);
            if (info.CompanyName != "ICeCreamChat" || info.ProductName?.StartsWith("ICeClass", StringComparison.Ordinal) != true ||
                !Same(info.OriginalFilename, Path.ChangeExtension(ProgramName(teacher), ".dll")))
                throw new IOException("无法核实班伴程序，已跳过 " + path);
            return info.FileMajorPart + "." + info.FileMinorPart + "." + info.FileBuildPart;
        }

        internal RemovalPlan Prepare(Client[] clients, Operation mode)
        {
            var plan = new RemovalPlan();
            var latest = Scan();
            foreach (var client in clients)
            {
                var current = latest.Single(c => c.IsTeacher == client.IsTeacher);
                if (client.Profile != current.Profile || client.HasIdentity != current.HasIdentity || client.Version != current.Version ||
                    !client.Programs.SequenceEqual(current.Programs, StringComparer.OrdinalIgnoreCase) ||
                    !client.Missing.SequenceEqual(current.Missing, StringComparer.OrdinalIgnoreCase))
                    throw new IOException("检测到程序或本机资料已变化，请重新检测后确认。");
                if (!client.Found || (!client.Installed && mode != Operation.Uninstall))
                    throw new IOException("没有可执行此操作的客户端，请重新检测。");
                foreach (var exe in client.Programs)
                {
                    Validate(exe, client.IsTeacher);
                    plan.Add(exe, Data, client.IsTeacher, mode, Tool, User, Menus);
                }
                if (mode != Operation.KeepData) plan.AddProfile(Data, client.IsTeacher);
                if (mode == Operation.Uninstall)
                {
                    if (!client.IsTeacher && !client.Installed) plan.AddIcon(Data);
                    foreach (var path in client.Missing)
                        plan.AddMissing(path, client.IsTeacher, Tool, User, Menus,
                            Same(Path.GetDirectoryName(path), DefaultFolder(client.IsTeacher)));
                }
            }
            return plan;
        }
    }
}
