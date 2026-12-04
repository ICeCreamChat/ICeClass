using System.ComponentModel;
using System.Runtime.InteropServices;
using ICeClass.Receiver;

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
    }
}
