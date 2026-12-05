using System.Runtime.InteropServices;

namespace ICeClass.Receiver;

internal static class ClassroomBoothInstall
{
    internal static bool TryRun(string[] args)
    {
        if (args is not ["--install-classroom-booth", "prepare" or "commit" or "rollback", var installation, var id, "profile" or "preview"])
            return false;
        try
        {
            var preview = ReceiverConfig.TryRead(Path.Combine(installation, "config.json"), out var binding) && ReceiverConfig.IsPreview(binding);
            if (args[4] == "preview" && !preview) throw new InvalidOperationException("预览安装需要安装目录内有效的本机绑定文件。");
            var root = ClassroomPluginPackage.ProfileRoot(installation, preview);
            var package = new ClassroomPluginPackage(root, RuntimeInformation.OSArchitecture == Architecture.X86 ? "win-x86" : "win-x64",
                ClassroomPluginTrust.ReadEmbedded(), Path.Combine(installation, ClassroomPluginPackage.BundledArchivePath));
            var transaction = Guid.ParseExact(id, "N");
            if (args[1] == "prepare") package.PrepareBundledInstallAsync(transaction, CancellationToken.None).GetAwaiter().GetResult();
            else package.FinishBundledInstall(transaction, rollback: args[1] == "rollback");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 1;
        }
        return true;
    }
}
