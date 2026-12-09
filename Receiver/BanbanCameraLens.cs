using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SkiaSharp;
using static ICeClass.Receiver.BanbanClassroomStyle;

namespace ICeClass.Receiver;

internal sealed record CardQuizCameraPreview(string Key, bool Phone, bool Folded);

internal sealed class BanbanCameraLens : Grid
{
    internal static readonly Size VideoSize = new(352, 198);
    private const int PixelWidth = 640, PixelHeight = 360;
    private const int StaleAfterMs = 3000;
    internal const int PixelBytes = PixelWidth * PixelHeight * 4;
    private long _lastFrameAt;
    internal const double ToolbarHeight = 44;
    private const double SourceButtonWidth = 70;
    internal static readonly Size PreviewSize = new(VideoSize.Width, VideoSize.Height + ToolbarHeight);
    internal static readonly Size DockSize = new(48, 48);
    private const double Corner = 12;
    private readonly Grid _aperture = new();
    private readonly Grid _toolbar = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
    private readonly StackPanel _choices = new()
    {
        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center, IsVisible = false
    };
    // Both the wide preview and an older sender's square crop include the detected card corners.
    private readonly Image _frame = new() { Stretch = Stretch.Uniform, IsHitTestVisible = false };
    private readonly Border _waiting;
    private readonly DispatcherTimer _staleFrame = new();
    private readonly Button _source, _fold, _dock, _phone, _board;
    private readonly ContentControl _sourceFace = new() { IsHitTestVisible = false };
    private readonly Viewbox _phoneCheck, _boardCheck;
    private CardQuizCameraPreview? _state;
    internal Size Footprint => _state is null ? default : _state.Folded ? DockSize : PreviewSize;
    internal event Action<CardQuizWheelCommand>? ActionRequested;

    internal BanbanCameraLens()
    {
        IsVisible = false;
        _aperture.RowDefinitions = new RowDefinitions
        {
            new(VideoSize.Height, GridUnitType.Pixel), new(1, GridUnitType.Star)
        };
        _aperture.Background = CameraMat;
        var waitingText = Text("等待画面", 15);
        waitingText.Foreground = CameraInk;
        _waiting = new Border
        {
            Background = CameraMat, IsHitTestVisible = false,
            Child = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 6, Children = { Glyph("camera", 26, CameraInk), waitingText }
            }
        };
        AutomationProperties.SetName(_frame, "相机实时取景");
        _aperture.Children.Add(_frame);
        _aperture.Children.Add(_waiting);

        var bar = new Border
        {
            Background = ToolFill, Padding = new Thickness(4, 0),
            Child = new Viewbox { StretchDirection = StretchDirection.DownOnly, Child = _toolbar }
        };
        Grid.SetRow(bar, 1);
        _aperture.Children.Add(bar);
        var divider = new Border { Height = 1, Background = ToolEdge, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
        Grid.SetRow(divider, 1);
        _aperture.Children.Add(divider);
        _source = LensButton("相机来源", _sourceFace, SourceButtonWidth, () => ShowChoices(true), fill: ToolHover);
        _source.HorizontalAlignment = HorizontalAlignment.Left;
        _toolbar.Children.Add(_source);

        _phoneCheck = Glyph("check", 11, ActionBlue);
        _boardCheck = Glyph("check", 11, ActionBlue);
        _phone = LensButton("暂停本轮，改用手机扫码", SourceFace(true, _phoneCheck),
            SourceButtonWidth, () => SelectSource(true));
        _board = LensButton("暂停本轮，改用电脑扫码", SourceFace(false, _boardCheck),
            SourceButtonWidth, () => SelectSource(false));
        _choices.Children.Add(_phone);
        _choices.Children.Add(_board);
        _choices.Children.Add(LensButton("返回取景", Glyph("arrow-left", 18, SecondaryInk), 44, () => ShowChoices(false)));
        _choices.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsKeyboardFocusWithinProperty && _choices.IsVisible && !_choices.IsKeyboardFocusWithin)
                ShowChoices(false, focus: false);
        };
        _toolbar.Children.Add(_choices);

        _fold = LensButton("收起取景，继续扫码", Glyph("minimize-2", 18, SecondaryInk), 44, () => Request("fold"));
        var stop = LensButton("关闭当前相机", Glyph("video-off", 18, SecondaryInk), 44, () => Request("stop"));
        Grid.SetColumn(_fold, 1);
        Grid.SetColumn(stop, 2);
        _toolbar.Children.Add(_fold);
        _toolbar.Children.Add(stop);
        var outline = new Border
        {
            CornerRadius = new CornerRadius(Corner), BorderThickness = new Thickness(1), BorderBrush = ToolEdge,
            IsHitTestVisible = false
        };
        Grid.SetRowSpan(outline, 2);
        _aperture.Children.Add(outline);
        Children.Add(_aperture);
        _dock = LensButton("展开取景，正在扫码", Glyph("scan-line", 22, ActionBlue), DockSize.Width, () => Request("open"), dock: true);
        _dock.Clip = new RectangleGeometry(new Rect(DockSize), DockSize.Height / 2, DockSize.Height / 2);
        Children.Add(new Viewbox { StretchDirection = StretchDirection.DownOnly, Child = _dock });
        _staleFrame.Tick += (_, _) =>
        {
            var remaining = StaleAfterMs - (Environment.TickCount64 - _lastFrameAt);
            if (remaining <= 0) ClearFrame();
            else _staleFrame.Interval = TimeSpan.FromMilliseconds(remaining);
        };
        DetachedFromVisualTree += (_, _) => ClearFrame();
    }

    private static StackPanel SourceFace(bool phone, Viewbox indicator)
    {
        var caption = Text(phone ? "手机" : "本机", 13, true);
        caption.FontSize = 13;
        caption.LineHeight = 16;
        caption.FontWeight = FontWeight.SemiBold;
        caption.VerticalAlignment = VerticalAlignment.Center;
        var device = phone ? new Viewbox { Width = 14, Height = 14, IsHitTestVisible = false,
            Child = new Border { Width = 14, Height = 21, CornerRadius = new(3), BorderThickness = new(1.8), BorderBrush = ActionBlue,
                Child = new Border { Width = 4, Height = 1.6, Margin = new(0, 0, 0, 2), CornerRadius = new(1), Background = ActionBlue,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom } } }
            : Glyph("monitor", 14, ActionBlue);
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children = { device, caption, indicator }
        };
    }

    private Button LensButton(string name, Control face, double width, Action action, bool dock = false, IBrush? fill = null)
    {
        var normal = fill ?? (dock ? ToolFill : Brushes.Transparent);
        var edge = fill != null || dock ? ToolEdge : Brushes.Transparent;
        var hover = fill == null ? ToolHover : ToolPressed;
        var height = dock ? DockSize.Height : ToolbarHeight;
        var faceHeight = dock ? height : 30;
        var skin = new Border
        {
            Width = width - (height - faceHeight), Height = faceHeight,
            CornerRadius = new(dock ? faceHeight / 2 : 9), BorderThickness = new Thickness(1), BorderBrush = edge,
            Background = normal, Child = face, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        face.HorizontalAlignment = HorizontalAlignment.Center;
        face.VerticalAlignment = VerticalAlignment.Center;
        var button = MakeButton(name);
        button.Width = width;
        button.Height = height;
        button.RenderTransform = null; // Press feedback stays inside the face; adjacent touch targets stay still.
        button.FocusAdorner = null; // Draw one focus rim on the visible face, inside the larger touch target.
        button.Padding = new Thickness(0);
        button.Content = skin;
        button.Template = new FuncControlTemplate<Button>((b, _) => new ContentPresenter { Background = Brushes.Transparent,
            Content = b.Content, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center });
        void PaintSkin()
        {
            skin.BorderBrush = button.IsFocused ? FocusEdge(button) : button.IsPressed || button.IsPointerOver ? ActionBlue : edge;
            skin.BoxShadow = button.IsFocused && !HighContrast ? ButtonFocusGlow : default;
            skin.Background = !button.IsEnabled ? ToolDisabled : button.IsPressed ? ToolPressed : button.IsPointerOver ? hover : normal;
        }
        button.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsFocusedProperty || e.Property == IsPointerOverProperty || e.Property == Button.IsPressedProperty || e.Property == IsEnabledProperty)
                PaintSkin();
        };
        button.AttachedToVisualTree += (_, _) => { PaletteChanged += PaintSkin; PaintSkin(); };
        button.DetachedFromVisualTree += (_, _) => PaletteChanged -= PaintSkin;
        button.Click += (_, _) => action();
        ToolTip.SetTip(button, name);
        return button;
    }

    private void Request(string action)
    {
        if (_state is { } current) ActionRequested?.Invoke(new("preview-"+action, Key:current.Key));
    }
    private void SelectSource(bool phone)
    {
        ShowChoices(false);
        if (_state?.Phone != phone) Request(phone ? "phone" : "board");
    }
    private void ShowChoices(bool open, bool focus = true)
    {
        _source.IsVisible = !open;
        _choices.IsVisible = open;
        if (focus) (open ? _state?.Phone == true ? _board : _phone : _source).Focus();
    }
    internal bool Back()
    {
        if (!IsVisible || !_choices.IsVisible) return false;
        ShowChoices(false);
        return true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.Key == Key.Escape && Back()) e.Handled = true;
        else if (_choices.IsKeyboardFocusWithin && e.Key is Key.Left or Key.Right or Key.Home or Key.End)
        {
            StepFocus(_choices.Children.OfType<Button>(), e.Source as Control, e.Key);
            e.Handled = true;
        }
    }

    internal void Update(CardQuizCameraPreview? view)
    {
        if (view == _state) return;
        var moveFocus = IsKeyboardFocusWithin;
        var sourceChanged = _state?.Phone != view?.Phone;
        ClearFrame();
        _state = view;
        ShowChoices(false, focus: false);
        IsVisible = view is not null;
        if (view is null) return;
        _aperture.IsVisible = !view.Folded;
        _dock.IsVisible = view.Folded;
        if (sourceChanged)
        {
            var name = view.Phone ? "手机" : "电脑";
            _sourceFace.Content = SourceFace(view.Phone, Glyph("chevron-down", 11, SecondaryInk));
            var description = name + "取景，选择相机来源";
            AutomationProperties.SetName(_source, description);
            ToolTip.SetTip(_source, description);
            SetChoice(_phone, _phoneCheck, "手机", view.Phone);
            SetChoice(_board, _boardCheck, "电脑", !view.Phone);
        }
        if (moveFocus) (view.Folded ? _dock : _fold).Focus();
    }

    internal void SetFootprint(Size size)
    {
        if (Width == size.Width && Height == size.Height) return;
        Width = size.Width;
        Height = size.Height;
        if (_state is not { Folded:false }) return;
        _aperture.Width = size.Width;
        _aperture.Height = size.Height;
        _aperture.RowDefinitions[0].Height = new GridLength(size.Width * 9 / 16);
        _aperture.Clip = new RectangleGeometry(new Rect(size), Corner, Corner);
        _toolbar.Height = ToolbarHeight;
        // Keep touch targets full size whenever the available preview width can fit all choices.
        _toolbar.Width = Math.Max(2 * SourceButtonWidth + 3 * ToolbarHeight, size.Width - 8);
    }

    private static void SetChoice(Button button, Viewbox check, string label, bool selected)
    {
        button.IsEnabled = !selected;
        button.Opacity = 1; // The disabled choice identifies the active device.
        check.IsVisible = selected;
        var name = selected ? label + "，当前来源" : "暂停本轮，改用" + label + "扫码";
        AutomationProperties.SetName(button, name);
        AutomationProperties.SetItemStatus(button, selected ? "当前来源" : "");
        ToolTip.SetTip(button, name);
        ToolTip.SetShowOnDisabled(button, true);
    }

    internal bool ContainsInteractive(Point p)
    {
        return _state is { } view && new RoundedRect(new Rect(new Size(Width, Height)),
            view.Folded ? Height / 2 : Corner).ContainsExclusive(p);
    }

    internal void ShowFrame(string key,string data)
    {
        const string prefix = "data:image/jpeg;base64,";
        if (_state is not { Folded:false } view || view.Key != key || data.Length >= 65536 || !data.StartsWith(prefix,StringComparison.Ordinal)) return;
        try
        {
            var bytes = Convert.FromBase64String(data[prefix.Length..]);
            using var encoded = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(encoded);
            if (codec?.EncodedFormat != SKEncodedImageFormat.Jpeg || codec.Info.Width != 288 || codec.Info.Height is not (162 or 288)) return;
            using var stream = new MemoryStream(bytes,false);
            var next = new Bitmap(stream);
            var old = _frame.Source as Bitmap;
            _frame.Source = next; old?.Dispose();
            FrameReceived();
        }
        catch (Exception e) when (e is FormatException or ArgumentException or InvalidDataException) { }
    }
    internal unsafe void ShowPixels(string key, IntPtr rgba)
    {
        if (_state is not { Folded:false } view || view.Key != key) return;
        if (rgba == IntPtr.Zero) throw new InvalidDataException("取景共享缓冲区不可用。");
        var bitmap = _frame.Source as WriteableBitmap;
        var created = bitmap is null;
        bitmap ??= new WriteableBitmap(new PixelSize(PixelWidth, PixelHeight), new Vector(96,96), PixelFormat.Rgba8888, AlphaFormat.Opaque);
        try
        {
            // The host holds the shared buffer until this synchronous copy and acknowledges the frame afterwards.
            using var target = bitmap.Lock();
            const int rowBytes = PixelWidth * 4;
            if (target.RowBytes == rowBytes)
                Buffer.MemoryCopy(rgba.ToPointer(), target.Address.ToPointer(), PixelBytes, PixelBytes);
            else
                for (var y = 0; y < PixelHeight; y++)
                    Buffer.MemoryCopy((rgba + y * rowBytes).ToPointer(), (target.Address + y * target.RowBytes).ToPointer(),
                        target.RowBytes, rowBytes);
        }
        catch
        {
            if (created) bitmap.Dispose();
            throw;
        }
        if (created)
        {
            var old = _frame.Source as Bitmap;
            _frame.Source = bitmap; old?.Dispose();
        }
        _frame.InvalidateVisual();
        FrameReceived();
    }

    private void FrameReceived()
    {
        _waiting.IsVisible = false;
        _lastFrameAt = Environment.TickCount64;
        if (_staleFrame.IsEnabled) return;
        _staleFrame.Interval = TimeSpan.FromMilliseconds(StaleAfterMs);
        _staleFrame.Start();
    }
    private void ClearFrame()
    {
        _staleFrame.Stop();
        var old = _frame.Source as Bitmap;
        _frame.Source = null; old?.Dispose();
        _waiting.IsVisible = true;
    }
}
