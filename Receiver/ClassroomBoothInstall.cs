using System.Runtime.InteropServices;

namespace ICeClass.Receiver;

internal static class ClassroomBoothInstall
{
    internal static bool TryRun(string[] args)
    {
        if (args is not ["--install-classroom-booth", ..]) return false;
        try
        {
            if (args is not [_, "prepare" or "commit" or "rollback", var installation, var id, "profile" or "preview"])
                throw new ArgumentException("展台安装参数无效。");
            var bindingFile = Path.Combine(ReceiverConfig.InstallationProfileDirectory(installation), "config.json");
            var preview = ReceiverConfig.TryRead(bindingFile, out var binding) && ReceiverConfig.IsPreview(binding);
            if (preview != (args[4] == "preview")) throw new InvalidOperationException(preview
                ? "本机预览绑定必须使用预览安装范围。"
                : "预览安装需要安装目录内有效的本机绑定文件。");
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
