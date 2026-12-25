#nullable disable
using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;

namespace ICeClass.Maintenance
{
    // Shared by the .NET 8 clients and the independent Windows maintenance program.
    internal static class WindowsInstall
    {
        internal const string ToolName = "重置与卸载.exe";
        internal const string Product = "ICeClass Maintenance";
        internal const string Classroom = "ICeClass.exe", Teacher = "ICeClass.Desktop.exe";
        internal const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        internal const string Locations = "ICeClassLocations";
        internal static string Key(bool teacher) => @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" +
            (teacher ? "ICeClassDesktop" : "ICeClassReceiver");
        internal static string Name(bool teacher) => teacher ? "教师端" : "教室端";
        internal static string ProgramName(bool teacher) => teacher ? Teacher : Classroom;
        internal static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        internal static FileAttributes? Inspect(string path)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("请先检查符号链接或目录联接 " + path);
            return attributes;
        }

        internal static void CheckPath(string path)
        {
            for (var current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
                Inspect(current);
        }

        internal static void Register(RegistryKey user, bool teacher, string exe, string tool, string version)
        {
            using var key = user.CreateSubKey(Key(teacher));
            // Windows shows one entry per client. Keep previous locations when an upgrade
            // is launched in a different folder. Discovery must revalidate every candidate.
            var previous = key.GetValue(Locations) as string[] ?? Array.Empty<string>();
            var locations = new[] { Path.GetDirectoryName(exe), key.GetValue("InstallLocation") as string }
                .Concat(previous).Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToArray();
            key.SetValue(Locations, locations, RegistryValueKind.MultiString);
            key.SetValue("DisplayName", "ICeClass 班伴 · " + Name(teacher));
            key.SetValue("Publisher", "ICeCreamChat");
            key.SetValue("DisplayVersion", version);
            key.SetValue("InstallLocation", Path.GetDirectoryName(exe));
            key.SetValue("DisplayIcon", "\"" + exe + "\",0");
            key.SetValue("UninstallString", "\"" + tool + "\"");
            key.SetValue("NoModify", 1);
            key.SetValue("NoRepair", 1);
        }
    }
}
