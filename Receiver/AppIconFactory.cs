using System.Reflection;

namespace ICeClass.Receiver;

internal static class AppIconFactory
{
    public static Stream CreateStream() => Open("ICeClass.Branding.app.ico");
#if ICECLASS_RECEIVER
    public static Stream CreateBitmapStream() => Open("ICeClass.Local/assets/classroom-icon.webp");
#else
    public static Stream CreateBitmapStream() => Open("ICeClass.Branding.app-icon.png");
#endif
    private static Stream Open(string resourceName) => Assembly.GetExecutingAssembly()
        .GetManifestResourceStream(resourceName)
        ?? throw new InvalidOperationException("应用图标资源缺失。");
}
