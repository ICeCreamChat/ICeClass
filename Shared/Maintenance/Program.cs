using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using System.Windows.Forms;
using static ICeClass.Maintenance.WindowsInstall;

[assembly: AssemblyTitle("ICeClass 班伴 · 重置与卸载")]
[assembly: AssemblyProduct(ICeClass.Maintenance.WindowsInstall.Product)]
[assembly: AssemblyCompany("ICeCreamChat")]

namespace ICeClass.Maintenance
{
    internal static class Program
    {
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();

        internal static void InitializeWindowing()
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
        }

        [STAThread]
        private static void Main(string[] args)
        {
            var handoff = args.Length == 2 && args[0] == MaintenanceRequest.FinishArgument &&
                Guid.TryParseExact(args[1], "N", out _);
            if (!handoff && args.Length != 0 && !args.SequenceEqual(new[] { "--preview" })) return;
            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
            InitializeWindowing();
            try
            {
                var preview = Environment.GetEnvironmentVariable("ICECLASS_ACCEPTANCE_PROFILE") == "1";
                if (handoff)
                {
                    if (!preview) CompleteAfterExit(args[1], Discovery.Current(Application.ExecutablePath));
                    return;
                }
                Application.Run(new MaintenanceWindow(Discovery.Current(Application.ExecutablePath), preview || args.Length > 0));
            }
            catch (Exception error) { MessageBox.Show(error.Message, handoff ? "班伴 · 操作未完成" : "无法打开重置与卸载", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

        internal static void CompleteAfterExit(string id, Discovery discovery)
        {
            var committed = false;
            try
            {
                using var pipe = new NamedPipeClientStream(".", MaintenanceRequest.PipePrefix + id, PipeDirection.InOut,
                    PipeOptions.None, System.Security.Principal.TokenImpersonationLevel.Identification);
                pipe.Connect(5000);
                if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid)) return;
                using var parent = Process.GetProcessById(pid);
                using var self = Process.GetCurrentProcess();
                if (parent.SessionId != self.SessionId) return;
                var host = parent.MainModule.FileName;
                var root = Path.GetDirectoryName(host);
                if (!Same(Path.Combine(root, "Resources", ToolName), Application.ExecutablePath) &&
                    !Same(Path.Combine(root, ToolName), Application.ExecutablePath)) return;
                var detected = discovery.Scan();
                var owner = detected.SingleOrDefault(c => c.Preferred && c.Running && c.Programs.Any(p => Same(p, host)));
                if (owner == null) return;
                using var reader = new BinaryReader(pipe);
                var request = MaintenanceRequest.Match(detected, reader.ReadBytes(MaintenanceRequest.ReceiptSize));
                if (!request.Clients.Contains(owner) || request.Clients.Any(c => c != owner && c.Running)) return;
                pipe.WriteByte(1);
                if (pipe.ReadByte() != 1) return;
                committed = true;
                if (!parent.WaitForExit(60000)) throw new IOException("客户端仍在运行，已取消本次操作。");
                request.Apply(discovery, FinishAfterExit);
            }
            catch (Exception) when (!committed)
            {
                // Before handoff, the settings page owns all errors and the client stays open.
            }
        }

        // Windows locks this EXE until exit. Only the verified helper itself and already empty
        // package directories are left for the waiter. No shell interpolation or recursive removal.
        internal static void FinishAfterExit(string tool, string root)
        {
            const string cleanup = @"
$ErrorActionPreference = 'Stop'
try {
    Wait-Process -Id ([int]$env:ICECLASS_TOOL_PID) -ErrorAction SilentlyContinue
    $tool = $env:ICECLASS_TOOL_EXE
    $root = $env:ICECLASS_TOOL_ROOT
    $folder = [IO.Path]::GetDirectoryName($tool)
    foreach ($path in @($tool, $folder, $root)) {
        for ($current = $path; $current; $current = [IO.Path]::GetDirectoryName($current)) {
            if ([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) { throw $current }
        }
    }
    if (($folder -ne $root -and $folder -ne [IO.Path]::Combine($root,'Resources')) -or
        (Get-FileHash -LiteralPath $tool -Algorithm SHA256).Hash -ne $env:ICECLASS_TOOL_HASH) { throw $tool }
    Remove-Item -LiteralPath $tool -ErrorAction Stop
    foreach ($path in @($folder, $root)) {
        if ([IO.Directory]::Exists($path) -and ![IO.Directory]::GetFileSystemEntries($path).Length) {
            [IO.Directory]::Delete($path,$false)
        }
    }
} catch {
    Add-Type -AssemblyName System.Windows.Forms
    [void][Windows.Forms.MessageBox]::Show('工具文件未能完全移除，请检查 ' + $env:ICECLASS_TOOL_EXE,'班伴')
}";
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe"), "-NoProfile -NonInteractive -Command \"" + cleanup + "\"")
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() };
            using var hash = SHA256.Create();
            // Windows PowerShell must resolve its own modules even if launched from PowerShell 7.
            start.EnvironmentVariables.Remove("PSModulePath");
            start.EnvironmentVariables["ICECLASS_TOOL_HASH"] = BitConverter.ToString(hash.ComputeHash(File.ReadAllBytes(tool))).Replace("-", "");
            start.EnvironmentVariables["ICECLASS_TOOL_PID"] = Process.GetCurrentProcess().Id.ToString();
            start.EnvironmentVariables["ICECLASS_TOOL_EXE"] = tool;
            start.EnvironmentVariables["ICECLASS_TOOL_ROOT"] = root;
            using var waiter = Process.Start(start);
        }
    }
}
