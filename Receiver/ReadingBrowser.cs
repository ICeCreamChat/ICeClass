using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;

namespace ICeClass.Receiver;

/// <summary>Windows WebView2 child, sharing Avalonia's STA dispatcher.</summary>
internal class ReadingBrowser : NativeControlHost
{
    private readonly TaskCompletionSource<IntPtr> _handleReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CoreWebView2Controller? _controller;
    private bool _disposed;
    private bool _resizeQueued;
    private double _contentScale = 1;
    public CoreWebView2? Core => _controller?.CoreWebView2;
    public event Action? EscapePressed;
    public event Action? FullscreenPressed;
    public event Action<bool>? FocusOutside;
    public bool HandleEscapeKey { get; set; } = true;
    public bool HandleFullscreenKey { get; set; } = true;
    internal SolidColorBrush? PageBackground { get; init; }
    public ReadingBrowser() { Focusable = true; GotFocus += (_, _) => FocusPage(); }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var handle = CreateWindowEx(0, "STATIC", "", 0x50000000 | 0x02000000, 0, 0, 1, 1, parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (handle == IntPtr.Zero) throw new InvalidOperationException("无法创建应用窗口，请重新打开客户端。");
        _handleReady.TrySetResult(handle);
        return new PlatformHandle(handle, "HWND");
    }

    protected virtual async Task<CoreWebView2Controller> CreateControllerAsync(IntPtr handle, string profileDirectory, CancellationToken token)
    {
        var environment = await CoreWebView2Environment.CreateAsync(null, profileDirectory);
        token.ThrowIfCancellationRequested();
        return await environment.CreateCoreWebView2ControllerAsync(handle);
    }

    public async Task InitializeAsync(string profileDirectory, CancellationToken token)
    {
        var handle = await _handleReady.Task.WaitAsync(token);
        if (_disposed) throw new OperationCanceledException();
        var controller = await CreateControllerAsync(handle, profileDirectory, token);
        if (_disposed || token.IsCancellationRequested) { controller.Close(); token.ThrowIfCancellationRequested(); throw new OperationCanceledException(); }
        _controller = controller;
        if (_contentScale != 1) controller.ZoomFactor = _contentScale;
        if (PageBackground is { } background)
        {
            SetPageBackground(background.Color);
            background.PropertyChanged += OnPageBackgroundChanged;
        }
        else controller.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 244, 249, 255);
        controller.AcceleratorKeyPressed += (_, args) =>
        {
            if (args.KeyEventKind is not (CoreWebView2KeyEventKind.KeyDown or CoreWebView2KeyEventKind.SystemKeyDown)) return;
            if (HandleEscapeKey && args.VirtualKey == 27) { args.Handled = true; Dispatcher.UIThread.Post(() => EscapePressed?.Invoke()); }
            if (HandleFullscreenKey && args.VirtualKey == 122) { args.Handled = true; Dispatcher.UIThread.Post(() => FullscreenPressed?.Invoke()); }
        };
        SizeChanged += (_, _) => QueueResizeBrowser(handle);
        controller.IsVisible = true;
        controller.MoveFocusRequested += (_, args) =>
        {
            args.Handled = true;
            Dispatcher.UIThread.Post(() => FocusOutside?.Invoke(args.Reason == CoreWebView2MoveFocusReason.Next));
        };
        ResizeBrowser(handle);
        QueueResizeBrowser(handle);
    }

    private void OnPageBackgroundChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == SolidColorBrush.ColorProperty && sender is SolidColorBrush background)
            SetPageBackground(background.Color);
    }

    private void SetPageBackground(Color color)
    {
        if (_controller is not null)
            _controller.DefaultBackgroundColor = System.Drawing.Color.FromArgb(color.A, color.R, color.G, color.B);
    }

    private void QueueResizeBrowser(IntPtr handle)
    {
        if (_disposed || _resizeQueued) return;
        _resizeQueued = true;
        // NativeControlHost moves its HWND during layout. Read its final physical
        // size after that pass, including when the fullscreen header disappears.
        Dispatcher.UIThread.Post(() => { _resizeQueued = false; ResizeBrowser(handle); }, DispatcherPriority.Background);
    }

    private void ResizeBrowser(IntPtr handle)
    {
        if (_disposed || _controller is null) return;
        if (GetClientRect(handle, out var bounds)) _controller.Bounds = new System.Drawing.Rectangle(0, 0, Math.Max(1, bounds.Right), Math.Max(1, bounds.Bottom));
        _controller.NotifyParentWindowPositionChanged();
    }

    public void FocusPage() => FocusPage(CoreWebView2MoveFocusReason.Programmatic);
    internal void SetContentScale(double scale)
    {
        scale = Math.Clamp(scale, .25, 5);
        if (_contentScale == scale) return;
        _contentScale = scale;
        if (_controller is not null) _controller.ZoomFactor = scale;
    }
    public void FocusPage(CoreWebView2MoveFocusReason reason) => _controller?.MoveFocus(reason);
    public void SetPageVisible(bool visible) { if (_controller is not null) _controller.IsVisible = visible; }
    public void DisposeBrowser()
    {
        if (_disposed) return;
        _disposed = true;
        if (PageBackground is { } background) background.PropertyChanged -= OnPageBackgroundChanged;
        _handleReady.TrySetCanceled();
        _controller?.Close(); _controller = null;
    }
    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        DisposeBrowser(); DestroyWindow(control.Handle);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int extendedStyle, string className, string text, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr handle, out Rect rect);
}
