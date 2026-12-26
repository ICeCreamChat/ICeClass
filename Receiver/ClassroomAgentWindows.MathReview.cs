using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace ICeClass.Receiver;

internal sealed partial class ClassroomAgentWindows
{
    private const string MathTargetPrefix = "math-";
    private static readonly int[] MathCaptureEdges = [1920, 1600, 1440, 1280, 1024, 768];
    private ReceiverConfig? _mathBinding;
    private Guid _mathConsentRevision;

    internal static bool IsMathPresentationApplication(AgentApplication app) =>
        app.Kind == "powerpoint" || app.Kind.StartsWith("wps-", StringComparison.Ordinal);

    internal Task<JsonObject> MathWindowsAsync(IReadOnlyList<AgentApplication> apps, string consentBinding, Guid consentRevision,
        CancellationToken token) => Apartment(() =>
    {
        var (binding, policy) = ReadMathAuthorization();
        if (policy.ConsentBinding != consentBinding || policy.ConsentRevision != consentRevision)
            throw new InvalidOperationException("教室绑定或本机授权已变化，请重新开始点评。");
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

    internal Task<JsonObject> MathCaptureAsync(string id, IReadOnlyList<AgentApplication> apps, CancellationToken token, Action? onAuthorized = null) => Apartment(() =>
    {
        var target = ValidateMathTarget(id, apps);
        var bounds = WindowBounds(target);
        var width = bounds.right - bounds.left;
        var height = bounds.bottom - bounds.top;
        void RequireSameWindowSize(Target latest)
        {
            var latestBounds = WindowBounds(latest);
            if (latestBounds.right - latestBounds.left != width || latestBounds.bottom - latestBounds.top != height)
                throw new InvalidOperationException("取图时放映窗口发生变化，请继续展示后重新点评。");
        }

        var page = WithWindowPixels(target, width, height, token, bits => EncodeMathPage(bits, width, height, token), () =>
        {
            RequireObservedMathAuthorization();
            if (MathWindowIdentity(target).Id != id)
                throw new InvalidOperationException("所选窗口已变化，请重新选择放映窗口。");
            RequireSameWindowSize(target);
            token.ThrowIfCancellationRequested();
            onAuthorized?.Invoke();
        });
        RequireSameWindowSize(ValidateMathTarget(id, apps));
        token.ThrowIfCancellationRequested();
        // This branch never creates or replaces the general computer-control screenshot credential.
        return page;
    }, token, ApartmentState.STA);

    private static JsonObject EncodeMathPage(nint bits, int width, int height, CancellationToken token)
    {
        var capturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Only a successful capture with uniform pixels can return this marker.
        // Adapter errors (including authorization changes) stay on the error path.
        if (EncodeMathPng(bits, width, height, token) is not { } page) return new JsonObject { ["unreadable"] = true };
        using var png = page.Png;
        return new JsonObject { ["dataUrl"] = ClassroomMathImage.DataUrlPrefix + Convert.ToBase64String(png.AsSpan()),
            ["width"] = page.Width, ["height"] = page.Height, ["capturedAt"] = capturedAt };
    }

    private static (SKData Png, int Width, int Height)? EncodeMathPng(nint bits, int width, int height, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var source = new SKBitmap();
        var format = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        if (!source.InstallPixels(format, bits, checked(width * 4)))
            throw new InvalidOperationException("无法读取窗口截图缓冲区。");
        var pixels = MemoryMarshal.Cast<byte, uint>(source.GetPixelSpan());
        var first = pixels[0] & 0x00ff_ffff;
        var hasContent = false;
        for (var i = 1; i < pixels.Length; i++)
        {
            if ((pixels[i] & 0x00ff_ffff) == first) continue;
            hasContent = true;
            break;
        }
        if (!hasContent) return null;

        var longEdge = Math.Max(width, height);
        var previousEdge = 0;
        foreach (var limit in MathCaptureEdges)
        {
            token.ThrowIfCancellationRequested();
            var edge = Math.Min(limit, longEdge);
            if (edge == previousEdge) continue;
            previousEdge = edge;
            var scale = (double)edge / longEdge;
            var size = new SKImageInfo(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)),
                format.ColorType, format.AlphaType);
            using var resized = edge == longEdge ? null :
                source.Resize(size, SKFilterQuality.Medium) ?? throw new InvalidOperationException("无法缩小窗口画面。");
            var png = (resized ?? source).Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidOperationException("无法编码窗口画面。");
            if (png.Size <= ClassroomMathImage.MaxPngBytes && !token.IsCancellationRequested)
                return (png, size.Width, size.Height);
            png.Dispose();
            token.ThrowIfCancellationRequested();
        }
        throw new InvalidOperationException("题目画面过大，请缩小放映窗口或简化页面后重试。");
    }

    private static (ReceiverConfig Binding, ClassroomAgentPolicy Policy) ReadMathAuthorization()
    {
        if (!ReceiverConfig.TryLoad(out var binding))
            throw new InvalidOperationException("教室绑定已变化，请重新开始点评。");
        var policy = ClassroomAgentPolicy.LoadForMathReview(ClassroomAgentPolicy.Root, binding);
        policy.RequireWindowSharing(binding);
        return (binding, policy);
    }

    private ClassroomAgentPolicy RequireObservedMathAuthorization()
    {
        var (binding, policy) = ReadMathAuthorization();
        if (_mathBinding is null || !ClassroomMathReview.SameBinding(_mathBinding, binding) || _mathConsentRevision != policy.ConsentRevision)
            throw new InvalidOperationException("教室绑定或本机授权已变化，请重新开始点评。");
        return policy;
    }

    private Target ValidateMathTarget(string id, IReadOnlyList<AgentApplication> apps)
    {
        var policy = RequireObservedMathAuthorization();
        var target = ValidateTarget(id, apps);
        // The observation already resolved the approved applications. Revalidate only the selected executable.
        if (!policy.Applications.Any(path => ClassroomAgentPolicy.SafeLocalPath(path, false, out var full) &&
                ClassroomAgentPolicy.SameApplicationPath(full, target.Path) && ClassroomAgentPolicy.CanAuthorizeApplication(full)) ||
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
