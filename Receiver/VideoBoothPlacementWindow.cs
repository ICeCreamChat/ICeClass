using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;

namespace ICeClass.Receiver;

internal sealed class VideoBoothPlacementWindow : Window
{
    private const double MinimumWidth = 360, MinimumHeight = 280;
    private const string PlacementHint = "框选展台", TooSmallHint = "至少 360 × 280", LoadingHint = "正在打开展台…";
    private static readonly LinearGradientBrush GlassFill = new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#F0F8FDFF"), 0),
            new GradientStop(Color.Parse("#EBEAF5FF"), .46),
            new GradientStop(Color.Parse("#F0DEEFFA"), 1),
        },
    };
    private static readonly IBrush GlassEdge = DesktopStyle.Brush("#85F8FDFF");
    private static readonly IBrush WarningInk = DesktopStyle.Brush("#814810");
    private static readonly BoxShadows GlassShadow = BoxShadows.Parse("0 8 24 -6 #461F486C");
    private static readonly LinearGradientBrush IdleStage = new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#EEF7FD"), 0),
            new GradientStop(Color.Parse("#DFEFFB"), .55),
            new GradientStop(Color.Parse("#CDE4F6"), 1),
        },
    };
    private enum DragState { Idle, Selecting, TooSmall }
    private readonly TaskCompletionSource<PixelRect?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly double _scale;
    private bool _confirmed;
    internal Task<PixelRect?> Result => _result.Task;

    internal VideoBoothPlacementWindow(Screen screen)
    {
        var area = screen.Bounds;
        _scale = screen.Scaling;
        Title = "框选视频展台";
        SystemDecorations = SystemDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = area.Position;
        Width = area.Width / screen.Scaling;
        Height = area.Height / screen.Scaling;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        ClassroomStyle.Apply(this, glass: false);

        Styles.Add(new Style(s => s.OfType<Button>().Class("booth-contrast").Template()
            .OfType<ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, BanbanClassroomStyle.DiscFill),
                new Setter(ContentPresenter.ForegroundProperty, BanbanClassroomStyle.Ink),
                new Setter(ContentPresenter.BorderBrushProperty, BanbanClassroomStyle.Ink),
            },
        });
        Styles.Add(new Style(s => s.OfType<Button>().Class("booth-contrast"))
        {
            Setters =
            {
                new Setter(FocusAdornerProperty, new FuncTemplate<Control>(() => new Border
                {
                    BorderBrush = BanbanClassroomStyle.Ink, BorderThickness = new Thickness(2),
                    CornerRadius = new CornerRadius(20), Margin = new Thickness(3), IsHitTestVisible = false,
                })),
            },
        });

        var hint = ClassroomStyle.Text(PlacementHint, 15, bold: true);
        hint.VerticalAlignment = VerticalAlignment.Center;
        var hintGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 12, 0),
            Children = { BanbanClassroomStyle.Glyph("scan-line", 19, BanbanClassroomStyle.ActionBlue), hint },
        };
        AutomationProperties.SetName(hint, "拖动框出展台的位置和大小，松手打开");
        AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);
        var standard = PlacementButton("默认大小", primary: true);
        var cancel = PlacementButton("取消");
        standard.Margin = new Thickness(0, 0, 4, 0);
        standard.Click += (_, _) => Confirm(DefaultBounds(screen.WorkingArea, _scale));
        cancel.Click += (_, _) => Close();
        var controls = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(16), Padding = new Thickness(6, 4), CornerRadius = new CornerRadius(28),
            MinHeight = 54, BorderThickness = new Thickness(1),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { hintGroup, standard, cancel } },
        };
        void ApplyHintPalette()
        {
            var contrast = BanbanClassroomStyle.HighContrast;
            controls.Background = contrast ? BanbanClassroomStyle.DiscFill : GlassFill;
            controls.BorderBrush = contrast ? BanbanClassroomStyle.Ink : GlassEdge;
            controls.BoxShadow = contrast ? default : GlassShadow;
            hint.Foreground = contrast || hint.Text != TooSmallHint ? BanbanClassroomStyle.Ink : WarningInk;
        }
        void UpdateHint(string text)
        {
            hint.Text = text;
            AutomationProperties.SetName(hint, text == TooSmallHint ? "选区过小，请拖出至少 360 × 280 的选区" :
                "拖动框出展台的位置和大小，松手打开");
            ApplyHintPalette();
        }
        WatchPalette(controls, ApplyHintPalette);
        var surface = new PlacementSurface();
        surface.StateChanged += state =>
        {
            var idle = state == DragState.Idle;
            standard.IsVisible = cancel.IsVisible = controls.IsHitTestVisible = idle;
            hintGroup.Margin = idle ? new Thickness(10, 0, 12, 0) : new Thickness(12, 9);
            UpdateHint(state == DragState.TooSmall ? TooSmallHint : PlacementHint);
        };
        surface.Selected += selection =>
        {
            if (!surface.MeetsMinimum(selection))
            {
                UpdateHint(TooSmallHint);
                return;
            }
            var start = surface.PointToScreen(selection.TopLeft);
            var end = surface.PointToScreen(selection.BottomRight);
            Confirm(new PixelRect(start, end));
        };
        Content = new Grid { Children = { surface, controls } };
        Opened += (_, _) => standard.Focus();
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            Close();
        }, RoutingStrategies.Tunnel);
        Closed += (_, _) => _result.TrySetResult(null);
    }

    private void Confirm(PixelRect bounds)
    {
        if (_confirmed) return;
        _confirmed = true;
        Title = LoadingHint;
        var badge = new Border
        {
            Width = 52, Height = 52, CornerRadius = new CornerRadius(18), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = BanbanClassroomStyle.Glyph("camera", 27, BanbanClassroomStyle.ActionBlue),
        };
        var progress = new ProgressBar
        {
            Width = 48, Height = 4, MinWidth = 0, ClipToBounds = true, Maximum = 100, Value = 42, CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Center, Focusable = false,
        };
        AutomationProperties.SetName(progress, LoadingHint);
        AutomationProperties.SetLiveSetting(progress, AutomationLiveSetting.Polite);
        var cancel = PlacementButton("取消");
        AutomationProperties.SetName(cancel, "取消打开展台");
        AutomationProperties.SetHelpText(cancel, LoadingHint);
        cancel.HorizontalAlignment = HorizontalAlignment.Center;
        cancel.Click += (_, _) => Close();
        var panel = new Border { Child = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Spacing = 10, Margin = new Thickness(12), Children = { badge, progress, cancel },
        } };
        WatchPalette(panel, () =>
        {
            var contrast = BanbanClassroomStyle.HighContrast;
            panel.Background = contrast ? BanbanClassroomStyle.DiscFill : IdleStage;
            badge.Background = contrast ? BanbanClassroomStyle.DiscFill : GlassFill;
            badge.BorderBrush = contrast ? BanbanClassroomStyle.Ink : GlassEdge;
            badge.BoxShadow = contrast ? default : GlassShadow;
            progress.Foreground = BanbanClassroomStyle.ActionBlue;
            progress.Background = contrast ? BanbanClassroomStyle.DiscFill : DesktopStyle.Brush("#C6DFF3");
            progress.IsIndeterminate = !contrast && DesktopStyle.AnimationsEnabled();
        });
        Content = panel;
        Width = bounds.Width / _scale;
        Height = bounds.Height / _scale;
        Position = bounds.Position;
        cancel.Focus(NavigationMethod.Tab);
        _result.TrySetResult(bounds);
    }

    private static Button PlacementButton(string label, bool primary = false)
    {
        var button = ClassroomStyle.Button(label, primary);
        button.MinHeight = button.MinWidth = 44;
        button.Padding = new Thickness(15, 8);
        button.FontSize = 15;
        button.CornerRadius = new CornerRadius(22);
        WatchPalette(button, () => button.Classes.Set("booth-contrast", BanbanClassroomStyle.HighContrast));
        return button;
    }

    private static void WatchPalette(Control control, Action update)
    {
        control.AttachedToVisualTree += (_, _) => { BanbanClassroomStyle.PaletteChanged += update; update(); };
        control.DetachedFromVisualTree += (_, _) => BanbanClassroomStyle.PaletteChanged -= update;
        update();
    }

    internal static PixelRect DefaultBounds(PixelRect area, double scale)
    {
        var width = Math.Min(area.Width, (int)Math.Round(580 * scale));
        var height = Math.Min(area.Height, (int)Math.Round(440 * scale));
        return new PixelRect(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);
    }

    private sealed class PlacementSurface : Control
    {
        private static readonly IBrush Shade = DesktopStyle.Brush("#50193C59");
        private static readonly IBrush SelectionFill = DesktopStyle.Brush("#0AEEF7FD");
        private static readonly Pen LightEdge = new(DesktopStyle.Brush("#D9F7FBFF"), 2);
        private static readonly Pen BlueEdge = new(BanbanClassroomStyle.ActionBlue, 1);
        private static readonly Pen SmallEdge = new(WarningInk, 1.5, DashStyle.Dash);
        private static readonly Pen CornerHalo = new(Brushes.White, 4, lineCap: PenLineCap.Round);
        private static readonly Pen CornerBlue = new(BanbanClassroomStyle.ActionBlue, 1.8, lineCap: PenLineCap.Round);
        private static readonly Pen ContrastUnderlay = new(BanbanClassroomStyle.DiscFill, 4);
        private static readonly Pen ContrastSmallEdge = new(BanbanClassroomStyle.Ink, 2, DashStyle.Dash);
        private static readonly Pen ContrastCorner = new(BanbanClassroomStyle.Ink, 2);
        private IPointer? _pointer;
        private Point _origin;
        private Rect _selection;
        private DragState _state;

        internal event Action<DragState>? StateChanged;
        internal event Action<Rect>? Selected;

        internal PlacementSurface()
        {
            Name = "VideoBoothPlacementSurface";
            Cursor = new Cursor(StandardCursorType.Cross);
            WatchPalette(this, InvalidateVisual);
        }

        public override void Render(DrawingContext context)
        {
            var size = Bounds.Size;
            var hasSelection = _selection.Width > 0 && _selection.Height > 0;
            var contrast = BanbanClassroomStyle.HighContrast;
            var shade = contrast ? BanbanClassroomStyle.DiscFill : Shade;
            using (context.PushOpacity(contrast ? .4 : 1))
            {
                if (!hasSelection) context.FillRectangle(shade, new Rect(size));
                else
                {
                    context.FillRectangle(shade, new Rect(0, 0, size.Width, _selection.Top));
                    context.FillRectangle(shade, new Rect(0, _selection.Bottom, size.Width, size.Height - _selection.Bottom));
                    context.FillRectangle(shade, new Rect(0, _selection.Top, _selection.Left, _selection.Height));
                    context.FillRectangle(shade, new Rect(_selection.Right, _selection.Top, size.Width - _selection.Right, _selection.Height));
                }
            }
            if (!hasSelection) return;
            context.DrawRectangle(contrast ? null : SelectionFill, contrast ? ContrastUnderlay : LightEdge, _selection);
            var tooSmall = _state == DragState.TooSmall;
            var edge = tooSmall ? (contrast ? ContrastSmallEdge : SmallEdge) : contrast ? ContrastCorner : BlueEdge;
            context.DrawRectangle(null, edge, _selection);
            if (tooSmall) return;

            var halo = contrast ? ContrastUnderlay : CornerHalo;
            var marker = contrast ? ContrastCorner : CornerBlue;
            const double length = 15;
            DrawCorner(_selection.TopLeft, length, length);
            DrawCorner(_selection.TopRight, -length, length);
            DrawCorner(_selection.BottomLeft, length, -length);
            DrawCorner(_selection.BottomRight, -length, -length);

            void DrawCorner(Point anchor, double x, double y)
            {
                var horizontal = new Point(anchor.X + x, anchor.Y);
                var vertical = new Point(anchor.X, anchor.Y + y);
                context.DrawLine(halo, anchor, horizontal);
                context.DrawLine(halo, anchor, vertical);
                context.DrawLine(marker, anchor, horizontal);
                context.DrawLine(marker, anchor, vertical);
            }
        }

        protected override void OnPointerPressed(PointerPressedEventArgs args)
        {
            base.OnPointerPressed(args);
            if (_pointer is not null || !args.Pointer.IsPrimary ||
                (args.Pointer.Type != PointerType.Touch && !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed)) return;
            _origin = Clamp(args.GetPosition(this));
            _pointer = args.Pointer;
            args.Pointer.Capture(this);
            SetState(DragState.Selecting);
            args.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs args)
        {
            base.OnPointerMoved(args);
            if (args.Pointer != _pointer) return;
            UpdateSelection(args.GetPosition(this));
            args.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs args)
        {
            base.OnPointerReleased(args);
            if (args.Pointer != _pointer || (args.Pointer.Type == PointerType.Mouse && args.InitialPressMouseButton != MouseButton.Left)) return;
            UpdateSelection(args.GetPosition(this));
            var selection = _selection;
            EndDrag();
            args.Handled = true;
            if (selection.Width >= 6 || selection.Height >= 6) Selected?.Invoke(selection);
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs args)
        {
            base.OnPointerCaptureLost(args);
            if (args.Pointer == _pointer) EndDrag();
        }

        private Point Clamp(Point point) => new(Math.Clamp(point.X, 0, Bounds.Width), Math.Clamp(point.Y, 0, Bounds.Height));

        internal bool MeetsMinimum(Rect selection) => selection.Width >= Math.Min(MinimumWidth, Bounds.Width) &&
            selection.Height >= Math.Min(MinimumHeight, Bounds.Height);

        private void SetState(DragState state)
        {
            if (_state == state) return;
            _state = state;
            StateChanged?.Invoke(state);
        }

        private void UpdateSelection(Point position)
        {
            var end = Clamp(position);
            _selection = new Rect(Math.Min(_origin.X, end.X), Math.Min(_origin.Y, end.Y),
                Math.Abs(end.X - _origin.X), Math.Abs(end.Y - _origin.Y));
            SetState(MeetsMinimum(_selection) ? DragState.Selecting : DragState.TooSmall);
            InvalidateVisual();
        }

        private void EndDrag()
        {
            var pointer = _pointer;
            _pointer = null;
            if (pointer?.Captured == this) pointer.Capture(null);
            _selection = default;
            SetState(DragState.Idle);
            InvalidateVisual();
        }
    }
}
