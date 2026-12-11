using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using ICeClass.WebViews;
using Microsoft.Win32.SafeHandles;

namespace ICeClass.Receiver;

// Windows creates the process in both the AppContainer and the job before any plugin code runs.
internal sealed class ClassroomPluginProcess(Process process, SafeFileHandle job, ClassroomPluginLaunchFiles files) : IDisposable
{
    internal Process Process { get; } = process;
    internal delegate ClassroomPluginProcess Launch(ClassroomPluginLaunchFiles files, string pipeName, string dataDirectory,
        out NamedPipeServerStream pipe, bool prepare);

    internal sealed class PolicyBlocked(int code) : Win32Exception(code, "Windows 应用策略阻止了独立视频展台。");

    internal static ClassroomPluginProcess Start(ClassroomPluginLaunchFiles files, string pipeName, string dataDirectory,
        out NamedPipeServerStream pipe, bool prepare = false)
    {
        var browser = files.BrowserFolder;
        if (files.UsesHostWebView2 && browser is null)
            throw new InvalidOperationException("教室端尚未准备好展台 WebView2 运行组件。");
        using var container = new AppContainer(ContainerName(dataDirectory));
        var sid = new SecurityIdentifier(container.Sid);
        ClassroomPluginPackage.PrepareBoothData(dataDirectory, sid);
        files.AllowAppContainer(sid);

        var job = CreateJobObject(IntPtr.Zero, null);
        IntPtr attributes = IntPtr.Zero, jobList = IntPtr.Zero, environment = IntPtr.Zero;
        var attributesReady = false;
        Process? process = null;
        NamedPipeServerStream? channel = null;
        try
        {
            if (job.IsInvalid) throw StartupError();
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>())) throw StartupError();

            nuint bytes = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref bytes);
            if (bytes == 0) throw StartupError();
            attributes = Marshal.AllocHGlobal(checked((int)bytes));
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref bytes)) throw StartupError();
            attributesReady = true;
            jobList = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobList, job.DangerousGetHandle());
            // Assign the job when Windows creates the process, before any of its code can run.
            if (!UpdateProcThreadAttribute(attributes, 0, 0x0002000D, jobList, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw StartupError();
            const nuint securityCapabilitiesAttribute = 0x00020009;
            if (!UpdateProcThreadAttribute(attributes, 0, securityCapabilitiesAttribute, container.SecurityCapabilities,
                    (nuint)Marshal.SizeOf<SecurityCapabilities>(), IntPtr.Zero, IntPtr.Zero)) throw StartupError();

            channel = CreatePipe(pipeName, sid);
            environment = Marshal.StringToHGlobalUni(BuildEnvironment(browser, dataDirectory));
            var startup = new ExtendedStartupInfo { Attributes = attributes };
            startup.Info.Size = (uint)Marshal.SizeOf<ExtendedStartupInfo>();
            var entry = files.EntryPoint;
            var command = new StringBuilder(QuotePath(entry) + " --iceclass-pipe " + pipeName + " --data " + QuotePath(dataDirectory));
            if (files.UsesHostWebView2) command.Append(" --browser-folder ").Append(QuotePath(browser!));
            if (prepare) command.Append(" --prepare");
            const uint flags = 0x08000000 | 0x00080000 | 0x00000400 | 0x00000004; // No console, extended startup info, Unicode environment, suspended
            if (!CreateProcess(entry, command, IntPtr.Zero, IntPtr.Zero, false, flags, environment,
                    Path.GetDirectoryName(entry)!, ref startup, out var info))
                throw ProcessCreationError(Marshal.GetLastWin32Error());
            using var initialProcess = new SafeFileHandle(info.Process, ownsHandle: true);
            using var thread = new SafeFileHandle(info.Thread, ownsHandle: true);
            process = Process.GetProcessById((int)info.ProcessId);
            _ = process.SafeHandle;
            if (ResumeThread(thread) == uint.MaxValue) throw StartupError();
            pipe = channel;
            return new ClassroomPluginProcess(process, job, files);
        }
        catch
        {
            job.Dispose();
            channel?.Dispose();
            process?.Dispose();
            throw;
        }
        finally
        {
            if (attributesReady) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(jobList);
            Marshal.FreeHGlobal(environment);
        }
    }

    internal void EndJob() => job.Dispose();

    private static string ContainerName(string dataDirectory)
    {
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(dataDirectory).ToUpperInvariant())));
        return "ICeClass.VideoBooth." + identity[..32];
    }

    internal static void RemovePortableProfile()
    {
        if (!ReceiverConfig.UsesPortableMode) throw new InvalidOperationException("仅允许清理便携展台的 AppContainer。");
        var result = DeleteAppContainerProfile(ContainerName(ReceiverPaths.BoothData));
        if (result < 0)
            throw new InvalidOperationException("无法清理便携展台的 Windows AppContainer。", Marshal.GetExceptionForHR(result));
    }

    public void Dispose()
    {
        EndJob();
        Process.Dispose();
        files.Dispose();
    }

    private static Win32Exception StartupError()
    {
        var code = Marshal.GetLastWin32Error();
        return new Win32Exception(code, $"Windows 无法以 AppContainer 权限启动视频展台（错误 {code}）。");
    }

    internal static Win32Exception ProcessCreationError(int code) => code is 4551 or 1260 ? new PolicyBlocked(code)
        : new Win32Exception(code, "Windows 未能启动视频展台。请重新打开；若仍失败，请用教室端安装包修复。");

    internal static NamedPipeServerStream CreatePipe(string name, SecurityIdentifier? appSid = null)
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var user = identity.User ?? throw new InvalidOperationException("无法确认视频展台宿主的 Windows 用户。");
        var owner = identity.Owner ?? throw new InvalidOperationException("无法确认视频展台宿主的 Windows 令牌所有者。");
        // CurrentUserOnly checks the token's default owner, which can differ from the user SID.
        // The low-integrity client still has to pass both the user and the AppContainer SID checks.
        var sddl = $"O:{owner}D:P(A;;GA;;;{user})";
        if (appSid is not null) sddl += $"(A;;GRGW;;;{appSid})S:(ML;;NW;;;LW)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, out _)) throw StartupError();
        try
        {
            var security = new SecurityAttributes { Size = (uint)Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            const uint duplexOverlappedFirstInstance = 0x40080003, rejectRemoteClients = 0x00000008;
            var handle = CreateNamedPipe(@"\\.\pipe\" + name, duplexOverlappedFirstInstance, rejectRemoteClients,
                1, 65536, 65536, 0, ref security);
            if (handle.IsInvalid)
            {
                var error = StartupError();
                handle.Dispose();
                throw error;
            }
            try { return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { LocalFree(descriptor); }
    }

    private static string QuotePath(string path)
    {
        // Windows paths cannot contain quotes. Escape trailing backslashes for argv parsing.
        var trailing = path.Length - path.TrimEnd('\\').Length;
        return "\"" + path + new string('\\', trailing) + "\"";
    }

    private static string BuildEnvironment(string? browserFolder, string dataDirectory)
    {
        // Windows uses LOCALAPPDATA to locate the profile it created and redirects the child's data and temp paths there.
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            ["PATH"] = Environment.SystemDirectory,
            ["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        foreach (var name in new[] { "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "SystemDrive", "windir" })
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) variables.Add(name, value);
        }
        if (browserFolder is not null)
        {
            variables[ClassroomWebViewBrowser.FolderVariable] = browserFolder;
            variables[ClassroomWebViewBrowser.ProfileVariable] = Path.Combine(dataDirectory, "browser-profile");
        }
        return string.Join('\0', variables.Select(variable => variable.Key + "=" + variable.Value)) + "\0\0";
    }

    private sealed class AppContainer : IDisposable
    {
        private static readonly string[] CapabilityNames = ["webcam", "privateNetworkClientServer", "internetClient"];
        private readonly IntPtr[] _capabilitySids = new IntPtr[CapabilityNames.Length];
        private IntPtr _capabilities;
        internal IntPtr Sid { get; private set; }
        internal IntPtr SecurityCapabilities { get; private set; }

        internal AppContainer(string name)
        {
            try
            {
                var itemSize = Marshal.SizeOf<SidAndAttributes>();
                _capabilities = Marshal.AllocHGlobal(itemSize * _capabilitySids.Length);
                for (var i = 0; i < _capabilitySids.Length; i++)
                {
                    _capabilitySids[i] = GetCapabilitySid(CapabilityNames[i]);
                    Marshal.StructureToPtr(new SidAndAttributes { Sid = _capabilitySids[i], Attributes = 4 },
                        IntPtr.Add(_capabilities, i * itemSize), false); // SE_GROUP_ENABLED
                }
                var result = CreateAppContainerProfile(name, "ICeClass 视频展台", "ICeClass 视频展台",
                    _capabilities, (uint)_capabilitySids.Length, out var sid);
                const int alreadyExists = unchecked((int)0x800700B7);
                if (result == alreadyExists) result = DeriveAppContainerSidFromAppContainerName(name, out sid);
                if (result < 0 || sid == IntPtr.Zero)
                    throw new InvalidOperationException("无法准备视频展台的 Windows AppContainer。", Marshal.GetExceptionForHR(result));
                Sid = sid;
                SecurityCapabilities = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityCapabilities>());
                Marshal.StructureToPtr(new SecurityCapabilities
                {
                    AppContainerSid = Sid, Capabilities = _capabilities, CapabilityCount = (uint)_capabilitySids.Length
                }, SecurityCapabilities, false);
            }
            catch { Dispose(); throw; }
        }

        private static IntPtr GetCapabilitySid(string name)
        {
            if (!DeriveCapabilitySidsFromName(name, out var groups, out var groupCount, out var sids, out var sidCount))
                throw StartupError();
            try
            {
                if (sidCount != 1) throw new InvalidOperationException("Windows 未能提供视频展台所需的相机或网络能力。");
                return Marshal.ReadIntPtr(sids);
            }
            finally
            {
                for (var i = 0; i < groupCount; i++) LocalFree(Marshal.ReadIntPtr(groups, i * IntPtr.Size));
                if (sidCount != 1)
                    for (var i = 0; i < sidCount; i++) LocalFree(Marshal.ReadIntPtr(sids, i * IntPtr.Size));
                LocalFree(groups);
                LocalFree(sids);
            }
        }

        public void Dispose()
        {
            foreach (var sid in _capabilitySids) LocalFree(sid);
            Marshal.FreeHGlobal(SecurityCapabilities);
            Marshal.FreeHGlobal(_capabilities);
            if (Sid != IntPtr.Zero) FreeSid(Sid);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTime, PerJobUserTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public ushort ShowWindow, ReservedSize;
        public IntPtr ReservedBytes, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedStartupInfo
    {
        public StartupInfo Info;
        public IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Size;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities
    {
        public IntPtr AppContainerSid, Capabilities;
        public uint CapabilityCount, Reserved;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits limits, uint count);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr attributes, int count, uint flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr attributes, uint flags, nuint attribute, IntPtr value,
        nuint size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributes);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string directory,
        ref ExtendedStartupInfo startup, out ProcessInfo process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CreateAppContainerProfile(string name, string displayName, string description, IntPtr capabilities,
        uint capabilityCount, out IntPtr sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeleteAppContainerProfile(string name);

    [DllImport("kernelbase.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeriveCapabilitySidsFromName(string name, out IntPtr groupSids, out int groupCount, out IntPtr sids, out int sidCount);

    [DllImport("advapi32.dll")]
    private static extern IntPtr FreeSid(IntPtr sid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text, uint revision, out IntPtr descriptor, out uint size);

    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode, uint maximumInstances,
        uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SecurityAttributes security);
}
