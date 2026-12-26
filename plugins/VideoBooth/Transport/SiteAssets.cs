using System.Collections.Concurrent;

namespace ICeClass.VideoBooth.Transport;

public static class SiteAssets
{
    // Explicit asset list: HTTP requests never resolve filesystem paths.
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "desktop.html", "desktop.js", "styles.css", "shared.js", "managed-review.js", "orientation.js",
        "answer-detail.js", "answer-tools.js", "phone-tools.css",
        "booth-media.js", "process-recorder.js", "lesson-audio.js", "lesson-audio-worklet.js",
        "phone.html", "phone.js", "phone-camera.js", "banban-portrait.webp", "public-peer.js", "fflate.js", "setup.html", "setup.js", "connect.html", "connect.js",
        "portal.html", "portal.js", "preparation-phone.html", "preparation-phone.js", "preparation-client.js",
        "preparation-loader.js", "preparation-progress.js", "phone-preparation-return.html",
        "phone-preparation-return.js", "phone-preparation-relay.js", "app-icon.png", "control-focus.css"
    };
    private static readonly ConcurrentDictionary<string, byte[]?> assets = new(StringComparer.Ordinal);

    internal static byte[]? Read(string file) => Allowed.Contains(file) ? assets.GetOrAdd(file, Load) : null;

    private static byte[]? Load(string file)
    {
        var resource = "ICeClass.VideoBooth.Site." + file;
#if ICECLASS_RECEIVER
        if (file == "banban-portrait.webp") resource = "ICeClass.Island.banban.portrait.webp";
#endif
        using var stream = typeof(SiteAssets).Assembly.GetManifestResourceStream(resource);
        if (stream is null) return null;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
    public static string ContentType(string file) => Path.GetExtension(file) switch
    {
        ".css" => "text/css; charset=utf-8", ".js" => "text/javascript; charset=utf-8",
        ".png" => "image/png", ".webp" => "image/webp", _ => "text/html; charset=utf-8"
    };
}
