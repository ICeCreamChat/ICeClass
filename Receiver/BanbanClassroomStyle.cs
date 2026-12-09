using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace ICeClass.Receiver;

internal static class BanbanClassroomStyle
{
    internal static readonly FontFamily Font = new("Microsoft YaHei");
    private static readonly List<(SolidColorBrush Brush, Color Normal, bool UseText)> Palette = [];
    internal static readonly SolidColorBrush DiscFill = Tone("#E4F1F9"), DiscEdge = Tone("#A8C1D7", useText: true);
    internal static readonly IBrush ActionBlue = Tone("#005DBF", useText: true), PrimaryInk = Tone("#FFFFFF"),
        PrimaryHover = Tone("#0054AB", useText: true), PrimaryPressed = Tone("#00488E", useText: true),
        PrimaryDisabled = Tone("#526B80", useText: true);
    internal static readonly SolidColorBrush Ink = Tone("#193C59", useText: true), SecondaryInk = Tone("#4E6C83", useText: true),
        ErrorInk = Tone("#933D2D", useText: true);
    internal static readonly IBrush ToolFill = Tone("#EFF8FD"), ToolEdge = Tone("#ABC8DC", useText: true),
        ToolHover = Tone("#D7EDFC"), ToolPressed = Tone("#BFDEFA"), ToolDisabled = Tone("#E7EFF5");
    internal static readonly SolidColorBrush Paper = Tone("#F8FDFF"), PaperEdge = Tone("#B6CBDD", useText: true),
        ChartTrack = Tone("#CCDDE9"), OtherBar = Tone("#52768E", useText: true);
    internal static readonly SolidColorBrush CameraMat = Tone("#24394A"), CameraInk = Tone("#F0F7FD", useText: true);
    internal static readonly IBrush FocusGlow = DesktopStyle.Brush("#38005ED6");
    internal static readonly IBrush PrimaryFocusGlow = DesktopStyle.Brush("#66FFFFFF");
    internal static readonly BoxShadows ButtonFocusGlow = BoxShadows.Parse("0 0 0 2 #1C005ED6");
    // The unclippable child HWND keeps at least 3 DIP inside the inner rim.
    internal static readonly Rect PageBody = new(44, 38, 152, 136);

    internal static bool HighContrast { get; private set; }
    internal static event Action? PaletteChanged;

    static BanbanClassroomStyle() => RefreshSystemColors();

    private static SolidColorBrush Tone(string hex, bool useText = false)
    {
        var normal = Color.Parse(hex);
        var brush = new SolidColorBrush(normal);
        Palette.Add((brush, normal, useText));
        return brush;
    }

    internal static void ApplySystemColors(bool highContrast, Color window, Color text)
    {
        if (HighContrast == highContrast && (!highContrast || DiscFill.Color == window && Ink.Color == text)) return;
        HighContrast = highContrast;
        foreach (var (brush, normal, useText) in Palette)
            brush.Color = highContrast ? (useText ? text : window) : normal;
        PaletteChanged?.Invoke();
    }

    internal static void RefreshSystemColors()
    {
        static Color ReadColor(int index)
        {
            var color = GetSysColor(index);
            return Color.FromRgb((byte)color, (byte)(color >> 8), (byte)(color >> 16));
        }
        var highContrast = DesktopStyle.HighContrastEnabled();
        const int window = 5, windowText = 8;
        ApplySystemColors(highContrast, highContrast ? ReadColor(window) : default, highContrast ? ReadColor(windowText) : default);
    }

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int index);

    internal const double RimInset = 4;
    internal const double SectorMargin = 6;
    internal static bool DiscContains(Point point)
    {
        const double center = BanbanClassroomWheel.Diameter / 2;
        var delta = point - new Point(center, center);
        return delta.X * delta.X + delta.Y * delta.Y <= (center - RimInset) * (center - RimInset);
    }

    internal static Border DiscSurface() => new()
    {
        Margin = new Thickness(RimInset), CornerRadius = new CornerRadius(BanbanClassroomWheel.Diameter / 2 - RimInset),
        Background = DiscFill, IsHitTestVisible = false, BorderThickness = new Thickness(1), BorderBrush = DiscEdge
    };

    internal static Canvas DiscPage(Control title, BanbanToolSector back)
    {
        var page = new Canvas { Width = BanbanClassroomWheel.Diameter, Height = BanbanClassroomWheel.Diameter };
        var header = new Grid { Width = 150, Height = 40, Children = { title } };
        Canvas.SetLeft(header, 45); Canvas.SetTop(header, 8);
        page.Children.Add(header);
        page.Children.Add(back);
        return page;
    }

    internal static Viewbox Glyph(string name, double size, IBrush ink, double rotation = 0)
    {
        if (name == "arrow-left") { name = "arrow-right"; rotation += 180; }
        var prefix = name is "scan-line" or "file-pen-line" or "camera" or "chart-no-axes-column" or "square" or "play" or "skip-forward"
            ? "ICeClass.Local/card-quiz/icons/" : "ICeClass.Classroom.Icons.";
        var icon = ClassroomStyle.ResourceIcon($"{prefix}{name}.svg", size, ink);
        if (rotation != 0) icon.RenderTransform = new RotateTransform(rotation);
        return icon;
    }

    internal static TextBlock Text(string text, double size, bool bold = false, bool muted = false)
    {
        var block = ClassroomStyle.Text(text, size, bold, muted);
        block.FontFamily = Font;
        block.Foreground = muted ? SecondaryInk : Ink;
        block.FontWeight = bold ? FontWeight.Bold : FontWeight.Normal;
        return block;
    }

    internal static Button MakeButton(string label, bool primary = false)
    {
        var button = ClassroomStyle.Button(label, primary);
        button.FontFamily = Font;
        button.FontWeight = FontWeight.SemiBold;
        button.Foreground = primary ? PrimaryInk : Ink;
        if (!primary) button.FontSize = 16;
        button.Padding = new Thickness(9, 4);
        AutomationProperties.SetName(button, label);
        return button;
    }

    internal static void RoundButton(Button button, double size, bool primary = false)
    {
        button.Width = button.Height = size;
        button.HorizontalAlignment = HorizontalAlignment.Center;
        button.VerticalAlignment = VerticalAlignment.Center;
        button.CornerRadius = new CornerRadius(size / 2);
        button.Clip = new EllipseGeometry(new Rect(0, 0, size, size));
        button.Padding = new Thickness(0);
        button.BorderThickness = new Thickness(1);
        button.FocusAdorner = new FuncTemplate<Control>(() =>
        {
            var adorner = new Border { CornerRadius = button.CornerRadius, Margin = new Thickness(2), IsHitTestVisible = false };
            void PaintFocus()
            {
                adorner.BorderThickness = new Thickness(HighContrast ? 2 : 1);
                adorner.BorderBrush = primary ? PrimaryInk : FocusEdge(button);
                adorner.BoxShadow = HighContrast ? default : ButtonFocusGlow;
            }
            adorner.AttachedToVisualTree += (_, _) => { PaletteChanged += PaintFocus; PaintFocus(); };
            adorner.DetachedFromVisualTree += (_, _) => PaletteChanged -= PaintFocus;
            return adorner;
        });
        button.Template = new FuncControlTemplate<Button>((owner, _) =>
        {
            var presenter = new ContentPresenter { CornerRadius = owner.CornerRadius, BorderThickness = owner.BorderThickness,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
            presenter.Bind(ContentPresenter.ContentProperty, owner.GetObservable(ContentControl.ContentProperty));
            presenter.Bind(ContentPresenter.BackgroundProperty, owner.GetObservable(TemplatedControl.BackgroundProperty));
            presenter.Bind(ContentPresenter.BorderBrushProperty, owner.GetObservable(TemplatedControl.BorderBrushProperty));
            presenter.Bind(ContentPresenter.ForegroundProperty, owner.GetObservable(TemplatedControl.ForegroundProperty));
            return presenter;
        });
        void PaintFace()
        {
            button.Background = primary
                ? !button.IsEnabled ? PrimaryDisabled : button.IsPressed ? PrimaryPressed : button.IsPointerOver ? PrimaryHover : ActionBlue
                : !button.IsEnabled ? ToolDisabled : button.IsPressed ? ToolPressed : button.IsPointerOver ? ToolHover : Paper;
            button.BorderBrush = button.IsPointerOver || primary ? ActionBlue : PaperEdge;
        }
        button.PropertyChanged += (_, e) =>
        {
            if (e.Property == InputElement.IsPointerOverProperty || e.Property == Button.IsPressedProperty || e.Property == InputElement.IsEnabledProperty)
                PaintFace();
        };
        PaintFace();
    }

    internal static IBrush FocusEdge(Control control) => !HighContrast &&
        control.TryFindResource("NativeFocusBrush", out var focus) && focus is IBrush brush ? brush : ActionBlue;

    internal static void StepFocus(IEnumerable<Button> buttons, Control? current, Key key)
    {
        var enabled = buttons.Where(b => b.IsEffectivelyVisible && b.IsEnabled).ToList();
        if (enabled.Count == 0) return;
        var index = enabled.FindIndex(b => b == current);
        int next = key switch { Key.Home => 0, Key.End => enabled.Count - 1,
            Key.Left or Key.Up => index <= 0 ? enabled.Count - 1 : index - 1, _ => (index + 1) % enabled.Count };
        enabled[next].Focus(NavigationMethod.Directional);
    }

}

// Start and length are fractions of one clockwise turn from twelve o'clock.
internal readonly record struct BanbanRingFraction(double Start, double Length, int Parts = 1)
{
    internal static BanbanRingFraction? Participation(int received, int expected) =>
        expected > 0 ? new(0, Math.Clamp((double)received / expected, 0, 1)) : null;

    internal static BanbanRingFraction Receipt(int distinctCards, bool motionEnabled)
    {
        if (distinctCards <= 0) return new(0, 0);
        const double tick = 1d / 24;
        // One short mark per new number. Reduced motion keeps its position fixed.
        return motionEnabled ? new((distinctCards - 1) % 12 / 12d, tick) :
            new(0, distinctCards % 2 == 1 ? tick : 2 * tick);
    }

    internal static BanbanRingFraction? Option(string option, int count)
    {
        var index = option is { Length: 1 } ? "ABCD".IndexOf(option[0]) : -1;
        return count is >= 2 and <= 4 && index >= 0 && index < count
            ? new((double)index / count, 1d / count, count) : null;
    }
}

/// <summary>The classroom disc and its shortcut menu bind the entire ring in one update.</summary>
internal sealed class BanbanClassroomProgress : Grid
{
    // Leave one DIP between the progress stroke and the sector faces.
    internal const double RingThickness = BanbanClassroomStyle.SectorMargin - 1;
    private const double OptionGapDegrees = 5;
    internal static readonly StyledProperty<BanbanRingFraction?> FractionProperty =
        AvaloniaProperty.Register<BanbanClassroomProgress, BanbanRingFraction?>(nameof(Fraction));
    internal BanbanRingFraction? Fraction { get => GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    internal Ellipse Rail { get; } = new() { StrokeThickness = RingThickness, IsVisible = false };
    internal Arc Segment { get; } = new() { StrokeThickness = RingThickness, StartAngle = -90,
        StrokeLineCap = PenLineCap.Round, IsVisible = false };
    private readonly Grid _optionRails = new() { IsVisible = false };
    internal BanbanClassroomProgress()
    {
        Width = Height = BanbanClassroomWheel.Diameter - 2 * BanbanClassroomStyle.RimInset;
        IsHitTestVisible = false;
        Segment.Stroke = BanbanClassroomStyle.ActionBlue;
        Children.Add(Rail);
        Children.Add(_optionRails);
        Children.Add(Segment);
        AttachedToVisualTree += (_, _) => { BanbanClassroomStyle.PaletteChanged += PaintTrack; PaintTrack(); };
        DetachedFromVisualTree += (_, _) => BanbanClassroomStyle.PaletteChanged -= PaintTrack;
    }

    private void PaintTrack()
    {
        var complete = Fraction?.Length >= 1;
        var highContrast = BanbanClassroomStyle.HighContrast;
        Rail.Stroke = complete || highContrast ? BanbanClassroomStyle.ActionBlue : BanbanClassroomStyle.PaperEdge;
        Rail.StrokeDashArray = !complete && highContrast ? [1, 1] : null;
        foreach (var arc in _optionRails.Children.OfType<Arc>())
        {
            arc.Stroke = highContrast ? BanbanClassroomStyle.ActionBlue : BanbanClassroomStyle.PaperEdge;
            arc.StrokeDashArray = highContrast ? [1, 2] : null;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != FractionProperty) return;
        var fraction = Fraction;
        var parts = fraction?.Parts ?? 1;
        _optionRails.IsVisible = parts > 1;
        if (parts > 1 && _optionRails.Children.Count != parts)
        {
            _optionRails.Children.Clear();
            var step = 360d / parts;
            for (int i = 0; i < parts; i++)
                _optionRails.Children.Add(new Arc { StrokeThickness = RingThickness,
                    StrokeLineCap = PenLineCap.Round, StartAngle = -90 + i * step + OptionGapDegrees / 2,
                    SweepAngle = step - OptionGapDegrees });
        }
        Rail.IsVisible = fraction.HasValue && parts == 1;
        // A complete ellipse remains closed when the two ends of a 360° arc coincide.
        PaintTrack();
        var gap = parts > 1 ? OptionGapDegrees : 0;
        Segment.StartAngle = -90 + (fraction?.Start ?? 0) * 360 + gap / 2;
        Segment.SweepAngle = Math.Max(0, (fraction?.Length ?? 0) * 360 - gap);
        Segment.IsVisible = fraction is { Length: > 0 and < 1 };
    }
}
