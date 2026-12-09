using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using System.Collections.Concurrent;
using System.Globalization;
using System.Xml.Linq;

namespace ICeClass.Receiver;

// Classroom typography and icons; both native shells share DesktopStyle and NativeControls.
internal static class ClassroomStyle
{
    internal static readonly FontFamily Font = new("Microsoft YaHei UI, Microsoft YaHei, Segoe UI");
    private static readonly ConcurrentDictionary<string, Geometry[]> IconGeometry = new();
    internal static TextBlock Title(string text) => Text(text, 24, true);
    internal static TextBlock SectionTitle(string text) => Text(text, 20, true);
    internal static TextBlock Caption(string text) => Text(text, 15, muted: true);
    internal static void Apply(Window window, bool glass = true)
    {
        RenderOptions.SetTextRenderingMode(window, TextRenderingMode.Antialias);
        if (glass) ClassroomGlassHost.Apply(window);
    }
    internal static TextBlock Text(string text, double size = 16, bool bold = false, bool muted = false)
    {
        size = Math.Max(15, size);
        var block = new TextBlock {
        Text = text, FontFamily = Font, FontSize = size,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        Foreground = DesktopStyle.Brush(muted ? "#4E6C83" : "#193C59"),
        TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.5,
        };
        RenderOptions.SetTextRenderingMode(block, TextRenderingMode.Antialias);
        return block;
    }
    internal static Border Card(Control content, bool accent = false) => new()
    {
        Classes = { "classroom-glass" }, Background = Brushes.Transparent,
        BorderBrush = DesktopStyle.Brush("#BFFFFFFF"),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(24),
        Padding = new Thickness(20), Child = content,
    };
    internal static Button Button(string text, bool primary = false)
    {
        var button = DesktopStyle.Button(text, primary); button.FontFamily = Font; button.FontSize = 17;
        button.Classes.Add(primary ? "classroom-primary" : "classroom-secondary");
        return button;
    }
    internal static StackPanel Field(string label, Control input) => new()
    {
        Spacing = 8, Children = { Text(label, 16, true), input },
    };
    internal static Border SettingsCard(Control content) => new()
    {
        Classes = { "classroom-glass" }, Background = Brushes.Transparent,
        BorderBrush = DesktopStyle.Brush("#BFFFFFFF"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(23), Padding = new Thickness(23, 19), Child = content,
    };
    internal static Border SettingsDivider() => new() { Height = 1, Background = DesktopStyle.Brush("#EDF1F6") };
    internal static StackPanel SettingsSection(string title, Control content) => new()
    {
        Spacing = 10, Children = { Text(title, 17, true), SettingsCard(content) },
    };
    // Unmodified Lucide paths, bundled locally; see Assets/Icons/SOURCE.md.
    internal static Border IconBadge(string name) => new() { Width = 48, Height = 48, Background = DesktopStyle.Brush("#E8F2FF"),
        CornerRadius = new CornerRadius(12), Child = Icon(name, 26) };

    internal static Viewbox Icon(string name, double size) =>
        ResourceIcon($"ICeClass.Classroom.Icons.{name}.svg", size, DesktopStyle.Blue);

    internal static Viewbox ResourceIcon(string resource, double size, IBrush stroke)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        foreach (var geometry in IconGeometry.GetOrAdd(resource, LoadIconGeometry))
            canvas.Children.Add(new Avalonia.Controls.Shapes.Path {
                Data = geometry, Stroke = stroke, StrokeThickness = 1.8,
                StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round });
        return new Viewbox { Width = size, Height = size, Child = canvas, IsHitTestVisible = false };
    }

    private static Geometry[] LoadIconGeometry(string resource)
    {
        using var stream = typeof(ClassroomStyle).Assembly.GetManifestResourceStream(resource)!;
        List<Geometry> geometries = [];
        foreach (var shape in XDocument.Load(stream).Root!.Elements())
        {
            Geometry? geometry = shape.Name.LocalName switch {
                "path" => StreamGeometry.Parse(shape.Attribute("d")!.Value),
                "line" => new LineGeometry(new Point(Number("x1"), Number("y1")), new Point(Number("x2"), Number("y2"))),
                "circle" => new EllipseGeometry(new Rect(Number("cx") - Number("r"), Number("cy") - Number("r"), 2 * Number("r"), 2 * Number("r"))),
                "rect" => new RectangleGeometry(new Rect(Number("x"), Number("y"), Number("width"), Number("height")),
                    Number("rx"), shape.Attribute("ry") == null ? Number("rx") : Number("ry")),
                "polygon" => StreamGeometry.Parse($"M{shape.Attribute("points")!.Value} Z"),
                _ => null,
            };
            double Number(string key) => shape.Attribute(key) is { } attribute ? double.Parse(attribute.Value, CultureInfo.InvariantCulture) : 0;
            if (geometry is not null) geometries.Add(geometry);
        }
        return geometries.ToArray();
    }
}
