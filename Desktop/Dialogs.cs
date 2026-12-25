using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Automation;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ICeClass.Receiver;
using ICeClass.Updates;

namespace ICeClass.Desktop;

internal static class Dialogs
{
    internal static Button Button(string text, bool primary = false)
    {
        var button = DesktopStyle.Button(text, primary); button.FontSize = 16; button.MinHeight = 44; return button;
    }
    internal static Window Window(string title, double width = 480)
    {
        var window = new Window { Title = title, Width = width, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = DesktopStyle.Brush("#F5F8FC"), Icon = new WindowIcon(AppIconFactory.CreateStream()) };
        TeacherStyle.Apply(window);
        window.KeyDown += (_, args) => { if (args.Key == Key.Escape) { args.Handled = true; window.Close(); } };
        return window;
    }
    internal static async Task<bool> Confirm(Window owner, string title, string message, string action)
    {
        return await CreateConfirmation(title, message, action).ShowDialog<bool>(owner);
    }
    internal static Window CreateConfirmation(string title, string message, string action)
    {
        var window = Window(title); var cancel = Button("取消"); var accept = Button(action, true);
        cancel.IsCancel = true;
        cancel.Click += (_, _) => window.Close(false); accept.Click += (_, _) => window.Close(true);
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,10,*") };
        buttons.Children.Add(cancel); Grid.SetColumn(accept, 2); buttons.Children.Add(accept);
        window.Content = new StackPanel { Margin = new Thickness(24, 20), Spacing = 16,
            Children = { DesktopStyle.Text(title, 20, true), DesktopStyle.Text(message, 14, muted: true), buttons } };
        window.Opened += (_, _) => cancel.Focus(); return window;
    }
    internal static async Task Message(Window owner, string title, string message)
    {
        await CreateMessage(title, message).ShowDialog(owner);
    }
    internal static Window CreateMessage(string title, string message)
    {
        var window = Window(title); var done = Button("知道了", true); done.Click += (_, _) => window.Close();
        done.IsCancel = true; done.IsDefault = true;
        window.Content = new StackPanel { Margin = new Thickness(24, 20), Spacing = 16, Children = { DesktopStyle.Text(title, 20, true), DesktopStyle.Text(message, 14, muted: true), done } };
        return window;
    }
}

internal sealed class SettingsWindow : Window
{
    internal Func<Func<Task>, Task>? ExitForMaintenance { get; set; }
    private readonly Control _voiceResources;
    internal void RevealVoiceResources() => Dispatcher.UIThread.Post(() => _voiceResources.BringIntoView(), DispatcherPriority.Loaded);

    internal SettingsWindow(DesktopSettings current, VoicePreparation preparation)
    {
        Title = "桌面设置"; Width = 520; Height = 480; MinWidth = 380; MinHeight = 400; CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; Background = DesktopStyle.Brush("#F5F8FC"); Icon = new WindowIcon(AppIconFactory.CreateStream());
        DesktopStyle.KeepWindowInWorkingArea(this);
        TeacherStyle.Apply(this);
        var endpoint = new TextBox { Text = current.Endpoint, Watermark = DesktopSettings.DefaultEndpoint, FontSize = 16 };
        AutomationProperties.SetName(endpoint, "学校平台地址");
        var tray = new CheckBox { Content = "关闭窗口后收起到托盘", IsChecked = current.CloseToTray, FontSize = 14 };
        var error = DesktopStyle.Text("", 13); error.Foreground = DesktopStyle.Brush("#AC3D32"); error.IsVisible = false;
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        var cancel = Dialogs.Button("取消"); var save = Dialogs.Button("保存设置", true);
        cancel.IsCancel = true;
        KeyDown += (_, args) => { if (args.Key == Key.Escape) { args.Handled = true; Close(null); } };
        cancel.Click += (_, _) => Close(null);
        save.Click += (_, _) =>
        {
            try { Close(new DesktopSettings { Endpoint = DesktopSettings.NormalizeEndpoint(endpoint.Text ?? ""), CloseToTray = tray.IsChecked == true }); }
            catch (ArgumentException invalid) { error.Text = invalid.Message; error.IsVisible = true; endpoint.Focus(); }
        };
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,10,*") };
        buttons.Children.Add(cancel); Grid.SetColumn(save, 2); buttons.Children.Add(save);
        var platform = new StackPanel { Spacing = 6, Children = { DesktopStyle.Text("学校平台地址", 14, true), endpoint,
            DesktopStyle.Text("填写学校工作台的网址，通常无需修改。班班的 API 地址和密钥请在班班的连接设置中填写。", 13, muted: true), error } };
        var behavior = new StackPanel { Spacing = 6, Children = { DesktopStyle.Text("窗口行为", 14, true), tray,
            DesktopStyle.Text("收起后，可从桌面图标或托盘重新打开。需要结束程序时，请在托盘菜单选择“退出 ICeClass 班伴 · 教师端”。", 13, muted: true) } };
        Action<VoicePreparationState> updateVoiceStatus;
        var resources = new VoiceResourcesView();
        resources.DownloadRequested += async () => await preparation.DownloadAsync();
        _voiceResources = resources;
        updateVoiceStatus = resources.SetState;
        updateVoiceStatus(preparation.Current);
        preparation.Changed += updateVoiceStatus;
        Closed += (_, _) => preparation.Changed -= updateVoiceStatus;
        var voice = new StackPanel { Spacing = 6, Children = { DesktopStyle.Text("语音资源", 14, true), _voiceResources } };
        var manage = Dialogs.Button("重置与卸载");
        manage.HorizontalAlignment = HorizontalAlignment.Left;
        var preview = Program.Options?.Review != false || Environment.GetEnvironmentVariable("ICECLASS_ACCEPTANCE_PROFILE") == "1";
        var maintenance = new StackPanel { Spacing = 8, Children = {
            DesktopStyle.Text("本机维护", 14, true),
            DesktopStyle.Text(preview ? "只读预览，不会更改本机资料。" : "正常更新无需卸载。", 13, muted: true), manage } };
        var form = new StackPanel { Spacing = 14, Children = { DesktopStyle.Card(platform, 14), DesktopStyle.Card(voice, 14),
            DesktopStyle.Card(behavior, 14), DesktopStyle.Card(maintenance, 14) } };
        if (preview && Maintenance.MaintenancePanel.PreviewRequested)
            platform.IsEnabled = voice.IsEnabled = behavior.IsEnabled = save.IsEnabled = false;
        var heading = new StackPanel { Spacing = 4, Children = { DesktopStyle.Text("桌面设置", 20, true), DesktopStyle.Text("仅影响这台电脑上的教师端。", 13, muted: true) } };
        var layout = new Grid { Margin = new Thickness(24, 20), RowDefinitions = new RowDefinitions("Auto,14,*") };
        layout.Children.Add(heading);
        var scroll = new ScrollViewer { Content = form, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 2); layout.Children.Add(scroll);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        root.Children.Add(layout);
        var footer = DesktopStyle.DialogFooter(buttons);
        Grid.SetRow(footer, 1); root.Children.Add(footer);
        Content = Maintenance.MaintenancePanel.Attach(this, root, manage, preview,
            prepare => ExitForMaintenance?.Invoke(prepare) ?? Task.CompletedTask);
    }
}
