using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ICeClass.Receiver;
using static ICeClass.Receiver.DesktopStyle;

namespace ICeClass.Maintenance;

// Both settings windows keep their form, draft values and scroll position while this page is open.
internal sealed class MaintenancePanel : Grid
{
    private readonly bool _preview;
    private readonly Func<Func<Task>, Task> _exit;
    private readonly Action _leave;
    private Discovery? _source;
    private readonly StackPanel _list = new() { Spacing = 12 };
    private readonly StackPanel _review = new() { Spacing = 14, IsVisible = false };
    private readonly TextBlock _status = Text("", 15, muted: true);
    private readonly Button _refresh = Link("重新检测");
    private readonly Button _more = Link("其他操作");
    private readonly Button _back = Button("返回设置");
    private readonly Button _next = Button("彻底卸载", true);
    private readonly Button _confirm = Button("确认卸载");
    private readonly MenuFlyout _menu = new();
    private readonly CheckBox[] _rows = [new(), new()];
    private MaintenanceRequest? _pending;
    private bool _busy, _scanning;

    internal static bool PreviewRequested => Environment.GetEnvironmentVariable("ICECLASS_ACCEPTANCE_PROFILE") == "1" &&
        Environment.GetCommandLineArgs().Contains("--maintenance-preview");

    internal static Control Attach(Window owner, Control settings, Button entry, bool preview,
        Func<Func<Task>, Task> exit, Func<bool>? ready = null)
    {
        var host = new Grid { Children = { settings } };
        MaintenancePanel? page = null;
        void Leave()
        {
            host.Children.Remove(page!);
            page = null;
            settings.IsVisible = true;
            entry.Focus();
        }
        async Task OpenAsync()
        {
            if (page != null || ready?.Invoke() == false) return;
            page = new MaintenancePanel(preview, exit, Leave);
            settings.IsVisible = false;
            host.Children.Add(page);
            page._back.Focus();
            await page.ScanAsync();
        }
        entry.Click += async (_, _) => await OpenAsync();
        if (preview && PreviewRequested) owner.Opened += async (_, _) => await OpenAsync();
        owner.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (page == null || e.Key != Key.Escape || page._menu.IsOpen) return;
            e.Handled = true;
            page.Back();
        }, RoutingStrategies.Tunnel);
        owner.Closing += (_, e) =>
        {
            if (page?._busy == true && e.CloseReason == WindowCloseReason.WindowClosing) e.Cancel = true;
        };
        return host;
    }

    private static Button Link(string text)
    {
        var link = Button(text);
        link.Classes.Add("native-document");
        link.Padding = new Thickness(8, 6);
        link.Foreground = Brush("#075CAD");
        link.ContentTemplate = new FuncDataTemplate<string>((label, _) =>
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            if (label == "重新检测")
                line.Children.Add(new PathIcon { Width = 15, Height = 15, Foreground = link.Foreground,
                    Data = Geometry.Parse("M20 4v6h-6v-2h3.5A7 7 0 1 0 19 14h2A9 9 0 1 1 18 5.3V4Z") });
            line.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            if (label == "其他操作")
                line.Children.Add(new PathIcon { Width = 12, Height = 7, Foreground = link.Foreground,
                    Data = Geometry.Parse("M0 1.5 L1.5 0 L7 5.5 L12.5 0 L14 1.5 L7 8.5Z") });
            return line;
        });
        return link;
    }

    private MaintenancePanel(bool preview, Func<Func<Task>, Task> exit, Action leave)
    {
        _preview = preview;
        _exit = exit;
        _leave = leave;
        RowDefinitions = new RowDefinitions("*,Auto");
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var title = Text("重置与卸载", 22, true);
        title.VerticalAlignment = VerticalAlignment.Center;
        heading.Children.Add(title);
        SetColumn(_refresh, 1); heading.Children.Add(_refresh);
        _refresh.Click += async (_, _) => await ScanAsync();
        _list.Children.Add(heading);
        foreach (var row in _rows)
        {
            row.HorizontalAlignment = HorizontalAlignment.Stretch;
            row.IsCheckedChanged += (_, _) => { if (!_scanning) UpdateActions(); };
            _list.Children.Add(row);
        }
        _status.Foreground = Brush("#3E5B72");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        var note = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var info = Text("\uE946", 16);
        info.FontFamily = new FontFamily("Segoe MDL2 Assets");
        info.Foreground = _status.Foreground;
        info.Margin = new Thickness(0, 0, 10, 0);
        SetColumn(_status, 1);
        note.Children.Add(info); note.Children.Add(_status);
        _status.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) note.IsVisible = !string.IsNullOrEmpty(_status.Text); };
        var body = new StackPanel { Spacing = 15, MaxWidth = 656, Margin = new Thickness(24, 20),
            VerticalAlignment = VerticalAlignment.Center, Children = { _list, _review, note } };
        Children.Add(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });

        void Item(string title, Operation? mode)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) => Review(mode);
            _menu.Items.Add(item);
        }
        Item("重置，保留程序", Operation.Reset);
        Item("卸载，保留资料", Operation.KeepData);
        _menu.Items.Add(new Separator());
        Item("查看详情", null);
        _menu.Placement = PlacementMode.TopEdgeAlignedLeft;
        _more.HorizontalAlignment = HorizontalAlignment.Left;
        _more.Click += (_, _) =>
        {
            if (_next.IsEnabled && Selected.All(c => c.Installed)) _menu.ShowAt(_more);
            else Review(null);
        };
        _next.Click += (_, _) => Review(Operation.Uninstall);
        _back.Click += (_, _) => Back();
        _confirm.IsVisible = false;
        _confirm.Classes.Add("native-stop");
        _confirm.Click += async (_, _) => await ConfirmAsync();
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), MaxWidth = 656 };
        actions.Children.Add(_more);
        foreach (var button in new[] { _back, _next, _confirm })
        {
            button.Padding = new Thickness(13, 8);
            button.MinHeight = 44;
            button.MinWidth = 96;
            if (button != _back) button.Margin = new Thickness(10, 0, 0, 0);
            SetColumn(button, button == _back ? 1 : 2);
            actions.Children.Add(button);
        }
        var footer = DialogFooter(actions, 16);
        footer.Padding = new Thickness(16, 13);
        SizeChanged += (_, _) =>
        {
            _next.MinWidth = _confirm.MinWidth = Bounds.Width >= 460 ? 128 : 96;
            _back.MinWidth = Bounds.Width >= 460 ? 106 : 96;
        };
        SetRow(footer, 1); Children.Add(footer);
    }

    private Client[] Selected => _rows.Where(r => r.IsEnabled && r.IsChecked == true).Select(r => (Client)r.Tag!).ToArray();

    private static Bitmap LoadIcon(bool teacher)
    {
        using var stream = teacher == ClientMaintenance.Teacher ? AppIconFactory.CreateBitmapStream()
            : typeof(MaintenancePanel).Assembly.GetManifestResourceStream("ICeClass.Maintenance.Other." + (teacher ? "png" : "webp"))!;
        return Bitmap.DecodeToWidth(stream, 128);
    }

    private static readonly Lazy<Bitmap>[] Icons = [new(() => LoadIcon(false)), new(() => LoadIcon(true))];

    private static void Bind(CheckBox row, Client client, bool selected)
    {
        row.Tag = client;
        row.IsEnabled = client.Found;
        row.IsChecked = selected;
        string summary = MaintenanceRequest.Summary(client);
        AutomationProperties.SetName(row, client.Title + "，" + summary);
        AutomationProperties.SetHelpText(row, MaintenanceRequest.Description(client));
        row.Template = new FuncControlTemplate<CheckBox>((box, _) =>
        {
            var icon = new Image { Source = Icons[client.IsTeacher ? 1 : 0].Value, Width = 52, Height = 52 };
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0),
                Children = { Text(client.Title, 18, true), Text(summary, 15, muted: true) } };
            var tick = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M 1,6 L 5,10 L 13,2"),
                Stroke = Brushes.White, StrokeThickness = 2, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Width = 14, Height = 12 };
            var square = new Border { CornerRadius = new CornerRadius(5), Width = 22, Height = 22,
                VerticalAlignment = VerticalAlignment.Center, Child = tick, IsVisible = client.Found,
                BorderThickness = new Thickness(1) };
            SetColumn(words, 1); SetColumn(square, 2);
            var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Children = { icon, words, square } };
            var card = Pane(layout);
            card.CornerRadius = new CornerRadius(23);
            card.MinHeight = 90;
            card.BorderThickness = new Thickness(2);
            void Paint()
            {
                var active = box.IsChecked == true;
                tick.IsVisible = active;
                square.Background = active ? Brush("#075CAD") : Brushes.White;
                square.BorderBrush = active ? square.Background : Brush("#8197AE");
                card.BorderBrush = box.IsFocused ? Brush("#144978") : active ? Brush("#1179D9") :
                    box.IsPointerOver && box.IsEnabled ? Brush("#6CA7DA") : Brushes.Transparent;
            }
            void PaintChange(object? sender, AvaloniaPropertyChangedEventArgs change)
            {
                if (change.Property == ToggleButton.IsCheckedProperty || change.Property == IsFocusedProperty ||
                    change.Property == IsPointerOverProperty) Paint();
            }
            card.AttachedToVisualTree += (_, _) => { box.PropertyChanged += PaintChange; Paint(); };
            card.DetachedFromVisualTree += (_, _) => box.PropertyChanged -= PaintChange;
            Paint();
            return card;
        });
    }

    private static Border Pane(Control content)
    {
        var card = Card(content, 16);
        // The existing glass host paints the edge. Skip the extra shadow layer at fractional DPI.
        card.BoxShadow = default;
        return card;
    }

    private static Client[] Samples()
    {
        // An acceptance session never reads or targets the user's real installation.
        var version = typeof(MaintenancePanel).Assembly.GetName().Version!.ToString(3);
        return new[] { false, true }.Select(teacher =>
        {
            var current = teacher == ClientMaintenance.Teacher;
            var c = new Client(teacher) { Preferred = current, Running = current, Version = version,
                Profile = teacher ? "登录资料目录、设置" : "教室绑定文件、设置" };
            c.Programs.Add(Path.Combine(@"C:\班伴示例", c.Title, WindowsInstall.ProgramName(teacher)));
            return c;
        }).ToArray();
    }

    private async Task ScanAsync(string? result = null)
    {
        if (_scanning || _busy) return;
        _scanning = true;
        _refresh.IsEnabled = _more.IsVisible = _next.IsEnabled = false;
        _status.Text = "正在检测本机客户端…";
        foreach (var row in _rows) row.IsEnabled = false;
        try
        {
            var clients = _preview ? Samples() : await Task.Run(() => (_source ??= ClientMaintenance.Detect()).Scan());
            var current = clients.FirstOrDefault(c => c.Preferred);
            for (int i = 0; i < clients.Length; i++) Bind(_rows[i], clients[i], clients[i] == current);
            UpdateActions();
            if (result != null) _status.Text = result;
        }
        catch (Exception e) { _status.Text = "检测未完成。" + e.Message; }
        finally { _scanning = false; _refresh.IsEnabled = true; }
    }

    private void UpdateActions()
    {
        var selection = Selected;
        var any = selection.Length > 0;
        var blocked = selection.FirstOrDefault(c => c.IsTeacher != ClientMaintenance.Teacher && c.Running);
        _next.IsEnabled = any && blocked == null;
        _next.Content = any && selection.All(c => !c.Installed) ? "清除残留" : "彻底卸载";
        _more.IsVisible = any;
        _more.Content = selection.All(c => c.Installed) && blocked == null ? "其他操作" : "查看详情";
        _status.Text = !any ? _rows.Any(r => r.IsEnabled) ? "请选择客户端。" : "未找到客户端，请重新检测。" :
            blocked != null ? $"请先从托盘退出{blocked.Title}，再重新检测。" :
            _preview ? "只读预览，使用示例资料。" : _source!.Incomplete ? "已跳过无法核实的位置，请核对详情。" :
            selection.All(c => !c.Installed) ? "只清理本机，所选残留将永久删除。" :
            "只清理本机，未同步的记录将永久删除。";
    }

    private void Back()
    {
        if (_busy) return;
        if (!_review.IsVisible) { _leave(); return; }
        _pending = null;
        _review.IsVisible = _confirm.IsVisible = false;
        _list.IsVisible = _next.IsVisible = true;
        _back.Content = "返回设置";
        UpdateActions();
        _back.Focus();
    }

    private void Review(Operation? mode)
    {
        var selection = Selected;
        if (_busy || _scanning || !_list.IsVisible || selection.Length == 0 || (mode != null && !_next.IsEnabled)) return;
        var remnants = selection.All(c => !c.Installed);
        _pending = mode.HasValue ? new MaintenanceRequest(selection, mode.Value) : null;
        _review.Children.Clear();
        _review.Children.Add(Text(MaintenanceRequest.ActionName(mode, remnants), 22, true));
        _review.Children.Add(Text(MaintenanceRequest.Effect(mode, remnants), 15));
        foreach (var client in selection)
        {
            var details = new SelectableTextBlock { Text = MaintenanceRequest.Description(client, mode),
                FontSize = 15, TextWrapping = TextWrapping.Wrap, Foreground = Brush("#3E5B72") };
            _review.Children.Add(Pane(new StackPanel { Spacing = 6, Children = { Text(client.Title, 17, true), details } }));
        }
        _list.IsVisible = _next.IsVisible = _more.IsVisible = false;
        _review.IsVisible = true;
        _back.Content = mode.HasValue ? "取消" : "返回";
        _confirm.IsVisible = mode.HasValue;
        if (mode.HasValue) _confirm.Content = MaintenanceRequest.ConfirmText(mode.Value, remnants);
        _confirm.IsEnabled = !_preview;
        _status.Text = _preview ? "只读预览，确认操作已停用。" :
            mode != null && selection.Any(c => c.IsTeacher == ClientMaintenance.Teacher)
                ? "确认后将退出" + WindowsInstall.Name(ClientMaintenance.Teacher) + "，请先保存工作。" : "";
        _back.Focus();
    }

    private async Task ConfirmAsync()
    {
        if (_busy || _preview || _pending is not { } request) return;
        _busy = true;
        _back.IsEnabled = _confirm.IsEnabled = false;
        _status.Text = "正在核对本机资料…";
        string? message = null;
        try
        {
            if (request.Clients.Any(c => c.IsTeacher == ClientMaintenance.Teacher))
            {
                var handedOff = false;
                await _exit(async () => { await ClientMaintenance.HandOffAsync(request); handedOff = true; });
                if (handedOff) return;
                message = "已取消，未执行清理。";
            }
            else
            {
                await Task.Run(() => request.Apply(_source!));
                message = "已完成所选操作。";
            }
        }
        catch (Exception e) { message = "操作未完成。" + e.Message; }
        finally { _busy = false; _back.IsEnabled = true; }
        if (TopLevel.GetTopLevel(this) == null) return;
        Back();
        await ScanAsync(message);
    }
}
