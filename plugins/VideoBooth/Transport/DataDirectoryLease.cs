namespace ICeClass.VideoBooth.Transport;

/// <summary>Held for the entire process lifetime, before either mode reads or writes data.</summary>
public sealed class DataDirectoryLease : IDisposable
{
    private readonly FileStream handle;
    private DataDirectoryLease(FileStream handle) => this.handle = handle;

    public static DataDirectoryLease Acquire(string directory)
    {
        // Both the desktop preview and the AppContainer use the same file sharing rules.
        var path = Path.Combine(Directory.CreateDirectory(directory).FullName, ".booth.lock");
        try
        {
            return new DataDirectoryLease(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException error) when ((error.HResult & 0xFFFF) == 32) // ERROR_SHARING_VIOLATION
        {
            throw new IOException("此资料目录已有展台运行，请先手动关闭原展台。", error);
        }
    }
    public void Dispose() => handle.Dispose();
}
