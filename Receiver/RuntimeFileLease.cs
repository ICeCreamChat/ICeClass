using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ICeClass.Receiver;

// Shared by the fixed browser runtime and the approved classroom plugin.
internal class RuntimeFileLease : IDisposable
{
    private const uint ReadAttributes = 0x80, ListDirectory = 0x01, GenericRead = 0x80000000;
    private readonly List<IDisposable> _handles = [];
    internal string? FixedRuntimeFolder { get; set; }

    internal void LockDirectory(string path) => _handles.Add(Open(path, ListDirectory | ReadAttributes, FileShare.ReadWrite, directory: true));

    internal void LockFile(string path) => _handles.Add(OpenSingleFileHandle(path));

    internal FileStream OpenFile(string path)
    {
        var file = OpenSingleFile(path);
        _handles.Add(file);
        return file;
    }

    internal static FileStream OpenSingleFile(string path, bool useAsync = false)
    {
        var handle = OpenSingleFileHandle(path, useAsync);
        try
        {
            return new FileStream(handle, FileAccess.Read, 81920, useAsync);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static void AssertSingleLink(string path)
    {
        using var handle = Open(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, directory: false);
    }

    private static SafeFileHandle OpenSingleFileHandle(string path, bool useAsync = false) =>
        Open(path, GenericRead, FileShare.Read, directory: false, useAsync);

    internal static void AssertSingleLink(SafeFileHandle handle) => CheckHandle(handle, directory: false);

    private static void CheckHandle(SafeFileHandle handle, bool directory)
    {
        // FAT32 rejects FileAttributeTagInfo. Check attributes and link count on the same pinned handle.
        if (!GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
            ((info.Attributes & FileAttributes.Directory) != 0) != directory)
            throw new InvalidDataException("运行组件目录或文件无效。");
        if (!directory && info.Links != 1)
            throw new InvalidDataException("展台安装文件、运行组件或资料包含硬链接，无法安全授予访问权限。");
    }

    private static SafeFileHandle Open(string path, uint access, FileShare share, bool directory, bool useAsync = false)
    {
        const uint openExisting = 3, noTraverse = 0x00200000, openDirectory = 0x02000000, sequentialScan = 0x08000000, overlapped = 0x40000000;
        path = Path.GetFullPath(path);
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        var handle = CreateFile(path, access, share, IntPtr.Zero,
            openExisting, noTraverse | (directory ? openDirectory : access == GenericRead ? sequentialScan : 0) | (useAsync ? overlapped : 0), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            handle.Dispose();
            throw new IOException("无法安全打开运行组件文件。", error);
        }
        try { CheckHandle(handle, directory); return handle; }
        catch { handle.Dispose(); throw; }
    }

    public void Dispose()
    {
        for (var i = _handles.Count - 1; i >= 0; i--) _handles[i].Dispose();
        _handles.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileHandleInfo
    {
        public FileAttributes Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr securityAttributes,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileHandleInfo data);

    internal static IEnumerable<string> EnumerateFiles(string path, Action<string>? lockDirectory = null)
    {
        ReceiverPaths.AssertNoLinks(path);
        var directories = new Stack<string>();
        directories.Push(path);
        var count = 0;
        while (directories.TryPop(out var directory))
        {
            lockDirectory?.Invoke(directory);
            foreach (var child in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++count > 24000) throw new InvalidDataException("插件目录的文件数量无效。");
                var attributes = File.GetAttributes(child);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("插件文件包含链接，请先恢复原安装文件。");
                if ((attributes & FileAttributes.Directory) != 0) directories.Push(child);
                else yield return child;
            }
        }
    }
}
