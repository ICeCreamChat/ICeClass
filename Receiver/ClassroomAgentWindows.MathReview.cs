using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ICeClass.Receiver;

internal sealed partial class ClassroomAgentWindows
{
    private const string MathTargetPrefix = "math-";
    private ReceiverConfig? _mathBinding;
    private Guid _mathConsentRevision;

    internal static bool IsMathPresentationApplication(AgentApplication app) =>
        app.Kind == "powerpoint" || app.Kind.StartsWith("wps-", StringComparison.Ordinal);

    internal Task<JsonObject> MathWindowsAsync(IReadOnlyList<AgentApplication> apps, CancellationToken token) => Apartment(() =>
    {
        var (binding, policy) = ReadMathAuthorization();
        var approved = policy.AuthorizedApplications().Where(app => IsMathPresentationApplication(app) && apps.Contains(app)).ToArray();
        var observation = Inspect(approved, token);
        var candidates = new JsonArray();
        foreach (var window in observation["windows"]!.AsArray())
        {
            token.ThrowIfCancellationRequested();
            if (window?["kind"]?.GetValue<string>() is not ("wps-presentation" or "powerpoint") ||
                window["presentationMode"]?.GetValue<string>() != "slideshow") continue;
            try
            {
                var target = ValidateTarget(window["id"]!.GetValue<string>(), approved);
                var (id, title) = MathWindowIdentity(target);
                lock (_gate) _targets[id] = target;
                candidates.Add(new JsonObject { ["id"] = id, ["title"] = string.IsNullOrWhiteSpace(title) ? window["title"]!.GetValue<string>() : title });
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or Win32Exception) { }
        }
        _mathBinding = binding;
        _mathConsentRevision = policy.ConsentRevision;
        return new JsonObject { ["windows"] = candidates };
    }, token, ApartmentState.STA);

    internal Task<JsonObject> MathCaptureAsync(string id, IReadOnlyList<AgentApplication> apps, CancellationToken token) => Apartment(() =>
    {
        var target = ValidateMathTarget(id, apps);
        var bounds = WindowBounds(target);
        var width = bounds.right - bounds.left; var height = bounds.bottom - bounds.top;
        void RecheckWindow()
        {
            var latest = ValidateMathTarget(id, apps);
            var latestBounds = WindowBounds(latest);
            if (latestBounds.right - latestBounds.left != width || latestBounds.bottom - latestBounds.top != height)
                throw new InvalidOperationException("取图时放映窗口发生变化，请继续展示后重新点评。");
        }
        var pixels = ReadWindowPixels(target, width, height, token, RecheckWindow);
        // Record when the window pixels were read, before PNG encoding.
        var capturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        RecheckWindow();
        var changed = false;
        for (var offset = 0; offset + 2 < pixels.Length; offset += 64)
            if (pixels[offset] != pixels[0] || pixels[offset + 1] != pixels[1] || pixels[offset + 2] != pixels[2]) { changed = true; break; }
        if (!changed) throw new InvalidOperationException("放映窗口未返回可读的题目画面，请检查放映后重试。");
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4); source.Freeze();
        var scale = Math.Min(1d, 1920d / Math.Max(width, height));
        BitmapSource image = scale == 1 ? source : new TransformedBitmap(source, new ScaleTransform(scale, scale));
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var memory = new MemoryStream(); encoder.Save(memory);
        if (memory.Length > 2 * 1024 * 1024) throw new InvalidOperationException("题目画面过大，请缩小放映窗口或简化页面后重试。");
        token.ThrowIfCancellationRequested();
        // This branch never creates or replaces the general computer-control screenshot credential.
        return new JsonObject { ["dataUrl"] = "data:image/png;base64," + Convert.ToBase64String(memory.ToArray()),
            ["width"] = image.PixelWidth, ["height"] = image.PixelHeight, ["capturedAt"] = capturedAt };
    }, token, ApartmentState.STA);

    private static (ReceiverConfig Binding, ClassroomAgentPolicy Policy) ReadMathAuthorization()
    {
        if (!ReceiverConfig.TryLoad(out var binding))
            throw new InvalidOperationException("教室绑定已变化，请重新开始点评。");
        var policy = ClassroomAgentPolicy.Load();
        policy.RequireWindowSharing(binding);
        return (binding, policy);
    }

    private Target ValidateMathTarget(string id, IReadOnlyList<AgentApplication> apps)
    {
        var (binding, policy) = ReadMathAuthorization();
        if (_mathBinding is null || !ClassroomMathReview.SameBinding(_mathBinding, binding) || _mathConsentRevision != policy.ConsentRevision)
            throw new InvalidOperationException("教室绑定或本机授权已变化，请重新开始点评。");
        var target = ValidateTarget(id, apps);
        if (!policy.AuthorizedApplications().Any(app => IsMathPresentationApplication(app) && app.MatchesPath(target.Path)) ||
            MathWindowIdentity(target).Id != id)
            throw new InvalidOperationException("所选窗口或应用许可已变化，请重新选择放映窗口。");
        return target;
    }

    private static (string Id, string Title) MathWindowIdentity(Target target)
    {
        VisualAllowed(target);
        var thread = GetWindowThreadProcessId(target.Handle, out var pid);
        var windowClass = new StringBuilder(256);
        var caption = new StringBuilder(4096);
        if (thread == 0 || pid != target.Pid || GetClassName(target.Handle, windowClass, windowClass.Capacity) == 0 ||
            GetWindowText(target.Handle, caption, caption.Capacity) == caption.Capacity - 1 ||
            GetWindowThreadProcessId(target.Handle, out pid) != thread || pid != target.Pid)
            throw new InvalidOperationException("无法核对所选窗口，请重新选择放映窗口。");
        var name = windowClass.ToString();
        var title = caption.ToString();
        if (!IsMathSlideShow(ClassroomAgentPolicy.Kind(target.Path), name, title))
            throw new InvalidOperationException("请先开始放映，再点评当前题目。");
        if (!GetWindowDisplayAffinity(target.Handle, out var affinity) || affinity != 0)
            throw new InvalidOperationException("所选窗口的画面无法共享，请选择可共享的放映窗口。");
        // Hash the full caption and exact path so a replacement cannot inherit the selection.
        var id = MathTargetPrefix + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            handle = target.Handle.ToInt64(), target.Pid, target.Started, target.Path, thread,
            windowClass = name, title
        })));
        return (id, title);
    }

    private static bool IsMathSlideShow(string kind, string windowClass, string title)
    {
        var showWindowClass = windowClass.Equals("screenClass", StringComparison.OrdinalIgnoreCase);
        // PowerPoint editors may contain slideshow words in the file name.
        if (kind == "powerpoint") return showWindowClass;
        if (WindowKind(kind, title) is "wps-writer" or "wps-sheet") return false;
        if (showWindowClass) return true;
        if (title.EndsWith("WPS 演示", StringComparison.OrdinalIgnoreCase) || title.EndsWith("WPS Presentation", StringComparison.OrdinalIgnoreCase) ||
            title.EndsWith("WPS Office", StringComparison.OrdinalIgnoreCase)) return false;
        return title.StartsWith("WPS Presentation Slide Show", StringComparison.OrdinalIgnoreCase) ||
            title.StartsWith("WPS 幻灯片放映", StringComparison.Ordinal) || title.StartsWith("WPS 演示放映", StringComparison.Ordinal) ||
            title.StartsWith("幻灯片放映", StringComparison.Ordinal) || title.StartsWith("Slide Show", StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(nint handle, out uint affinity);
}
