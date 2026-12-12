namespace ICeClass.Receiver;

internal static class ReceiverPaths
{
    internal const string PortableEnvironmentVariable = "ICECLASS_PORTABLE_ROOT";
    internal const string PortableOnlyMarker = "portable-only.txt";
    internal static string? PortableRoot { get; private set; }
    internal static string DataRoot => PortableRoot ?? (Environment.GetEnvironmentVariable("ICECLASS_ACCEPTANCE_PROFILE") == "1"
        ? Path.Combine(AppContext.BaseDirectory, "AcceptanceProfile")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ICeClass"));
    internal static string ReceiverDirectory => Path.Combine(DataRoot, "Receiver");
    internal static string BoothData => Path.Combine(ReceiverDirectory, "VideoBooth", "data");
    internal static string PluginDirectory(string installation, bool preview = false) =>
        Path.Combine(preview ? installation : ReceiverDirectory, "Plugins");

    internal static void InitializePortable(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("便携运行区需要绝对路径。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
        var name = Path.GetFileName(root);
        const string prefix = "ICeClass-USB-";
        if (!string.Equals(Path.GetDirectoryName(root), parent, StringComparison.OrdinalIgnoreCase) ||
            !name.StartsWith(prefix, StringComparison.Ordinal) || name.Length is < 20 or > 45 ||
            !name[prefix.Length..].All(char.IsAsciiHexDigit) || !Directory.Exists(root))
            throw new ArgumentException("便携运行区不在当前用户的 ICeClass USB 临时目录，请从 U 盘启动。");
        AssertNoLinks(root);
        if (!string.Equals(new DriveInfo(Path.GetPathRoot(root)!).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("便携运行区需要本机 NTFS 磁盘。");
        PortableRoot = root;
        Environment.SetEnvironmentVariable(PortableEnvironmentVariable, root);
    }

    internal static void AssertNoLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("目录不能包含符号链接或目录联接。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
