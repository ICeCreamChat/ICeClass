using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace ICeClass.WebViews;

internal static class ClassroomWebViewBrowser
{
    internal const string Executable = "msedgewebview2.exe";
    internal const string FolderVariable = "WEBVIEW2_BROWSER_EXECUTABLE_FOLDER";
    internal const string ProfileVariable = "WEBVIEW2_USER_DATA_FOLDER";
    private const string EvergreenClient = @"SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
    private static readonly Version MinimumVersion = new(122, 0, 2365, 46); // ICoreWebView2_22.

    internal static bool IsSuitableVersion(string? version) => version is not null &&
        Version.TryParse(version.Split(' ', 2)[0], out var actual) && actual >= MinimumVersion;

    internal static string? FindEvergreen(Architecture clientArchitecture)
    {
        // BrowserExecutableFolder overrides must never choose the browser for the AppContainer.
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            using var registry = RegistryKey.OpenBaseKey(hive, hive == RegistryHive.LocalMachine ? RegistryView.Registry32 : RegistryView.Default);
            using var key = registry.OpenSubKey(EvergreenClient);
            if (key?.GetValue("pv") is not string version || !Version.TryParse(version, out var parsed) || parsed < MinimumVersion)
                continue;
            var root = Environment.GetFolderPath(hive == RegistryHive.LocalMachine
                ? Environment.SpecialFolder.ProgramFilesX86 : Environment.SpecialFolder.LocalApplicationData);
            if (root.Length == 0) continue;
            var folder = Path.Combine(root, "Microsoft", "EdgeWebView", "Application", parsed.ToString());
            if (IsCompatible(folder, clientArchitecture)) return folder;
        }
        return null;
    }

    internal static bool IsCompatible(string folder, Architecture clientArchitecture)
    {
        var executable = Path.Combine(folder, Executable);
        if (!File.Exists(executable)) return false;
        try
        {
            if (!IsSuitableVersion(FileVersionInfo.GetVersionInfo(executable).ProductVersion)) return false;
            // Evergreen and Microsoft's x64 cabinet can serve an x86 client on x64 Windows.
            // Validate the browser process for the OS and the embedded DLL for the caller separately.
            var os = RuntimeInformation.OSArchitecture;
            var canRun = ReadMachine(executable) switch
            {
                0x014c => os is Architecture.X86 or Architecture.X64 or Architecture.Arm64,
                0x8664 => os == Architecture.X64 || os == Architecture.Arm64 && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000),
                0xaa64 => os == Architecture.Arm64,
                _ => false
            };
            if (!canRun) return false;
            var (directory, machine) = clientArchitecture switch
            {
                Architecture.X86 => ("x86", 0x014c),
                Architecture.X64 => ("x64", 0x8664),
                Architecture.Arm64 => ("arm64", 0xaa64),
                _ => ("", 0)
            };
            return machine != 0 && ReadMachine(Path.Combine(folder, "EBWebView", directory, "EmbeddedBrowserWebView.dll")) == machine;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static ushort ReadMachine(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[64];
        stream.ReadExactly(header);
        if (header[0] != 'M' || header[1] != 'Z') return 0;
        var offset = BinaryPrimitives.ReadInt32LittleEndian(header[60..]);
        if (offset < header.Length || offset > stream.Length - 6) return 0;
        stream.Position = offset;
        stream.ReadExactly(header[..6]);
        return BinaryPrimitives.ReadUInt32LittleEndian(header) == 0x4550
            ? BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) : (ushort)0;
    }

    internal static bool IsBrowserProcess(uint processId, string folder)
    {
        // QueryFullProcessImageName also works when the x86 booth launched an x64 browser.
        const uint queryLimitedInformation = 0x1000;
        using var handle = OpenProcess(queryLimitedInformation, false, processId);
        var path = new StringBuilder(32768);
        var length = path.Capacity;
        return !handle.IsInvalid && QueryFullProcessImageName(handle, 0, path, ref length) &&
            string.Equals(path.ToString(), Path.Combine(folder, Executable), StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref int length);
}
