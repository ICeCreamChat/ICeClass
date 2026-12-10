using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace ICeClass.Receiver;

internal sealed record AgentFileVersion(ulong FileIndex, uint Volume, long Length, long Modified, FileAttributes Attributes);

/// <summary>One observed local document, recycled by the existing STA adapter.</summary>
internal static class ClassroomAgentFiles
{
    internal static bool CanRecycle(string path, AgentFileVersion file) => (file.Attributes & (FileAttributes.ReadOnly | FileAttributes.System)) == 0
        && new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Fixed;

    internal static AgentFileVersion? Observe(string full)
    {
        // Open for metadata only. A single name cannot grant access to another
        // location through a hard link, and the ID survives renames of the file.
        const uint openExisting = 3, openReparsePoint = 0x00200000;
        using var handle = CreateFile(full, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) || info.Links != 1 || (info.IndexHigh == 0 && info.IndexLow == 0) ||
            (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) != 0) return null;
        return new(((ulong)info.IndexHigh << 32) | info.IndexLow, info.Volume,
            ((long)info.SizeHigh << 32) | info.SizeLow, ((long)info.WriteHigh << 32) | info.WriteLow, info.Attributes);
    }

    internal static JsonObject Recycle(JsonElement args, IReadOnlyList<AgentApplication> applications, CancellationToken token)
    {
        var path = ClassroomAgentService.Text(args, "path", 32767);
        var expected = args.GetProperty("observed").Deserialize<AgentFileVersion>();
        void CheckFile()
        {
            token.ThrowIfCancellationRequested();
            if (!ClassroomAgentPolicy.SafeLocalPath(path, false, out var full) || Observe(full) is not { } current ||
                current != expected || !CanRecycle(full, current))
                throw new InvalidOperationException("文件已变化或不能回收，请重新查找；尚未删除。");
        }
        CheckFile();
        // Only an exact saved document may be closed. Unsaved work and other
        // documents in the same editor stay open.
        try { using var available = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (IOException)
        {
            CheckFile();
            if (!ClassroomAgentDocuments.CloseSavedFile(path, applications, token))
                throw new InvalidOperationException("文件正在使用，无法核实并安全关闭这份文稿；尚未删除。");
            try { using var available = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); }
            catch (IOException) { throw new InvalidOperationException("文件仍被其他程序占用，尚未删除。"); }
        }
        token.ThrowIfCancellationRequested();
        IFileOperation? operation = null;
        IShellItem? item = null;
        try
        {
            operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new("3AD05575-8857-4850-9277-11B85BDB8E09"), true)!)!;
            // RECYCLEONDELETE explicitly requests the recycle bin; no permanent
            // deletion fallback. EARLYFAILURE turns shell errors into a failure.
            const uint recycleOnDelete = 0x00080000, earlyFailure = 0x00100000, addUndoRecord = 0x20000000;
            const uint noConnectedElements = 0x2000, noErrorUi = 0x0400, noConfirmation = 0x0010, silent = 0x0004;
            const uint flags = recycleOnDelete | earlyFailure | addUndoRecord | noConnectedElements | noErrorUi | noConfirmation | silent;
            Marshal.ThrowExceptionForHR(operation.SetOperationFlags(flags));
            var iid = typeof(IShellItem).GUID;
            CheckFile();
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item));
            Marshal.ThrowExceptionForHR(operation.DeleteItem(item, IntPtr.Zero));
            // The shell queues the path before acting on it. Verify the same
            // file and its ancestors again immediately before that action.
            CheckFile();
            Marshal.ThrowExceptionForHR(operation.PerformOperations());
            Marshal.ThrowExceptionForHR(operation.GetAnyOperationsAborted(out var aborted));
            if (aborted || File.Exists(path)) throw new InvalidOperationException("文件尚未移入回收站，请重新查看文件状态。");
            return new() { ["verified"] = true, ["recycled"] = true, ["fileName"] = Path.GetFileName(path), ["detail"] = "已将指定文件移到回收站，可从回收站恢复。" };
        }
        catch (COMException)
        {
            throw new InvalidOperationException("Windows 未能将文件移到回收站，请检查文稿占用、文件权限和回收站状态；未尝试永久删除。");
        }
        finally
        {
            if (item is not null) Marshal.FinalReleaseComObject(item);
            if (operation is not null) Marshal.FinalReleaseComObject(operation);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileHandleInfo
    {
        public FileAttributes Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare sharing, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileHandleInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr binding, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IntPtr sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        [PreserveSig] int SetProgressDialog(IntPtr dialog);
        [PreserveSig] int SetProperties(IntPtr properties);
        [PreserveSig] int SetOwnerWindow(IntPtr owner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem item);
        [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
        [PreserveSig] int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        [PreserveSig] int RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        [PreserveSig] int MoveItems(IntPtr items, IShellItem destination);
        [PreserveSig] int CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        [PreserveSig] int CopyItems(IntPtr items, IShellItem destination);
        [PreserveSig] int DeleteItem(IShellItem item, IntPtr sink);
        [PreserveSig] int DeleteItems(IntPtr items);
        [PreserveSig] int NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, IntPtr sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
