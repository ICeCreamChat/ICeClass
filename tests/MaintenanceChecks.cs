using ICeClass.Maintenance;
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using static ICeClass.Maintenance.WindowsInstall;
using static System.IO.Path;

// Compiled only by MaintenanceChecks.proj. Never pass an install or profile path to the production tool.
internal static class MaintenanceChecks
{
    private static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
    private static int passed;
    private const string Binding = "{\"Endpoint\":\"https://example.invalid\",\"DeviceId\":\"fixture\",\"DeviceToken\":\"fixture\"}";

    private static string Write(string root, string relative, string value = "fixture")
    {
        var path = Combine(root, relative);
        Directory.CreateDirectory(GetDirectoryName(path));
        File.WriteAllText(path, value);
        return path;
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        Console.WriteLine("PASS " + name);
        passed++;
    }

    private static void Blocked(Action run, string name)
    {
        try { run(); }
        catch (IOException) { Check(true, name); return; }
        throw new Exception("Did not block " + name);
    }

    private static string Link(string menu, string name, string exe)
    {
        var path = Combine(menu, name + ".lnk");
        Directory.CreateDirectory(menu);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
        dynamic link = shell.CreateShortcut(path);
        link.TargetPath = exe;
        link.Save();
        Marshal.FinalReleaseComObject(link);
        Marshal.FinalReleaseComObject(shell);
        return path;
    }

    private static void Scenario(RegistryKey user, bool teacher, Operation mode)
    {
        var root = Combine(Root, teacher.ToString(), mode.ToString());
        var app = Combine(root, "app");
        var data = Combine(root, "profile");
        var menu = Combine(root, "Desktop");
        var exe = Write(app, ProgramName(teacher));
        var resource = Write(app, @"Resources\VoiceResources\Asr\model.int8.onnx");
        var update = Write(app, @".updates\2.5.47-0123456789abcdef\files\" + ProgramName(teacher));
        var pending = Write(app, @".updates\pending.json");
        var download = Write(app, @"Resources\.updates\voice-resources\" + new string('0', 64) + ".download");
        var old = Write(app, "config.json", Binding);
        var custom = Write(app, @"Resources\cloud-url.txt", "https://example.invalid");
        var receiver = Write(data, @"Receiver\config.json", Binding);
        var journal = Write(data, @"Receiver\Enrollment\pending.json");
        var quiz = Write(data, @"CardQuiz\class\round");
        var desktop = Write(data, @"Desktop\settings.json");
        var session = Write(data, @"Desktop\Profiles\https_example_443\Cookies");
        var another = Write(data, @"Desktop\Profiles\https_other_443\Cookies");
        var protectedFiles = new[] {
            Write(app, "个人课件.pptx"), Write(app, @"Resources\notes.txt"), Write(data, @"TencentCloud\credentials.dpapi"),
            Write(data, @"ReleaseSigning\keep"), Write(data, @"Voice\sensevoice-small-int8-2365baea\model.int8.onnx"),
            Write(data, @"About\credits"), Write(app, @".updates\notes.txt"), Write(data, @"Desktop\unrelated.txt")
        };
        var link = Link(menu, "ICeClass 班伴 " + Name(teacher), exe);
        var stranger = Link(menu, teacher ? "班伴工作台" : "班伴教室端", Combine(root, "external.exe"));
        var tool = Combine(app, "Resources", ToolName);
        Register(user, teacher, exe, tool, "2.5.47");
        using var run = user.CreateSubKey(Run);
        run.SetValue("ICeClass", "\"" + exe + "\" --background");
        run.SetValue("CloudRemoteShouter", "\"D:\\external\\CloudRemoteShouter.exe\"");
        using (var key = user.OpenSubKey(Key(teacher)))
            Check((string)key.GetValue("UninstallString") == "\"" + tool + "\"" &&
                (string)key.GetValue("DisplayVersion") == "2.5.47", "quoted per-client uninstall registration");
        var plan = new RemovalPlan();
        plan.Add(exe, data, teacher, mode, "", user, new[] { menu });
        Check(File.Exists(exe) && File.Exists(receiver) && File.Exists(session) && File.Exists(link), "preflight/cancel is read only");
        plan.Apply();
        var reset = mode == Operation.Reset;
        var keep = mode == Operation.KeepData;
        Check(new[] { exe, resource, update, pending, download, link }.All(p => File.Exists(p) == reset), "program, shortcuts and update cache " + mode);
        Check(new[] { old, receiver, custom, journal, quiz }.All(p => File.Exists(p) == (teacher || keep)), "both generations of classroom binding " + mode);
        Check(new[] { desktop, session, another }.All(p => File.Exists(p) == (!teacher || keep)), "teacher login per origin " + mode);
        using (var key = user.OpenSubKey(Key(teacher)))
            Check((key != null) == reset && (run.GetValue("ICeClass") != null) == teacher &&
                run.GetValue("CloudRemoteShouter") != null, "only matching startup and uninstall entries");
        Check(protectedFiles.All(File.Exists) && File.Exists(stranger), "preserve other files, shortcuts and shared resources");
    }

    private static void FailureChecks(RegistryKey user)
    {
        var app = Combine(Root, "blocked");
        var data = Combine(Root, "other-profile");
        var exe = Write(app, Classroom);
        var keep = Write(app, "config.json", "{\"Unrelated\":true}");
        var identity = Write(data, @"Receiver\config.json", Binding);
        var busy = Write(data, @"CardQuiz\round");
        void Remove() {
            var plan = new RemovalPlan();
            plan.Add(exe, data, false, Operation.Uninstall, "", user, Array.Empty<string>());
            plan.Apply();
        }
        using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.None))
            Blocked(Remove, "open profile blocks all changes");
        using (File.Open(Write(app, @".updates\install.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Blocked(Remove, "live update lock");
        Check(File.Exists(exe) && File.Exists(identity), "no partial cleanup after failed preflight");
        Register(user, false, Combine(Root, "other", Classroom), "other.exe", "2.5.47");
        Remove();
        using (var key = user.OpenSubKey(Key(false)))
            Check(File.Exists(keep) && key != null, "unrelated config.json and different install registration");
        Write(app, Classroom);
        Write(app, @".updates\install-journal.json");
        Blocked(Remove, "incomplete rollback");
        var dangerous = Combine(Root, "link-profile");
        var target = Write(Root, @"outside\fake\keep.txt");
        Directory.CreateDirectory(dangerous);
        var make = new ProcessStartInfo(Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoProfile -NonInteractive -Command \"New-Item -ItemType Junction -Path $env:TEST_LINK -Target $env:TEST_DEST | Out-Null\"")
            { UseShellExecute = false, CreateNoWindow = true };
        make.EnvironmentVariables["TEST_LINK"] = Combine(dangerous, "Receiver");
        make.EnvironmentVariables["TEST_DEST"] = GetDirectoryName(target);
        using var process = Process.Start(make);
        process.WaitForExit();
        Check(process.ExitCode == 0 && (File.GetAttributes(Combine(dangerous,"Receiver")) & FileAttributes.ReparsePoint) != 0, "fixture junction");
        var fresh = Write(Root, @"fresh\ICeClass.exe");
        Blocked(() => new RemovalPlan().Add(fresh, dangerous, false, Operation.Reset, "", user, Array.Empty<string>()), "junction refused");
        Check(File.Exists(target) && File.Exists(fresh), "no changes outside managed profile");
    }

    private static void CheckBoth(RegistryKey user)
    {
        var area = Combine(Root, "both");
        var data = Combine(area, "profile");
        var first = Write(area, @"room\ICeClass.exe");
        var second = Write(area, @"teacher\ICeClass.Desktop.exe");
        Write(area, @"room\Resources\program-manifest.json", "{\"version\":\"2.5.47\",\"size\":1,\"sha256\":\"fixture\"}");
        Write(area, @"room\Resources\VoiceResources\VideoBooth.zip");
        Write(area, @"teacher\Resources\voice-resources.json", "{\"files\":[]}");
        Write(area, @"teacher\Resources\VoiceResources\Asr\model.int8.onnx");
        var binding = Write(data, @"Receiver\config.json", Binding);
        var cookie = Write(data, @"Desktop\Profiles\school\Cookies");
        var reserved = Write(data, @"Release\recovery");
        void Both()
        {
            var plan = new RemovalPlan();
            plan.Add(first, data, false, Operation.Uninstall, "", user, Array.Empty<string>());
            plan.Add(second, data, true, Operation.Uninstall, "", user, Array.Empty<string>());
            plan.Apply();
        }
        using (File.Open(cookie, FileMode.Open, FileAccess.Read, FileShare.None))
            Blocked(Both, "second client lock stops combined operation");
        Check(File.Exists(binding) && File.Exists(first), "first client survives combined preflight failure");
        Both();
        Check(!Directory.Exists(GetDirectoryName(first)) && !Directory.Exists(GetDirectoryName(second)) &&
            !File.Exists(binding) && !File.Exists(cookie) && File.Exists(reserved), "combined uninstall removes both app folders only");
        Write(area, @"room\ICeClass.exe");
        Write(area, @"teacher\ICeClass.Desktop.exe");
        Check(!File.Exists(binding) && !File.Exists(cookie) && !File.Exists(Combine(area, @"room\config.json")),
            "clean reinstallation cannot inherit the old identity");
    }

    private static string CopyProgram(string folder, bool teacher)
    {
        var original = Combine(GetDirectoryName(Root.TrimEnd('\\')), "bin",
            teacher ? "ICeClass.Desktop" : "Receiver", "release", ProgramName(teacher));
        Directory.CreateDirectory(folder);
        var path = Combine(folder, ProgramName(teacher));
        File.Copy(original, path);
        return path;
    }

    private static void CheckDiscovery(RegistryKey user)
    {
        var area = Combine(Root, "自动检测");
        var local = Combine(area, "Local");
        var data = Combine(local, "ICeClass");
        var menus = new[] { Combine(area, "Desktop"), Combine(area, "Programs", "ICeClass") };
        var standalone = Combine(area, "新包", ToolName);
        string running = null;
        Discovery Discover(string tool) => new Discovery(user, local, menus, tool, c => c.IsTeacher ? running : null);
        var source = Discover(standalone);
        var fresh = CopyProgram(Combine(area, "新包", "教室端"), false);
        var other = CopyProgram(Combine(area, "新包", "Windows教师端"), true);
        var unrelated = Write(data, @"TencentCloud\keep");
        var shared = Write(data, @"Voice\sensevoice-small-int8-2365baea\model.int8.onnx");
        var wrong = Write(area, @"other\ICeClass.exe");
        var wrongLink = Link(menus[1], "班伴教室端", wrong);
        Check(!source.Scan().Any(c => c.Found) && source.Incomplete, "no targets for unused packages, shared files or an unrelated executable");
        var identity = Write(data, @"Receiver\config.json", Binding);
        var cookies = Write(data, @"Desktop\Profiles\school\Cookies");
        var remnants = source.Scan();
        Check(remnants.All(c => c.Found && c.HasProfile && !c.Installed), "both user profiles found without a program or a registry key");
        Blocked(() => source.Prepare(remnants, Operation.KeepData), "cannot keep a profile with no program to remove");
        source.Prepare(new[] { remnants[0] }, Operation.Uninstall).Apply();
        Check(!File.Exists(identity) && File.Exists(cookies) && File.Exists(unrelated) && File.Exists(shared),
            "profile-only cleanup leaves other client, operations and shared models intact");

        var old = CopyProgram(Combine(local, "Programs", "ICeClass"), false);
        var teacher = CopyProgram(Combine(local, "Programs", "ICeClassDesktop"), true);
        Check(source.Scan().All(c => c.Programs.Count == 1), "both legacy default installations");
        var room = CopyProgram(Combine(area, "由 快捷方式 找到"), false);
        var teacherLink = Link(menus[1], "班伴工作台", teacher);
        var roomLink = Link(menus[0], "ICeClass 班伴 教室端", room);
        var first = source.Scan();
        Check(first[0].Programs.Contains(room) && first[1].Programs.Count == 1, "shortcut discovery and case-insensitive deduplication");
        var startup = CopyProgram(Combine(area, "自启动 目录"), false);
        using var run = user.CreateSubKey(Run);
        run.SetValue("ICeClass", "\"" + startup + "\" --background");
        Check(source.Scan()[0].Programs.Contains(startup), "quoted custom startup path");
        var backup = CopyProgram(Combine(area, "隔离预览"), false);
        Write(GetDirectoryName(backup), @"AcceptanceProfile\Receiver\config.json");
        Check(!Discover(Combine(GetDirectoryName(backup), "Resources", ToolName)).Scan()[0].Programs.Contains(backup),
            "acceptance profiles excluded");
        var earlier = CopyProgram(Combine(area, "旧目录"), false);
        var current = CopyProgram(Combine(area, "新目录"), false);
        var config = Write(GetDirectoryName(earlier), "config.json", Binding);
        Register(user, false, earlier, Combine(GetDirectoryName(earlier), ToolName), "2.5.46");
        Register(user, false, current, Combine(GetDirectoryName(current), ToolName), "2.5.47");
        Register(user, false, current, Combine(GetDirectoryName(current), ToolName), "2.5.47");
        running = CopyProgram(Combine(area, "直接启动"), true);
        var portable = running;
        var all = source.Scan();
        foreach (Operation mode in Enum.GetValues(typeof(Operation)))
        {
            var receipt = new MaintenanceRequest(all, mode).Receipt();
            var match = MaintenanceRequest.Match(source.Scan(), receipt);
            Check(match.Mode == mode && match.Clients.Length == 2, "rechecked both clients " + mode);
            receipt[0] = 99;
            Blocked(() => MaintenanceRequest.Match(all, receipt), "reject unknown operation");
        }
        var verified = new MaintenanceRequest(new[] { all[0] }, Operation.Uninstall).Receipt();
        var changed = source.Scan();
        changed[0].Programs.Add(Combine(area, "unexpected", Classroom));
        Blocked(() => MaintenanceRequest.Match(changed, verified), "never expand a confirmed selection");
        Blocked(() => MaintenanceRequest.Match(all, new byte[0]), "truncated request cannot confirm");
        Check(all[0].Programs.Count == 5 && all[0].Programs.Contains(earlier) && all[0].Programs.Contains(current),
            "new and historical registered installations deduplicated with legacy sources");
        running = null;
        Check(all[1].Programs.Contains(portable) && source.Scan()[1].Programs.Contains(portable),
            "running direct launch remembered after normal tray exit");
        var nearby = Discover(Combine(GetDirectoryName(teacher), "Resources", ToolName)).Scan();
        Check(nearby[1].Preferred && !nearby[0].Preferred, "client containing this tool takes precedence");
        var roomPrograms = all[0].Programs.ToArray();
        using (File.Open(config, FileMode.Open, FileAccess.Read, FileShare.None))
            Blocked(() => source.Prepare(all, Operation.Uninstall), "lock in an earlier copy blocks all clients");
        Check(roomPrograms.All(File.Exists) && File.Exists(cookies), "failed automatic preflight preserves everything");
        source.Prepare(new[] { all[0] }, Operation.Uninstall).Apply();
        Check(!roomPrograms.Any(File.Exists) && !File.Exists(config) && !File.Exists(roomLink) &&
            run.GetValue("ICeClass") == null && user.OpenSubKey(Key(false)) == null, "all detected classroom copies, legacy binding and startup removed");
        Check(File.Exists(teacher) && File.Exists(cookies) && File.Exists(teacherLink) && File.Exists(backup) &&
            File.Exists(fresh) && File.Exists(other) && File.Exists(wrongLink) && File.Exists(wrong), "other client, previews, untrusted files and unlaunched packages preserved");
        source.Prepare(new[] { all[1] }, Operation.Uninstall).Apply();
        Check(!File.Exists(teacher) && !File.Exists(portable) && !File.Exists(cookies) && !File.Exists(teacherLink),
            "all detected teacher copies and profiles removed");
        Check(!source.Scan().Any(c => c.Found), "rescan no longer offers removed clients");
        var orphanBinding = Write(GetDirectoryName(old), "config.json", Binding);
        var unknown = Write(GetDirectoryName(old), "notes.txt");
        var icon = Write(data, @"icons\app-icon-rounded.ico");
        var leftovers = source.Scan()[0];
        Check(leftovers.Missing.Contains(old), "old classroom binding found after manual EXE removal");
        source.Prepare(new[] { leftovers }, Operation.Uninstall).Apply();
        Check(!File.Exists(orphanBinding) && !File.Exists(icon) && File.Exists(unknown), "recognized legacy binding and icon only");
        var externalFile = Write(area, @"unverified\Resources\VoiceResources\manifest.json");
        var stale = Link(menus[0], "班伴教师端", Combine(area, "unverified", Teacher));
        var orphan = source.Scan()[1];
        Check(!orphan.Installed && orphan.Missing.Count == 1, "stale shortcut is a remnant, not an installation");
        source.Prepare(new[] { orphan }, Operation.Uninstall).Apply();
        Check(!File.Exists(stale) && File.Exists(externalFile), "stale shortcut never authorizes deletion in the target directory");
        var broken = Combine(area, "broken", Classroom);
        var helper = Combine(area, "broken", "Resources", ToolName);
        Directory.CreateDirectory(GetDirectoryName(helper));
        File.Copy(Application.ExecutablePath, helper);
        var legacy = Write(area, @"broken\config.json", Binding);
        Register(user, false, broken, helper, "2.5.47");
        var damaged = source.Scan()[0];
        Check(damaged.Missing.Contains(broken), "registered installation with missing main executable");
        source.Prepare(new[] { damaged }, Operation.Uninstall).Apply();
        Check(!File.Exists(legacy) && !File.Exists(helper) && user.OpenSubKey(Key(false)) == null, "verified broken installation cleanup");
        var replaced = CopyProgram(Combine(area, "待替换"), true);
        var original = Discover(Combine(GetDirectoryName(replaced), ToolName));
        var targets = original.Scan();
        File.WriteAllText(replaced, "foreign");
        Blocked(() => original.Prepare(new[] { targets[1] }, Operation.Uninstall), "program identity rechecked after confirmation");
        Check(File.Exists(replaced), "replacement left untouched");
    }

    private static void CheckPreviousClassroom(RegistryKey user)
    {
        var previous = Environment.GetEnvironmentVariable("ICECLASS_TEST_PREVIOUS_CLASSROOM");
        if (string.IsNullOrEmpty(previous)) return;
        var area = Combine(Root, "upgrade");
        var menu = Combine(area, "Desktop");
        var source = new Discovery(user, area, new[] { menu }, Combine(area, ToolName), _ => null);
        var folder = Directory.CreateDirectory(Combine(area, "旧版直开")).FullName;
        var path = Combine(folder, Classroom);
        File.Copy(previous, path);
        var link = Link(menu, "ICeClass 班伴 教室端", path);
        var old = Write(folder, "config.json", Binding);
        var identity = Write(source.Data, @"Receiver\config.json", Binding);
        var room = source.Scan()[0];
        Check(room.Programs.Single() == path, "unregistered previous classroom located by shortcut");
        source.Prepare(new[] { room }, Operation.Uninstall).Apply();
        Check(!File.Exists(path) && !File.Exists(link) && !File.Exists(old) && !File.Exists(identity) && File.Exists(previous),
            "previous classroom copy and both bindings removed, original kept");
        CopyProgram(folder, false);
        Check(!File.Exists(old) && !File.Exists(identity), "new classroom install starts without inherited bindings");
    }

    private static void CheckDelivery(RegistryKey user)
    {
        var delivery = Environment.GetEnvironmentVariable("ICECLASS_TEST_DELIVERY");
        if (string.IsNullOrEmpty(delivery)) return;
        var area = Combine(Root, "package");
        var source = new Discovery(user, area, Array.Empty<string>(), Combine(area, ToolName), _ => null);
        void CopyFolder(string from, string to)
        {
            CheckPath(from);
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(from))
            {
                CheckPath(file);
                File.Copy(file, Combine(to, GetFileName(file)));
            }
            foreach (var child in Directory.GetDirectories(from)) CopyFolder(child, Combine(to, GetFileName(child)));
        }
        var rooms = new[] { "教室端", "Windows教师端" };
        foreach (var teacher in new[] { false, true })
        {
            var name = rooms[teacher ? 1 : 0];
            var target = Combine(area, name);
            CopyFolder(Combine(delivery, name), target);
            Register(user, teacher, Combine(target, ProgramName(teacher)), Combine(target, "Resources", ToolName), "fixture");
        }
        var clients = source.Scan();
        Check(clients.All(c => c.Programs.Count == 1) && !source.Incomplete, "both production-format packages detected");
        source.Prepare(clients, Operation.Uninstall).Apply();
        Check(rooms.All(name => !Directory.Exists(Combine(area, name))), "all delivered files removed from isolated copies");
        Check(rooms.All(name => File.Exists(Combine(delivery, name, "Resources", ToolName))), "original delivery untouched");
    }

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr target, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int op);

    private static Bitmap ReadClient(Form window)
    {
        // Inspect only this test window's own client DC after WM_PAINT. DrawToBitmap
        // instead sends WM_PRINT, which can hide stale pixels in child buffers.
        window.Update();
        var bitmap = new Bitmap(window.ClientSize.Width, window.ClientSize.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var source = Graphics.FromHwnd(window.Handle);
        using var target = Graphics.FromImage(bitmap);
        var src = source.GetHdc();
        var dest = target.GetHdc();
        try
        {
            if (!BitBlt(dest, 0, 0, bitmap.Width, bitmap.Height, src, 0, 0, 0x00CC0020))
                throw new Exception("Cannot read the test form surface");
        }
        finally { target.ReleaseHdc(dest); source.ReleaseHdc(src); }
        return bitmap;
    }

    private static void CheckWindow(RegistryKey user)
    {
        using var display = Graphics.FromHwnd(IntPtr.Zero);
        double scale = display.DpiX / 96.0;
        int Px(int value) => (int)Math.Round(scale * value);
        Console.WriteLine("Checking native display scale " + display.DpiX + " DPI");
        var area = Combine(Root, "window");
        var room = CopyProgram(Combine(area, "Programs", "ICeClass"), false);
        var teacher = CopyProgram(Combine(area, "Programs", "ICeClassDesktop"), true);
        void WaitForScan(Button refresh)
        {
            var watch = Stopwatch.StartNew();
            do { Application.DoEvents(); Thread.Sleep(8); } while (!refresh.Enabled && watch.ElapsedMilliseconds < 5000);
            Check(refresh.Enabled, "automatic detection completes without a file dialog");
        }
        void Snapshot(Form window, string name)
        {
            using var painted = ReadClient(window);
            painted.Save(Combine(Root, "painted-" + name + ".png"));
            using var bitmap = new Bitmap(window.Width, window.Height);
            window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, window.Size));
            bitmap.Save(Combine(Root, "maintenance-" + name + ".png"));

            // Compare the normal child paint with a fresh full-window render. Allow
            // small antialiasing differences, but catch black corners and stale text.
            var origin = window.PointToScreen(Point.Empty);
            var controls = window.Controls.Cast<Control>();
            foreach (var button in controls.Concat(controls.SelectMany(c => c.Controls.Cast<Control>()))
                .OfType<ButtonBase>().Where(b => b.Visible))
            {
                var start = button.PointToScreen(Point.Empty);
                bool Matches(int x, int y)
                {
                    var a = painted.GetPixel(start.X - origin.X + x, start.Y - origin.Y + y);
                    var b = bitmap.GetPixel(start.X - window.Left + x, start.Y - window.Top + y);
                    return Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) < 60;
                }
                int total = 0, wrong = 0;
                for (int y = 1; y < button.Height; y += 4)
                    for (int x = 1; x < button.Width; x += 4)
                    {
                        total++;
                        if (!Matches(x, y)) wrong++;
                    }
                Check(Matches(1, 1) && Matches(button.Width - 2, button.Height - 2) && wrong * 50 <= total,
                    name + " live background " + button.Text.Split('\r')[0]);
            }
        }
        var empty = Combine(Root, "empty");
        var source = new Discovery(user, empty, Array.Empty<string>(), Combine(empty, ToolName), _ => null);
        using var clean = new MaintenanceWindow(source, true) { Opacity = 0, ShowInTaskbar = false };
        void Review(Client[] selection, Operation? mode, bool preview, string snapshot = null)
        {
            using var dialog = new ReviewWindow(selection, mode, preview) { Opacity = 0, ShowInTaskbar = false };
            var list = dialog.Controls.OfType<Panel>().Single().Controls.OfType<TextBox>().Single();
            var confirm = dialog.Controls.OfType<Button>().SingleOrDefault(b => b.DialogResult == DialogResult.OK);
            bool cancelFocused = false, fits = false;
            using var tick = new System.Windows.Forms.Timer { Interval = 100 };
            tick.Tick += (_, __) =>
            {
                tick.Stop();
                if (snapshot != null) Snapshot(dialog, snapshot);
                var cancel = (Button)dialog.CancelButton;
                cancelFocused = cancel.Focused;
                fits = list.ScrollBars == ScrollBars.Vertical ||
                    (list.GetLineFromCharIndex(list.TextLength) + 1) * list.Font.Height <= list.Height;
                cancel.PerformClick();
                Check(dialog.DialogResult == DialogResult.Cancel, "cancel sets a safe result " + mode);
            };
            dialog.Shown += (_, __) => tick.Start();
            var result = dialog.ShowDialog(clean);
            Check(dialog.AcceptButton == null && cancelFocused &&
                (mode == null ? confirm == null : confirm != null && confirm.Enabled == !preview),
                "confirmation requires an explicit action and respects read-only preview " + mode);
            Check(list.ReadOnly && list.WordWrap && fits &&
                selection.All(c => list.Text.Contains(c.Title) && c.Programs.All(path => list.Text.Contains(GetDirectoryName(path)))) &&
                selection.Where(c => c.HasProfile).All(c => list.Text.Contains(c.Profile) == (mode != Operation.KeepData)),
                "review lists complete locations and affected profiles " + mode);
            Check(dialog.Controls.OfType<Label>().All(l => TextRenderer.MeasureText(l.Text, l.Font).Width <= l.Width &&
                dialog.ClientRectangle.Contains(l.Bounds) && l.Bottom <= list.Parent.Top),
                "review warning fits " + mode);
            Check(result == DialogResult.Cancel && !dialog.Visible, "close review without action " + mode);
        }
        foreach (var width in new[] { 552, 420 })
        {
            var discovery = new Discovery(user, area, Array.Empty<string>(),
                Combine(GetDirectoryName(teacher), "Resources", ToolName), _ => null);
            using var form = new MaintenanceWindow(discovery, true);
            if (width != 552) form.ClientSize = new Size(Px(width), form.ClientSize.Height);
            form.ShowInTaskbar = false;
            form.Opacity = 0;
            form.Show();
            var controls = form.Controls.Cast<Control>().SelectMany(c => c.Controls.Cast<Control>()).ToList();
            var boxes = controls.OfType<CheckBox>().ToArray();
            var buttons = controls.OfType<Button>().ToList();
            var refresh = buttons.Single(b => b.Text == "重新检测");
            var remove = buttons.Single(b => b.Text == "彻底卸载");
            WaitForScan(refresh);
            Check(Math.Abs(form.ClientSize.Width - Px(width)) <= 1 &&
                Math.Abs(form.ClientSize.Height - Px(372)) <= 1, "DPI-aware form size " + width);
            Check(boxes.Length == 2 && boxes[1].Checked && !boxes[0].Checked && remove.Enabled &&
                form.AcceptButton == null && form.CancelButton != null && ((Button)form.CancelButton).Focused,
                "automatic preferred client, no destructive default action and Escape cancels " + width);
            Snapshot(form, width.ToString());
            var more = buttons.Single(b => b.Text == "其他操作");
            Check(more.Visible && more.ContextMenuStrip.Items.OfType<ToolStripMenuItem>().Select(i => i.Text)
                .SequenceEqual(new[] { "重置，保留程序", "卸载，保留资料", "查看详情" }),
                "secondary actions available in one menu " + width);
            Check(controls.All(c => c.Parent.ClientRectangle.Contains(c.Bounds) && !c.Text.Contains(area)) &&
                buttons.All(a => buttons.All(b => a == b || a.Parent != b.Parent || !a.Bounds.IntersectsWith(b.Bounds))),
                "compact layout with no paths or overlapping buttons " + width);
            using var title = new Font(form.Font.FontFamily, 13.5F, FontStyle.Bold);
            Check(buttons.All(b => b.TabStop && b.Width >= TextRenderer.MeasureText(b.Text, b.Font).Width) &&
                boxes.All(b => b.TabStop && b.AccessibleName.Contains(((Client)b.Tag).Version) &&
                    b.Text.Split('\n').All(line => TextRenderer.MeasureText(line, title).Width <= b.Width - Px(144))),
                "keyboard and client names, versions and action labels fit " + width);
            boxes[1].Checked = false;
            Check(!remove.Enabled && !more.Visible, "cannot proceed with no selected client " + width);
            boxes[0].Checked = boxes[1].Checked = true;
            Check(remove.Enabled && boxes.All(b => b.Checked), "both clients can be selected " + width);
            foreach (var control in controls.OfType<ButtonBase>()) control.Refresh();
            Snapshot(form, "repaint-" + width);
            refresh.PerformClick();
            WaitForScan(refresh);
            Check(boxes[1].Checked && !boxes[0].Checked, "refresh restores preferred client " + width);
            ((Button)form.CancelButton).PerformClick();
            Check(!form.Visible && File.Exists(room) && File.Exists(teacher), "cancel is read only " + width);
        }

        // Exercise nested confirmation windows under the same message loop as Program.Main.
        clean.Shown += (_, __) => clean.BeginInvoke(new Action(() =>
        {
            var actions = clean.Controls.Cast<Control>().SelectMany(c => c.Controls.OfType<Button>()).ToList();
            var rescan = actions.Single(b => b.Text == "重新检测");
            var primary = actions.Single(b => b.Text == "彻底卸载");
            WaitForScan(rescan);
            Check(!primary.Enabled && !actions.Any(b => b.Visible && b.Text == "查看详情"), "nothing found disables destructive actions");
            Snapshot(clean, "empty");
            var cookies = Write(source.Data, @"Desktop\Profiles\school\Cookies");
            var desktopLog = Write(source.Data, @"Desktop\desktop.log");
            var log = Write(source.Data, @"logs\receiver.log");
            rescan.PerformClick();
            WaitForScan(rescan);
            Check(primary.Enabled && primary.Text == "清除残留" && actions.Any(b => b.Visible && b.Text == "查看详情" &&
                b.ContextMenuStrip == null), "automatic data-only action, no program options");
            var detected = clean.Controls.Cast<Control>().SelectMany(c => c.Controls.OfType<CheckBox>()).ToArray();
            Check(!detected[0].Checked && detected[0].AccessibleDescription.EndsWith("运行日志") &&
                detected[1].Checked && detected[1].AccessibleDescription.Contains("登录资料目录"),
                "distinguish a log from an identity and prioritize the login profile");
            Snapshot(clean, "profile");
            Review(new[] { (Client)detected[1].Tag }, Operation.Uninstall, true, "residual-review");
            CopyProgram(Combine(empty, "Programs", "ICeClass"), false);
            rescan.PerformClick();
            WaitForScan(rescan);
            Snapshot(clean, "mixed");
            detected[1].Checked = true;
            Check(primary.Text == "彻底卸载" && actions.Any(b => b.Text == "查看详情" && b.ContextMenuStrip == null),
                "combined program and remnant selection offers complete removal only");
            var selected = detected.Select(b => (Client)b.Tag).ToArray();
            Review(selected, Operation.Uninstall, false, "confirm");
            Review(selected, null, true);
            Review(new[] { selected[0] }, Operation.KeepData, false);
            Review(new[] { selected[0] }, Operation.Reset, true);
            var many = new Client(false);
            for (var i = 0; i < 12; i++) many.Programs.Add(Combine(area, new string('x', 100), "位置" + i, Classroom));
            Review(new[] { many }, Operation.Uninstall, true, "long");
            ((Button)clean.CancelButton).PerformClick();
            Check(File.Exists(cookies) && File.Exists(log) && File.Exists(desktopLog), "preview does not clear residual login or logs");
        }));
        Application.Run(clean);
    }

    private static void CheckHandoff(string key)
    {
        // Use dedicated test executables, a private registry branch and a synthetic profile.
        // Never run the product's default discovery against the workstation.
        if (Process.GetProcessesByName("ICeClass").Length != 0)
        {
            Console.WriteLine("SKIP occupied classroom host, cannot run isolated exit test");
            return;
        }
        var area = Combine(Root, "handoff");
        var owner = Combine(area, "host", Classroom);
        var helper = Combine(area, "host", "Resources", ToolName);
        var config = Write(area, @"ICeClass\Receiver\config.json", Binding);
        var preserved = Write(area, @"ICeClass\Desktop\Profiles\school\Cookies");
        Directory.CreateDirectory(GetDirectoryName(helper));
        File.Copy(Application.ExecutablePath, owner);
        File.Copy(Application.ExecutablePath, helper);
        var start = new ProcessStartInfo(owner, "--owner-test") { UseShellExecute = false, CreateNoWindow = true };
        start.EnvironmentVariables["ICECLASS_FIXTURE_KEY"] = key.Substring(key.Length - 32);
        using var host = Process.Start(start);
        Check(host.WaitForExit(15000) && host.ExitCode == 0, "in-app confirmation acknowledged before exit");
        Check(SpinWait.SpinUntil(() => !Directory.Exists(GetDirectoryName(owner)), 16000),
            "background worker removed exited host and itself");
        Check(!File.Exists(config) && File.Exists(preserved), "only the confirmed client profile was removed");
    }

    private static int RunHandoffFixture(string[] args)
    {
        var token = Guid.ParseExact(Environment.GetEnvironmentVariable("ICECLASS_FIXTURE_KEY"), "N");
        using var user = Registry.CurrentUser.OpenSubKey(@"Software\ICeClass-Maintenance-Checks-" + token.ToString("N"), true);
        var worker = args.Length == 2;
        var host = worker ? Directory.GetParent(Root.TrimEnd('\\')).FullName : Root.TrimEnd('\\');
        var area = GetDirectoryName(host);
        if (GetFileName(area) != "handoff" || GetFileName(host) != "host" || user == null) return 2;
        var owner = Combine(host, Classroom);
        var helper = Combine(host, "Resources", ToolName);
        var discovery = new Discovery(user, area, Array.Empty<string>(), helper, c => c.IsTeacher ? null : owner);
        if (worker) { Program.CompleteAfterExit(args[1], discovery); return 0; }
        var selected = discovery.Scan().Single(c => c.Preferred);
        var request = new MaintenanceRequest(new[] { selected }, Operation.Uninstall);
        var id = Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(MaintenanceRequest.PipePrefix + id,
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var child = Process.Start(new ProcessStartInfo(helper, "--worker-test " + id)
            { UseShellExecute = false, CreateNoWindow = true });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        request.SendAsync(pipe, child.Id, timeout.Token).GetAwaiter().GetResult();
        return !child.WaitForExit(200) && File.Exists(Combine(area, @"ICeClass\Receiver\config.json")) ? 0 : 3;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length >= 1 && (args[0] == "--owner-test" || args[0] == "--worker-test"))
        {
            try { return RunHandoffFixture(args); }
            catch (Exception error) { Console.Error.WriteLine(error); return 2; }
        }
        var cleanup = Combine(Root, "waiter [课堂]");
        var own = Combine(cleanup, "Resources", ToolName);
        if (args.SequenceEqual(new[] { "--waiter-test" }))
        {
            Program.FinishAfterExit(Application.ExecutablePath, Directory.GetParent(Root.TrimEnd('\\')).FullName);
            return 0;
        }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Program.InitializeWindowing();
        var key = @"Software\ICeClass-Maintenance-Checks-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var user = Registry.CurrentUser.CreateSubKey(key))
            {
                foreach (var teacher in new[] { false, true })
                    foreach (Operation mode in Enum.GetValues(typeof(Operation))) Scenario(user, teacher, mode);
                FailureChecks(user);
                CheckBoth(user);
            }
            using (var detection = Registry.CurrentUser.CreateSubKey(key + @"\detection")) CheckDiscovery(detection);
            using (var previous = Registry.CurrentUser.CreateSubKey(key + @"\previous")) CheckPreviousClassroom(previous);
            using (var delivery = Registry.CurrentUser.CreateSubKey(key + @"\delivery")) CheckDelivery(delivery);
            using (var windows = Registry.CurrentUser.CreateSubKey(key + @"\windows")) CheckWindow(windows);
            CheckHandoff(key);
            Directory.CreateDirectory(GetDirectoryName(own));
            File.Copy(Application.ExecutablePath, own);
            using var child = Process.Start(new ProcessStartInfo(own, "--waiter-test") { UseShellExecute = false, CreateNoWindow = true });
            Check(child.WaitForExit(10000) && child.ExitCode == 0, "helper closes on its own");
            Check(SpinWait.SpinUntil(() => !Directory.Exists(cleanup), 15000), "helper and empty program folders removed");
            Console.WriteLine(passed + " maintenance checks passed");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { Registry.CurrentUser.DeleteSubKeyTree(key, false); }
    }
}
