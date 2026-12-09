using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;
using static ICeClass.Receiver.WindowsUiAutomation;

namespace ICeClass.Receiver;

internal sealed partial class ClassroomAgentWindows
{
    private sealed record VisualFrame(string WindowId, int NativeWidth, int NativeHeight, int Width, int Height, DateTime Seen);
    private readonly Dictionary<string, VisualFrame> _frames = new();
    private sealed record VisualFocus(string WindowId, int[] RuntimeId, DateTime Seen);
    private VisualFocus? _visualFocus;
    private static readonly HashSet<string> VisualActions = new(StringComparer.Ordinal)
        { "click_window", "drag_window", "scroll_window", "type_window_text", "press_window_key" };
    internal static bool IsVisualInput(string action) => VisualActions.Contains(action);
    private const int MaximumImageBytes = 512 * 1024;

    internal JsonObject DescribeCaptureTarget(JsonElement args, IReadOnlyList<AgentApplication> apps)
    {
        var id = ClassroomAgentService.Text(args, "targetId", 100);
        var target = id.StartsWith(MathTargetPrefix, StringComparison.Ordinal) ? ValidateMathTarget(id, apps) : ValidateTarget(id, apps);
        VisualAllowed(target);
        var app = apps.First(a => a.MatchesPath(target.Path));
        return new() { ["label"] = string.IsNullOrWhiteSpace(target.Title) ? app.Name + " · 弹出窗口" : app.Name + " · " + target.Title };
    }

    private static void VisualAllowed(Target target)
    {
        if (ClassroomAgentPolicy.RestrictedApplication(Path.GetFileNameWithoutExtension(target.Path)))
            throw new InvalidOperationException("此窗口不支持班班视觉操作。");
        if (IsIconic(target.Handle) || !IsWindowVisible(target.Handle) || !IsWindowEnabled(target.Handle))
            throw new InvalidOperationException("窗口已最小化、不可见或被弹窗阻止，请重新查看并选择当前窗口。");
    }

    private static RECT WindowBounds(Target target)
    {
        if (!GetWindowRect(target.Handle, out var rect) || rect.right <= rect.left || rect.bottom <= rect.top ||
            rect.right - rect.left > 8192 || rect.bottom - rect.top > 8192 ||
            (long)(rect.right - rect.left) * (rect.bottom - rect.top) > 16_000_000)
            throw new InvalidOperationException("无法读取有效的窗口尺寸。");
        return rect;
    }

    private JsonObject CaptureWindow(WindowsUiAutomation automation, string id, Target target, IReadOnlyList<AgentApplication> apps, CancellationToken token)
    {
        VisualAllowed(target);
        var bounds = WindowBounds(target);
        var nativeWidth = bounds.right - bounds.left;
        var nativeHeight = bounds.bottom - bounds.top;
        var pixels = ReadWindowPixels(target, nativeWidth, nativeHeight, token);
        token.ThrowIfCancellationRequested();
        // PrintWindow draws only this HWND; it never captures the desktop or
        // an unrelated window covering it. Reject empty GPU-only captures.
        var changed = false;
        for (var offset = 4; offset < pixels.Length; offset += 4096)
            if (pixels[offset] != pixels[0] || pixels[offset + 1] != pixels[1] || pixels[offset + 2] != pixels[2]) { changed = true; break; }
        if (!changed) throw new InvalidOperationException("此窗口未返回可识别的画面，未发送空白截图，请使用应用公开的控件或文稿接口。");
        byte[] encoded = [];
        var width = 0; var height = 0;
        foreach (var edge in new[] { 1280, 960, 768 })
        {
            token.ThrowIfCancellationRequested();
            encoded = EncodeWindowPng(pixels, nativeWidth, nativeHeight, edge, out width, out height);
            if (encoded.Length <= MaximumImageBytes) break;
        }
        if (encoded.Length > MaximumImageBytes) throw new InvalidOperationException("窗口画面过于复杂，请缩小目标窗口后再试。");
        var latest = ReadTarget(target.Handle);
        var finalBounds = WindowBounds(latest);
        if (WindowIdentity(latest) != id || latest.Path != target.Path || finalBounds.right - finalBounds.left != nativeWidth || finalBounds.bottom - finalBounds.top != nativeHeight)
            throw new InvalidOperationException("截图时窗口已变化，请重新查看窗口。");
        var frameId = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            _frames.Clear();
            _frames[frameId] = new(id, nativeWidth, nativeHeight, width, height, DateTime.UtcNow);
        }
        var result = Inspect(apps, token);
        result["targetId"] = id;
        result["screenshot"] = new JsonObject { ["id"] = frameId, ["targetId"] = id, ["width"] = width, ["height"] = height,
            ["dataUrl"] = "data:image/png;base64," + Convert.ToBase64String(encoded) };
        result["verified"] = true;
        result["textInputReady"] = _visualFocus is { } focus && focus.WindowId == id &&
            (DateTime.UtcNow - focus.Seen).TotalSeconds < 60 &&
            PublicFocusedRuntimeId(automation) is { } runtimeId && runtimeId.AsSpan().SequenceEqual(focus.RuntimeId);
        result["detail"] = "已读取所选窗口的当前画面。";
        var activePopup = result["windows"]!.AsArray().FirstOrDefault(w => w?["foreground"]?.GetValue<bool>() == true &&
            w["isPopup"]?.GetValue<bool>() == true && w["id"]?.GetValue<string>() != id);
        if (activePopup is not null)
        {
            Target? popup;
            lock (_gate) _targets.TryGetValue(activePopup["id"]!.GetValue<string>(), out popup);
            if (popup is not null && popup.Pid == target.Pid && popup.Path == target.Path)
            {
                result["activePopupId"] = activePopup["id"]!.DeepClone();
                result["detail"] = "已读取主窗口；当前应用另有独立弹出窗口，请用 activePopupId 查看并操作该浮层。主窗口截图不包含浮层。";
            }
        }
        return result;
    }

    private static byte[] EncodeWindowPng(byte[] pixels, int nativeWidth, int nativeHeight, int edge, out int width, out int height)
    {
        var scale = Math.Min(1d, (double)edge / Math.Max(nativeWidth, nativeHeight));
        width = Math.Max(1, (int)Math.Round(nativeWidth * scale));
        height = Math.Max(1, (int)Math.Round(nativeHeight * scale));
        // The worker does not initialize Avalonia. Use its existing SkiaSharp
        // dependency directly with the opaque BGRX buffer from PrintWindow.
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            using var source = new SKBitmap();
            var format = new SKImageInfo(nativeWidth, nativeHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
            if (!source.InstallPixels(format, pinned.AddrOfPinnedObject(), nativeWidth * 4))
                throw new InvalidOperationException("无法读取窗口截图缓冲区。");
            var size = new SKImageInfo(width, height, format.ColorType, format.AlphaType);
            using var resized = scale == 1 ? null :
                source.Resize(size, SKFilterQuality.Medium) ?? throw new InvalidOperationException("无法缩小窗口画面。");
            using var png = (resized ?? source).Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidOperationException("无法编码窗口画面。");
            return png.ToArray();
        }
        finally { pinned.Free(); }
    }

    private static byte[] ReadWindowPixels(Target target, int width, int height, CancellationToken token) =>
        WithWindowPixels(target, width, height, token, bits =>
        {
            var pixels = new byte[checked(width * height * 4)];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return pixels;
        });

    // The callback borrows the DIB pixels only until this method returns.
    private static T WithWindowPixels<T>(Target target, int width, int height, CancellationToken token, Func<nint, T> read, Action? beforeRead = null)
    {
        nint dc = 0, bitmap = 0, previous = 0;
        try
        {
            dc = CreateCompatibleDC(0);
            if (dc == 0) throw new InvalidOperationException("无法创建窗口截图资源。");
            var info = new BITMAPINFO { size = 40, width = width, height = -height, planes = 1, bitCount = 32 };
            bitmap = CreateDIBSection(dc, ref info, 0, out var bits, 0, 0);
            if (bitmap == 0 || bits == 0) throw new InvalidOperationException("无法创建窗口截图缓冲区。");
            previous = SelectObject(dc, bitmap);
            if (previous == 0 || previous == -1) throw new InvalidOperationException("无法选中窗口截图缓冲区。");
            beforeRead?.Invoke();
            token.ThrowIfCancellationRequested();
            if (!PrintWindow(target.Handle, dc, 2) || !GdiFlush())
                throw new InvalidOperationException("应用未提供窗口截图，请重新查看窗口。");
            token.ThrowIfCancellationRequested();
            return read(bits);
        }
        finally
        {
            if (previous != 0 && previous != -1) SelectObject(dc, previous);
            if (dc != 0) DeleteDC(dc);
            if (bitmap != 0) DeleteObject(bitmap);
        }
    }

    private JsonObject VisualInput(WindowsUiAutomation automation, string action, string id, Target target, JsonElement args,
        IReadOnlyList<AgentApplication> apps, CancellationToken token)
    {
        VisualAllowed(target);
        var frameId = ClassroomAgentService.Text(args, "screenshotId", 100);
        VisualFrame? frame;
        lock (_gate) _frames.TryGetValue(frameId, out frame);
        if (frame is null || frame.WindowId != id || (DateTime.UtcNow - frame.Seen).TotalSeconds >= 60)
            throw new InvalidOperationException("截图已过期或已经使用，请重新查看该窗口。");
        var rect = WindowBounds(target);
        if (rect.right - rect.left != frame.NativeWidth || rect.bottom - rect.top != frame.NativeHeight)
            throw new InvalidOperationException("窗口尺寸已变化，请重新截图后再操作。");
        POINT Point(string xKey, string yKey)
        {
            if (!args.TryGetProperty(xKey, out var xValue) || !xValue.TryGetInt32(out var x) || x < 0 || x >= frame.Width ||
                !args.TryGetProperty(yKey, out var yValue) || !yValue.TryGetInt32(out var y) || y < 0 || y >= frame.Height)
                throw new InvalidOperationException("坐标超出所选窗口截图。");
            return new() { x = rect.left + (int)Math.Round((x + .5) * frame.NativeWidth / frame.Width),
                y = rect.top + (int)Math.Round((y + .5) * frame.NativeHeight / frame.Height) };
        }
        var point = action is "press_window_key" or "type_window_text" ? default : Point("x", "y");
        var destination = action == "drag_window" ? Point("toX", "toY") : default;
        var key = action == "press_window_key" ? VisualKeys(ClassroomAgentService.Text(args, "key", 20)) : [];
        var text = action == "type_window_text" ? ClassroomAgentService.Text(args, "text", 2000) : "";
        var button = action == "click_window" ? ClassroomAgentService.Text(args, "button", 10, false) : "left";
        if (button.Length == 0) button = "left";
        if (button is not ("left" or "right")) throw new InvalidOperationException("仅支持左键和右键。");
        var count = args.TryGetProperty("clickCount", out var clicks) ? clicks.GetInt32() : 1;
        if (count is < 1 or > 2) throw new InvalidOperationException("仅支持单击或双击。");
        var amount = action == "scroll_window" ? args.GetProperty("amount").GetInt32() : 0;
        if (action == "scroll_window" && (amount == 0 || amount is < -1200 or > 1200)) throw new InvalidOperationException("滚动量超出范围。");
        Focus(target);
        token.ThrowIfCancellationRequested();
        if (action is not ("press_window_key" or "type_window_text")) EnsurePoint(automation, target, point);
        if (action == "drag_window") EnsurePoint(automation, target, destination);
        // Consume before the first input. Partial input, cancellation or a
        // failed acknowledgement can never authorize a second attempt.
        lock (_gate) _frames.Clear();
        if (action == "press_window_key")
        {
            EnsureNotPrivate(automation); Keys(target, key, token);
        }
        else if (action == "scroll_window")
        {
            MoveCursor(automation, target, point, token); Mouse(0x0800, unchecked((uint)-amount));
        }
        else if (action == "drag_window")
        {
            MoveCursor(automation, target, point, token);
            try
            {
                Mouse(0x0002);
                for (var step = 1; step <= 12; step++)
                {
                    var next = new POINT { x = point.x + (destination.x - point.x) * step / 12, y = point.y + (destination.y - point.y) * step / 12 };
                    MoveCursor(automation, target, next, token);
                    if (token.WaitHandle.WaitOne(15)) token.ThrowIfCancellationRequested();
                }
            }
            finally { Mouse(0x0004); }
        }
        else if (action == "type_window_text")
        {
            var focused = EnsureNotPrivate(automation);
            if (_visualFocus is not { } saved || saved.WindowId != id || (DateTime.UtcNow - saved.Seen).TotalSeconds >= 60 ||
                focused.GetRuntimeId() is not { } runtimeId || !runtimeId.AsSpan().SequenceEqual(saved.RuntimeId))
                throw new InvalidOperationException("输入区域未获得可核对的焦点，请先点击目标输入区域并重新截图。");
            foreach (var unit in text)
            {
                token.ThrowIfCancellationRequested();
                if (GetForegroundWindow() != target.Handle) throw new InvalidOperationException("前台窗口已变化，已停止输入文字。");
                INPUT[] input = [new() { type = 1, data = new() { keyboard = new() { scan = unit, flags = 4 } } },
                                 new() { type = 1, data = new() { keyboard = new() { scan = unit, flags = 6 } } }];
                if (SendInput(2, input, Marshal.SizeOf<INPUT>()) != 2) throw new InvalidOperationException("系统阻止了文字输入，已停止继续操作。");
            }
        }
        else
        {
            MoveCursor(automation, target, point, token);
            for (var n = 0; n < count; n++)
            {
                token.ThrowIfCancellationRequested();
                try { Mouse(button == "right" ? 0x0008u : 0x0002u); }
                finally { Mouse(button == "right" ? 0x0010u : 0x0004u); }
                if (count == 2 && n == 0 && token.WaitHandle.WaitOne(60)) token.ThrowIfCancellationRequested();
            }
        }
        if (token.WaitHandle.WaitOne(100)) token.ThrowIfCancellationRequested();
        if (action == "click_window")
        {
            var runtimeId = PublicFocusedRuntimeId(automation);
            _visualFocus = runtimeId is null ? null : new(id, runtimeId, DateTime.UtcNow);
        }
        var result = Inspect(apps, token);
        result["targetId"] = id; result["inputSent"] = true; result["effectVerified"] = false;
        result["verified"] = true; result["detail"] = "已向所选窗口发送输入，请重新截图核对实际结果。";
        try
        {
            var current = ReadTarget(target.Handle);
            if (WindowIdentity(current) != id)
                throw new InvalidOperationException("窗口已切换到新文档，请从返回的窗口列表选择新目标并重新查看；不要重复刚才的输入。");
            var observed = CaptureWindow(automation, id, current, apps, token);
            foreach (var field in observed) result[field.Key] = field.Value?.DeepClone();
            result["detail"] = "已发送输入并返回操作后的新画面，请根据实际画面核对任务结果。";
        }
        catch (InvalidOperationException error)
        {
            result["observationError"] = error.Message;
            result["detail"] = "输入已发送，当前无法读取新画面，请重新查看窗口；不要重复输入。";
        }
        return result;
    }

    private static ushort[] VisualKeys(string key) => key switch
    {
        "enter" => [0x0D], "escape" => [0x1B], "space" => [0x20], "tab" => [0x09], "shift_tab" => [0x10, 0x09],
        "up" => [0x26], "down" => [0x28], "left" => [0x25], "right" => [0x27], "home" => [0x24], "end" => [0x23],
        "page_up" => [0x21], "page_down" => [0x22], "ctrl_a" => [0x11, 0x41], "ctrl_z" => [0x11, 0x5A],
        "ctrl_s" => [0x11, 0x53], "f5" => [0x74], "f11" => [0x7A],
        _ => throw new InvalidOperationException("仅支持当前窗口的标准编辑和导航按键。")
    };

    private static int[]? PublicFocusedRuntimeId(WindowsUiAutomation automation)
    {
        try
        {
            var element = automation.FocusedElement;
            return element is not null && ReadPublicControlIdentity(element) is not null ? element.GetRuntimeId() : null;
        }
        catch (COMException error) when (IsElementNotAvailable(error)) { return null; }
    }

    private static IUIAutomationElement EnsureNotPrivate(WindowsUiAutomation automation)
    {
        try
        {
            if (automation.FocusedElement is not { } focused || ReadPublicControlIdentity(focused) is null)
                throw new InvalidOperationException("不会操作密码或其他私密输入框。");
            return focused;
        }
        catch (COMException error) when (IsElementNotAvailable(error)) { throw new InvalidOperationException("输入焦点已变化，请重新查看窗口。"); }
    }

    private static void EnsurePoint(WindowsUiAutomation automation, Target target, POINT point)
    {
        if (GetAncestor(WindowFromPoint(point), 2) != target.Handle)
            throw new InvalidOperationException("该位置被其他窗口或弹窗遮挡，请重新查看并选择目标窗口。");
        try
        {
            var element = automation.FromPoint(point.x, point.y);
            if (element is null || ReadPublicControlIdentity(element) is null) throw new InvalidOperationException("不会点击密码或私密输入框。");
        }
        catch (COMException error) when (IsElementNotAvailable(error)) { throw new InvalidOperationException("目标位置已变化，请重新查看窗口。"); }
    }

    private static void MoveCursor(WindowsUiAutomation automation, Target target, POINT point, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (GetForegroundWindow() != target.Handle) throw new InvalidOperationException("前台窗口已变化，未继续发送鼠标输入。");
        EnsurePoint(automation, target, point);
        if (!SetCursorPos(point.x, point.y)) throw new InvalidOperationException("系统未允许移动鼠标。");
    }

    private static void Mouse(uint flags, uint data = 0)
    {
        INPUT[] input = [new() { type = 0, data = new() { mouse = new() { flags = flags, mouseData = data } } }];
        if (SendInput(1, input, Marshal.SizeOf<INPUT>()) != 1) throw new InvalidOperationException("系统阻止了鼠标输入。");
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO
    {
        public uint size; public int width, height; public ushort planes, bitCount;
        public uint compression, imageSize; public int xPixelsPerMeter, yPixelsPerMeter; public uint colorsUsed, colorsImportant;
    }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint handle, out RECT rect);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint handle);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint handle, nint dc, uint flags);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint handle, uint flags);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BITMAPINFO info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint value);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
}
