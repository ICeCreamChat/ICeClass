namespace ICeClass.Receiver;

internal static class ReceiverPaths
{
    internal static string DataRoot => Environment.GetEnvironmentVariable("ICECLASS_ACCEPTANCE_PROFILE") == "1"
        ? Path.Combine(AppContext.BaseDirectory, "AcceptanceProfile")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ICeClass");
    internal static string ReceiverDirectory => Path.Combine(DataRoot, "Receiver");
    internal static string BoothData => Path.Combine(ReceiverDirectory, "VideoBooth", "data");
    internal static string PluginDirectory(string installation, bool preview = false) =>
        Path.Combine(preview ? installation : ReceiverDirectory, "Plugins");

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
