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
using Avalonia.Styling;
using static ICeClass.Receiver.BanbanClassroomStyle;

namespace ICeClass.Receiver;

/// <summary>A wheel button whose face, pointer target and focus outline share the same geometry.</summary>
internal sealed class BanbanToolSector : Button
{
    internal enum Band { Tools, Shortcuts, Collection, Header, Footer, ReaderFooter, Setup }
    private const double Corner = 4, HalfGap = 1.25;
    private const double OuterRadius = BanbanClassroomWheel.Diameter / 2 - RimInset - SectorMargin;
    private static readonly Pen OutlineGlow = new(FocusGlow, 5);
    private static readonly Pen SolidOutlineGlow = new(PrimaryFocusGlow, 5);
    private readonly double _inner, _legendRadius, _iconSize;
    private readonly Band _band;
    private readonly bool _primary;
    private readonly Border _symbol = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _caption = BanbanClassroomStyle.Text("", 15, true);
    private readonly TextBlock _symbolLabel = BanbanClassroomStyle.Text("", 17, true);
    private readonly Border _legend;
    private Geometry? _sector;
    private double _angle = double.NaN, _sweep;
    private string? _glyph;
    private string? _cardState;
    private UniformGrid? _cardDots;
    private readonly List<Border> _dotSlots = [];
    private int[]? _dotNumbers;
    private int? _pressedDot;
    private int _cardBindingVersion, _pressedCardBindingVersion;
    private int? _singleCard;
    internal int? ClickedCard { get; private set; }
    private int? _tally;
    private bool _quiet, _selected;
    private string? _mark;
    private Pen? _outline;
    internal string ActionId { get; }

    internal BanbanToolSector(string id, Band band = Band.Tools)
    {
        ActionId = id;
        _primary = id == "primary";
        _band = band;
        (_inner, _legendRadius, _iconSize) = band switch
        {
            Band.Tools => (36, 76, 22),
            Band.Shortcuts => (38, 76, 20),
            Band.Collection => (59, 81, 18),
            Band.Header => (60, 80, 18),
            Band.Setup => (56, 79, 18),
            Band.ReaderFooter => (59, 82, 15),
            _ => (58, 82, 16)
        };
        IsVisible = false;
        FocusAdorner = null;
        Padding = BorderThickness = new Thickness(0);
        _caption.FontWeight = FontWeight.SemiBold;
        _caption.TextAlignment = TextAlignment.Center;
        _caption.TextWrapping = TextWrapping.NoWrap;
        _caption.FontSize = band switch { Band.Footer or Band.ReaderFooter => 14, Band.Header => 16, _ => 15 };
        _caption.LineHeight = band switch { Band.Footer or Band.ReaderFooter => 17, Band.Header => 21, _ => 18 };
        var face = new StackPanel { Orientation = band == Band.Header ? Orientation.Horizontal : Orientation.Vertical,
            Spacing = band switch { Band.Footer or Band.ReaderFooter => 1, Band.Header => 4, _ => 2 }, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Children = { _symbol, _caption } };
        _legend = new Border { Width = band == Band.Header ? 116 : 66, Height = 54, Child = face };
        Content = new Canvas { IsHitTestVisible = false, Children = { _legend } };
        Template = new FuncControlTemplate<Button>((button, _) => new ContentPresenter { Content = button.Content, IsHitTestVisible = false });
        PropertyChanged += (_, change) =>
        {
            if (change.Property == IsPointerOverProperty || change.Property == IsFocusedProperty ||
                change.Property == IsPressedProperty || change.Property == IsEnabledProperty) InvalidateVisual();
        };
        AttachedToVisualTree += (_, _) => { PaletteChanged += InvalidateVisual; InvalidateVisual(); };
        DetachedFromVisualTree += (_, _) => PaletteChanged -= InvalidateVisual;
    }

    internal void SetAction(CardQuizWheelAction? action)
    {
        var name = ActionId switch { "voice" => "说话", "next" => "添加题目", _ => action!.Label };
        var (glyph, caption) = ActionId switch
        {
            "voice" => ("mic", "说话"),
            "next" => ("plus", "加题"),
            "exempt" => ("list-checks", "卡号"),
            "collect" when name == "重试相机" => ("camera", "重试"),
            "collect" => ("rotate-ccw", name == "讲解后练习" ? "练习" : "重收"),
            "source" => name == "换回本机" ? ("monitor", "本机") : ("scan-line", "扫码"),
            "edit" => name switch {
                "查看题目" => ("book-open", "看题"),
                "设置与揭晓答案" => ("check", "答案"),
                _ => ("file-pen-line", "题目")
            },
            "pause" => ("circle-pause", "暂停"),
            "seal" => ("square", "封存"),
            "options" => ("settings-2", "改项"),
            _ => throw new InvalidOperationException("未知课堂工具 " + ActionId)
        };
        SetFace(name, caption, glyph);
    }

    internal void SetFace(string name, string caption, string glyph, bool quiet = false, int? tally = null)
    {
        if (AutomationProperties.GetName(this) != name)
        {
            AutomationProperties.SetName(this, name);
            ToolTip.SetTip(this, name);
        }
        _caption.Text = caption;
        if (_glyph == glyph && _quiet == quiet && _tally == tally && _mark == null) return;
        _mark = null;
        _glyph = glyph;
        _quiet = quiet;
        _tally = tally;
        _symbol.IsVisible = true;
        var ink = _primary && !quiet ? PrimaryInk : ActionBlue;
        _caption.Foreground = ink;
        if (tally is int number)
            SetSymbolLabel(number.ToString(), 17, _iconSize, ink);
        else
            _symbol.Child = BanbanClassroomStyle.Glyph(glyph, _iconSize, ink);
        InvalidateVisual();
    }

    private void SetSelection(bool selected)
    {
        if (_selected == selected) return;
        AutomationProperties.SetItemStatus(this, selected ? "已选" : "");
        _selected = selected;
        Classes.Set("selected", selected);
        InvalidateVisual();
    }

    internal void SetChoice(string name, string caption, string icon, string? mark, bool selected)
    {
        SetSelection(selected);
        if (string.IsNullOrEmpty(mark))
        {
            SetFace(name, caption, icon);
            return;
        }
        if (AutomationProperties.GetName(this) != name)
        {
            AutomationProperties.SetName(this, name);
            ToolTip.SetTip(this, name);
        }
        _caption.Text = caption;
        if (_mark == mark) return;
        _mark = mark;
        _glyph = null;
        var ink = _primary ? PrimaryInk : ActionBlue;
        _caption.Foreground = ink;
        SetSymbolLabel(mark, mark.Length > 2 ? 13 : 18, 20, ink);
        _symbol.IsVisible = true;
        InvalidateVisual();
    }

    private void SetSymbolLabel(string text, double size, double lineHeight, IBrush ink)
    {
        _symbolLabel.Text = text;
        _symbolLabel.FontSize = size;
        _symbolLabel.LineHeight = lineHeight;
        _symbolLabel.Foreground = ink;
        _symbolLabel.TextAlignment = TextAlignment.Center;
        _symbol.Child = _symbolLabel;
    }

    internal void SetOption(string name, string caption, string range, bool selected = false)
    {
        _glyph = _mark = null;
        SetSelection(selected);
        AutomationProperties.SetName(this, name);
        ToolTip.SetTip(this, name);
        _caption.Text = caption;
        var ink = _primary ? PrimaryInk : ActionBlue;
        _caption.Foreground = ink;
        _symbol.IsVisible = selected || range.Length > 0;
        if (!_symbol.IsVisible) return;
        var marks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        if (selected) marks.Children.Add(BanbanClassroomStyle.Glyph("check", 13, ink));
        if (range.Length > 0)
        {
            var text = BanbanClassroomStyle.Text(range, 12, true);
            text.FontSize = 13;
            text.LineHeight = 16;
            text.Foreground = ink;
            marks.Children.Add(text);
        }
        _symbol.Child = marks;
    }

    private static string CardStatus(string state) => state switch {
        "received" => "已收", "exempt" => "免答", "partial" => "未完成", "unanswered" => "未答", "abstained" => "弃权", _ => "待收"
    };

    internal static Control CardMark(string state, double size, IBrush ink)
    {
        if (state == "exempt") return new Border { Width = size, Height = 2, Background = ink };
        var circle = new Ellipse { Width = size, Height = size, Stroke = ink, StrokeThickness = 1.5,
            Fill = state == "received" ? ink : null };
        if (state != "partial") return circle;
        return new Grid { Width = size, Height = size, Children = { circle, new Ellipse {
            Width = size, Height = size, Fill = ink, Clip = new RectangleGeometry(new Rect(0,0,size / 2,size)) } } };
    }

    internal void InvalidateCardBinding() => _cardBindingVersion++;

    internal void SetCard(int number, string state)
    {
        if (_singleCard == number && _cardState == state) return;
        if (_singleCard != number) _cardBindingVersion++;
        _singleCard = number;
        _cardState = state;
        var received = state == "received";
        var ink = received ? PrimaryInk : ActionBlue;
        var status = CardStatus(state);
        _caption.Text = number.ToString();
        _caption.FontSize = 18; _caption.LineHeight = 22; _caption.Foreground = ink;
        _symbol.Child = received ? BanbanClassroomStyle.Glyph("check", 14, ink) : CardMark(state, 9, ink);
        var label = $"{number} 号卡，{status}";
        AutomationProperties.SetName(this, label);
        AutomationProperties.SetItemStatus(this, "");
        ToolTip.SetTip(this, label);
        InvalidateVisual();
    }

    internal void SetCardGroup(int start, CardQuizCardMark[] cards)
    {
        var last = cards[^1].Number;
        var caption = last == start ? start.ToString() : $"{start}-{last}";
        var bindingChanged = !ReferenceEquals(_symbol.Child, _cardDots) || _caption.Text != caption;
        var changed = bindingChanged;
        _singleCard = null;
        _cardState = null;
        _cardDots ??= new UniformGrid();
        _dotNumbers ??= new int[10];
        if (changed)
        {
            var lastSlot = last - start + 1;
            // A short final range uses one centered row. Preserve holes before the last printed number.
            var columns = Math.Min(5, lastSlot);
            var rows = lastSlot <= 5 ? 1 : 2;
            _cardDots.Rows = rows;
            _cardDots.Columns = columns;
            _cardDots.Width = columns * 8.6;
            _cardDots.Height = rows * 9;
            while (_cardDots.Children.Count > rows * columns)
                _cardDots.Children.RemoveAt(_cardDots.Children.Count - 1);
            for (var i = 0; i < rows * columns; i++)
            {
                if (i == _dotSlots.Count)
                    _dotSlots.Add(new Border { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                if (i == _cardDots.Children.Count) _cardDots.Children.Add(_dotSlots[i]);
            }
            _symbol.Child = _cardDots;
            _caption.FontSize = 13; _caption.LineHeight = 17;
            _caption.Foreground = ActionBlue;
            _caption.Text = caption;
        }
        for (int index = 0, cardIndex = 0; index < _dotSlots.Count; index++)
        {
            var card = cardIndex < cards.Length && cards[cardIndex].Number == start + index ? cards[cardIndex++] : null;
            var number = card?.Number ?? 0;
            bindingChanged |= _dotNumbers[index] != number;
            _dotNumbers[index] = number;
            var slot = _dotSlots[index];
            if (Equals(slot.Tag, card?.State)) continue;
            slot.Tag = card?.State;
            slot.Child = card is null ? null :
                CardMark(card.State, 6.5, card.State is "received" or "partial" ? ActionBlue : SecondaryInk);
            changed = true;
        }
        if (bindingChanged) _cardBindingVersion++;
        if (!changed && !bindingChanged) return;
        var label = _caption.Text + " 号卡";
        var summary = string.Join("，", cards.GroupBy(c => c.State).Select(group => CardStatus(group.Key) + " " + group.Count()));
        AutomationProperties.SetName(this, label);
        AutomationProperties.SetItemStatus(this, summary);
        ToolTip.SetTip(this, label + " · " + summary);
        InvalidateVisual();
    }

    // The whole sector opens its range. A precise tap on the map locates that printed number.
    private int? DotAt(PointerEventArgs e)
    {
        if (_cardDots is null || !ReferenceEquals(_symbol.Child, _cardDots)) return null;
        var p = e.GetPosition(_cardDots); var size = _cardDots.Bounds.Size;
        if (p.X < 0 || p.Y < 0 || p.X >= size.Width || p.Y >= size.Height) return null;
        var column = (int)(_cardDots.Columns * p.X / size.Width);
        var row = (int)(_cardDots.Rows * p.Y / size.Height);
        var slot = row * _cardDots.Columns + column;
        return _dotNumbers![slot];
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        _pressedDot = DotAt(e);
        _pressedCardBindingVersion = _cardBindingVersion;
        base.OnPointerPressed(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        var released = DotAt(e);
        ClickedCard = released == _pressedDot && _pressedCardBindingVersion == _cardBindingVersion ? released : 0;
        try { base.OnPointerReleased(e); }
        finally { ClickedCard = _pressedDot = null; }
    }

    internal void Place(double index, int count)
    {
        // Clockwise from twelve for a full ring, left to right across six for the footer.
        var sweep = _band switch {
            Band.Footer => Math.Clamp(114d / count, 36, 60) * Math.PI / 180,
            Band.ReaderFooter => Math.Clamp(90d / count, 34, 40) * Math.PI / 180,
            Band.Header => Math.PI * 84 / 180,
            _ => Math.Tau / count
        };
        var angle = _band is Band.Footer or Band.ReaderFooter ? Math.PI + ((count - 1) / 2d - index) * sweep : index * sweep;
        if (_angle == angle && _sweep == sweep) return;
        _angle = angle;
        _sweep = sweep;
        var start = angle - sweep / 2;
        var end = angle + sweep / 2;
        double StartAt(double radius) => start + Math.Asin(HalfGap / radius);
        double EndAt(double radius) => end - Math.Asin(HalfGap / radius);
        var outerStart = StartAt(OuterRadius);
        var outerEnd = EndAt(OuterRadius);
        var innerStart = StartAt(_inner);
        var innerEnd = EndAt(_inner);
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            var first = Polar(OuterRadius, outerStart + Corner / OuterRadius);
            path.BeginFigure(first, true);
            path.ArcTo(Polar(OuterRadius, outerEnd - Corner / OuterRadius), new Size(OuterRadius, OuterRadius), 0,
                outerEnd - outerStart - 2 * Corner / OuterRadius > Math.PI, SweepDirection.Clockwise);
            path.QuadraticBezierTo(Polar(OuterRadius, outerEnd), Polar(OuterRadius - Corner, EndAt(OuterRadius - Corner)));
            path.LineTo(Polar(_inner + Corner, EndAt(_inner + Corner)));
            path.QuadraticBezierTo(Polar(_inner, innerEnd), Polar(_inner, innerEnd - Corner / _inner));
            path.ArcTo(Polar(_inner, innerStart + Corner / _inner), new Size(_inner, _inner), 0,
                innerEnd - innerStart - 2 * Corner / _inner > Math.PI, SweepDirection.CounterClockwise);
            path.QuadraticBezierTo(Polar(_inner, innerStart), Polar(_inner + Corner, StartAt(_inner + Corner)));
            path.LineTo(Polar(OuterRadius - Corner, StartAt(OuterRadius - Corner)));
            path.QuadraticBezierTo(Polar(OuterRadius, outerStart), first);
            path.EndFigure(true);
        }
        // Give upright captions room inside the narrower setup and detail sectors.
        var legendRadius = _legendRadius;
        if (_band == Band.Setup)
            legendRadius = !double.IsInteger(index) ? 86 : count >= 7 ? 84 : legendRadius;
        // The upright side captions need room at the seam next to the middle button.
        var legendAngle = _band == Band.Footer && count == 3 ? angle + Math.Sign(angle - Math.PI) * Math.PI / 90 : angle;
        var legend = Polar(legendRadius, legendAngle);
        SetGeometry(geometry, legend);
    }

    private void SetGeometry(Geometry geometry, Point center)
    {
        // Tight button bounds give UI Automation a meaningful clickable point for each tool.
        var bounds = geometry.Bounds;
        var left = Math.Floor(bounds.X);
        var top = Math.Floor(bounds.Y);
        Width = Math.Ceiling(bounds.Right) - left;
        Height = Math.Ceiling(bounds.Bottom) - top;
        Canvas.SetLeft(this, left);
        Canvas.SetTop(this, top);
        geometry.Transform = new TranslateTransform(-left, -top);
        Clip = _sector = geometry;
        Canvas.SetLeft(_legend, center.X - left - _legend.Width / 2);
        Canvas.SetTop(_legend, center.Y - top - _legend.Height / 2);
        InvalidateVisual();
    }

    private static Point Polar(double radius, double angle) =>
        new(BanbanClassroomWheel.Diameter / 2 + radius * Math.Sin(angle),
            BanbanClassroomWheel.Diameter / 2 - radius * Math.Cos(angle));

    private Point? SelectionMarker()
    {
        const double radius = OuterRadius - 5, clearance = 4;
        if (_symbol.TranslatePoint(default, this) is not { } icon ||
            _caption.TranslatePoint(default, this) is not { } caption) return null;
        var iconBounds = new Rect(icon, _symbol.Bounds.Size);
        var captionBounds = new Rect(caption, _caption.Bounds.Size);
        var offset = new Vector(Canvas.GetLeft(this), Canvas.GetTop(this));

        Point? ClearPoint(double angle)
        {
            var point = Polar(radius, angle) - offset;
            var markerBounds = new Rect(point - new Vector(clearance, clearance), new Size(2 * clearance, 2 * clearance));
            return iconBounds.Intersects(markerBounds) || captionBounds.Intersects(markerBounds) ? null : point;
        }

        // Keep the mark near the outer arc and give the upright legend clearance on diagonal petals.
        return ClearPoint(_angle) ?? ClearPoint(_angle - _sweep / 4) ?? ClearPoint(_angle + _sweep / 4);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_sector == null) return;
        var solid = _primary && !_quiet || _cardState == "received";
        var hover = IsEnabled && IsPointerOver;
        var focus = IsEnabled && IsFocused;
        var fill = solid
            ? !IsEnabled ? PrimaryDisabled : IsPressed ? PrimaryPressed : hover ? PrimaryHover : ActionBlue
            : !IsEnabled ? ToolDisabled : IsPressed ? ToolPressed : hover || _selected ? ToolHover : ToolFill;
        var edge = focus ? (solid ? PrimaryInk : FocusEdge(this)) : hover || _selected || solid ? ActionBlue : ToolEdge;
        var pattern = HighContrast && !focus ? !IsEnabled ? DashStyle.Dot : hover ? DashStyle.Dash : null : null;
        var edgeWidth = focus && HighContrast ? 3 : _selected && !focus ? 2 : 1.5;
        context.DrawGeometry(fill, null, _sector);
        if (focus && !HighContrast) context.DrawGeometry(null, solid ? SolidOutlineGlow : OutlineGlow, _sector);
        if (_outline is null || !ReferenceEquals(_outline.Brush, edge) || _outline.Thickness != edgeWidth || _outline.DashStyle != pattern)
            _outline = new Pen(edge, edgeWidth, pattern);
        context.DrawGeometry(null, _outline, _sector);
        if (_selected && _glyph is not null && SelectionMarker() is { } marker)
            context.DrawEllipse(solid ? PrimaryInk : ActionBlue, null, marker, 2, 2);
    }
}
