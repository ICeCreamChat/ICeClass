using System.ComponentModel;
using System.Runtime.InteropServices;
using ICeClass.Receiver;
using SkiaSharp;

internal static class NativePrivacyChecks
{
    internal static void Run(Action<bool, string> check)
    {
        check(ClassroomAgentWindows.IsPowerPointMathWindow("screenClass", "PowerPoint Slide Show - Test"),
            "PowerPoint slideshow window class is eligible");
        check(!ClassroomAgentWindows.IsPowerPointMathWindow("PPTFrameClass", "PowerPoint Slide Show - Test"),
            "a PowerPoint editor title cannot make it a slideshow capture");
        var prefix = "WPS 幻灯片放映 - " + new string('A', 250);
        const uint visiblePopup = 0x90000000;
        const uint noActivateToolWindow = 0x08000080;
        var hwnd = CreateWindowEx(noActivateToolWindow, "STATIC", prefix + "A", visiblePopup, -30000, -30000, 100, 100, 0, 0, 0, 0);
        if (hwnd == 0) throw new Win32Exception();
        try
        {
            var observed = ClassroomAgentWindows.ObserveSyntheticWindow(hwnd);
            check(observed.Title == prefix + "A", "native window identity is tied to the full caption shown in the picker");

            if (!SetWindowText(hwnd, prefix + "a")) throw new Win32Exception();
            check(ClassroomAgentWindows.ObserveSyntheticWindow(hwnd).Id != observed.Id, "a case-only change beyond the generic caption limit changes the selected identity");

            if (!SetWindowDisplayAffinity(hwnd, 0x11)) throw new Win32Exception();
            check(Rejected(hwnd), "Windows capture protection disqualifies an otherwise shareable window");
            if (!SetWindowDisplayAffinity(hwnd, 0)) throw new Win32Exception();

            if (!SetWindowText(hwnd, "幻灯片放映 - 编辑中的课件 - WPS 演示")) throw new Win32Exception();
            check(Rejected(hwnd), "an editor caption with slideshow words is not a capture candidate");
        }
        finally { DestroyWindow(hwnd); }

        using var cancellation = new CancellationTokenSource();
        var (encoded, width, height) = ClassroomAgentWindows.EncodeSyntheticMathCapture(cancellation.Token);
        using var png = encoded;
        using var decoded = SKBitmap.Decode(png);
        check(png.Size <= ClassroomMathImage.MaxPngBytes && width < 1920 &&
            height == (int)Math.Round(width * 2160d / 3840) && decoded?.Width == width && decoded.Height == height,
            $"high-entropy 4K DIB backs off to a readable {width}x{height} PNG ({png.Size:N0} bytes)");
        cancellation.Cancel();
        var cancelled = false;
        try
        {
            var (unexpected, _, _) = ClassroomAgentWindows.EncodeSyntheticMathCapture(cancellation.Token);
            unexpected.Dispose();
        }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "a cancelled native capture cannot encode or return its DIB");
    }

    private static bool Rejected(nint hwnd)
    {
        try { ClassroomAgentWindows.ObserveSyntheticWindow(hwnd); return false; }
        catch (InvalidOperationException) { return true; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string name, string caption, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint module, nint parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetWindowText(nint hwnd, string caption);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hwnd);
}

namespace ICeClass.Receiver
{
    internal sealed partial class ClassroomAgentWindows
    {
        internal static (string Id, string Title) ObserveSyntheticWindow(nint hwnd) => MathWindowIdentity(ReadTarget(hwnd));
        internal static bool IsPowerPointMathWindow(string windowClass, string title) => IsMathSlideShow("powerpoint", windowClass, title);

        internal static (SKData Png, int Width, int Height) EncodeSyntheticMathCapture(CancellationToken token)
        {
            const int width = 3840, height = 2160;
            var info = new BITMAPINFO { size = 40, width = width, height = -height, planes = 1, bitCount = 32 };
            var bitmap = CreateDIBSection(0, ref info, 0, out var bits, 0, 0);
            if (bitmap == 0) throw new Win32Exception();
            try
            {
                if (!token.IsCancellationRequested)
                {
                    var random = new Random(42);
                    var row = new byte[width * 4];
                    for (var y = 0; y < height; y++)
                    {
                        random.NextBytes(row);
                        Marshal.Copy(row, 0, bits + y * row.Length, row.Length);
                    }
                }
                return EncodeMathPng(bits, width, height, token) ?? throw new Exception("Unexpected blank test pattern");
            }
            finally { DeleteObject(bitmap); }
        }
    }
}
