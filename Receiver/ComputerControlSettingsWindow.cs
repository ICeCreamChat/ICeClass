using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace ICeClass.Receiver;

internal sealed class ComputerControlSettingsWindow : Window
{
    internal ComputerControlSettingsWindow(ClassroomAgentService agent, ReceiverConfig? binding, ClassroomAgentPolicy? initialPolicy = null, Func<Task>? stopTask = null)
    {
        ClassroomStyle.Apply(this); Title = "班班电脑控制 · ICeClass 班伴";
        Icon = new WindowIcon(AppIconFactory.CreateStream());
        Width = 700; Height = 760; MinWidth = 440; MinHeight = 400;
        Background = DesktopStyle.Brush("#F5F7FB");
        DesktopStyle.KeepWindowInWorkingArea(this); WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var policy = initialPolicy ?? agent.LoadLocalPolicy();
        var hasBinding = ClassroomAgentPolicy.BindingKey(binding) is not null;
        var wasEnabled = policy.HasConsent(binding) && policy.Enabled;
        CheckBox Permission(string name, string text, bool granted)
        {
            var box = new CheckBox { Name = name, Content = ClassroomStyle.Text(text), IsChecked = granted };
            AutomationProperties.SetName(box, text);
            return box;
        }
        var enabled = Permission("EnableComputerControl", "允许本班教师查看本机所选应用和文件夹", wasEnabled);
        enabled.IsEnabled = hasBinding;
        var interaction = Permission("AllowInteraction", "允许打开课件、操作应用与填写内容", wasEnabled && policy.AllowInteraction);
        var capture = Permission("AllowWindowCapture", "允许班班请求共享窗口画面", wasEnabled && policy.AllowWindowCapture);
        var allFolders = Permission("AllowAllFolders", "允许访问本机所有文件夹", wasEnabled && policy.AllowAllFolders);
        var status = ClassroomStyle.Text(agent.Status, 14);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var stop = ClassroomStyle.Button("立即停止电脑操作");
        stop.Classes.Add("native-stop");
        async Task StopTask()
        {
            stop.IsEnabled = false; stop.Content = "正在停止…";
            try { if (stopTask is not null) await stopTask(); else agent.Stop(); }
            finally { status.Text = agent.Status; stop.Content = "立即停止电脑操作"; stop.IsEnabled = true; }
        }
        stop.Click += async (_, _) => await StopTask();
        var error = ClassroomStyle.Caption("");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        var className = string.IsNullOrWhiteSpace(binding?.ClassName) ? "当前班级" : binding.ClassName;
        var bindingHint = hasBinding ? $"授权对象为「{className}」。更换绑定后需重新授权。" : "请先绑定教室，再授权班班电脑控制。";
        var body = new StackPanel { Spacing = 18, Children = { ClassroomStyle.Title("班班电脑控制"),
            ClassroomStyle.SettingsSection("本机权限", new StackPanel { Spacing = 8, Children = { ClassroomStyle.Caption(bindingHint), enabled, interaction, capture,
                ClassroomStyle.Caption("每次共享画面或执行视觉操作，都要在这台电脑上同意。保存权限设置会停止正在进行的电脑操作。"), stop, status } }) } };
        if (binding is not null && agent.HasBoothReviewConsent(binding))
        {
            var revokeReview = ClassroomStyle.Button("撤销展台 PPT 对照授权");
            var reviewStatus = ClassroomStyle.Caption("视频展台可在 AI 点评时读取所选课件程序的放映页。");
            AutomationProperties.SetLiveSetting(reviewStatus, AutomationLiveSetting.Polite);
            revokeReview.Click += (_, _) =>
            {
                try
                {
                    agent.RevokeBoothReview(binding);
                    revokeReview.IsEnabled = false;
                    reviewStatus.Text = "已撤销展台 PPT 对照授权。";
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                { reviewStatus.Text = "暂时无法保存，请重试。"; }
            };
            body.Children.Add(ClassroomStyle.SettingsSection("视频展台", new StackPanel { Spacing = 8, Children = { reviewStatus, revokeReview } }));
        }
        var apps = new StackPanel { Spacing = 8 };
        var discovered = new StackPanel { Spacing = 8 };
        var candidates = policy.Available(binding).Where(a => ClassroomAgentPolicy.CanAuthorizeApplication(a.Path)).ToArray();
        var folders = new StackPanel { Spacing = 8 };
        void RenderApps()
        {
            apps.Children.Clear();
            foreach (var path in policy.Applications.ToArray())
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                row.Children.Add(ClassroomStyle.Text(ClassroomAgentPolicy.CanAuthorizeApplication(path) ? path : path + "（不可用）", 14));
                var remove = ClassroomStyle.Button("移除"); remove.Margin = new Thickness(8, 0, 0, 0);
                AutomationProperties.SetName(remove, "移除应用 " + Path.GetFileName(path));
                remove.Click += (_, _) => { policy.Applications.Remove(path); RenderApps(); };
                Grid.SetColumn(remove, 1); row.Children.Add(remove);
                apps.Children.Add(row);
            }
            if (apps.Children.Count == 0) apps.Children.Add(ClassroomStyle.Caption("尚未选择应用。"));
            discovered.Children.Clear();
            foreach (var app in candidates.Where(a => !policy.Applications.Contains(a.Path, StringComparer.OrdinalIgnoreCase)))
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                row.Children.Add(new StackPanel { Spacing = 3, Children = { ClassroomStyle.Text(app.Name, 14, true), ClassroomStyle.Caption(app.Path) } });
                var add = ClassroomStyle.Button("允许"); add.Margin = new Thickness(8, 0, 0, 0);
                AutomationProperties.SetName(add, "允许应用 " + app.Name);
                add.Click += (_, _) => AddApplication(app.Path);
                Grid.SetColumn(add, 1); row.Children.Add(add);
                discovered.Children.Add(row);
            }
            if (discovered.Children.Count == 0) discovered.Children.Add(ClassroomStyle.Caption("没有其他已识别的应用。"));
        }
        void AddApplication(string path)
        {
            if (!ClassroomAgentPolicy.CanAuthorizeApplication(path)) { error.Text = "请选择可授权的本机应用。"; return; }
            var full = ClassroomAgentPolicy.ApplicationPath(path);
            if (policy.Applications.Contains(full, StringComparer.OrdinalIgnoreCase)) return;
            if (policy.Applications.Count >= 100) { error.Text = "最多可选择 100 个应用。"; return; }
            error.Text = "";
            policy.Applications.Add(full);
            RenderApps();
        }
        void RenderFolders()
        {
            folders.Children.Clear();
            foreach (var folder in policy.Folders.ToArray())
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                row.Children.Add(ClassroomStyle.Text(folder, 14));
                var remove = ClassroomStyle.Button("移除"); remove.Margin = new Thickness(8, 0, 0, 0);
                AutomationProperties.SetName(remove, "移除文件夹 " + folder);
                remove.Click += (_, _) => { policy.Folders.Remove(folder); RenderFolders(); };
                Grid.SetColumn(remove, 1); row.Children.Add(remove); folders.Children.Add(row);
            }
            if (folders.Children.Count == 0) folders.Children.Add(ClassroomStyle.Caption("尚未选择文件夹。"));
        }
        var addApp = ClassroomStyle.Button("添加应用"); addApp.HorizontalAlignment = HorizontalAlignment.Left;
        addApp.Click += async (_, _) =>
        {
            try
            {
                var selected = await StorageProvider.OpenFilePickerAsync(new() { Title = "选择允许的应用", AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("Windows 应用") { Patterns = ["*.exe"] }] });
                var path = selected.FirstOrDefault()?.TryGetLocalPath();
                if (path is not null) AddApplication(path);
            }
            catch (Exception exception) { error.Text = exception.Message; }
        };
        var addFolder = ClassroomStyle.Button("选择文件夹"); addFolder.HorizontalAlignment = HorizontalAlignment.Left;
        addFolder.Click += async (_, _) =>
        {
            try
            {
                var selected = await StorageProvider.OpenFolderPickerAsync(new() { Title = "允许班班访问的文件夹", AllowMultiple = false });
                var path = selected.FirstOrDefault()?.TryGetLocalPath();
                if (path is null) return;
                if (!ClassroomAgentPolicy.SafeLocalPath(path, true, out var folder)) { error.Text = "请选择本机的普通文件夹。"; return; }
                if (policy.Folders.Contains(folder, StringComparer.Ordinal)) return;
                if (policy.Folders.Count >= 30) { error.Text = "最多可选择 30 个文件夹。"; return; }
                error.Text = "";
                policy.Folders.Add(folder);
                RenderFolders();
            }
            catch (Exception exception) { error.Text = exception.Message; }
        };
        RenderApps(); RenderFolders();
        var appDetails = new Expander { Header = "选用已识别的应用", Content = discovered, HorizontalAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(ClassroomStyle.SettingsSection("允许的应用", new StackPanel { Spacing = 12, Children = { apps, appDetails, addApp } }));
        var selectedFolders = new StackPanel { Spacing = 12, Children = { folders, addFolder } };
        var folderHint = ClassroomStyle.Caption("");
        void RenderAccess()
        {
            selectedFolders.IsVisible = allFolders.IsChecked != true;
            folderHint.Text = allFolders.IsChecked == true ? "使用当前 Windows 账号权限，可访问桌面、下载和各磁盘文件夹。" : "只访问下方选择的文件夹及其子文件夹。";
        }
        allFolders.IsCheckedChanged += (_, _) => RenderAccess();
        void RenderPermissions()
        {
            var active = enabled.IsChecked == true;
            interaction.IsEnabled = capture.IsEnabled = allFolders.IsEnabled = active;
            if (!active) interaction.IsChecked = capture.IsChecked = allFolders.IsChecked = false;
        }
        enabled.IsCheckedChanged += (_, _) => RenderPermissions();
        RenderPermissions();
        RenderAccess();
        body.Children.Add(ClassroomStyle.SettingsSection("文件访问", new StackPanel { Spacing = 12, Children = { allFolders, folderHint, selectedFolders } }));
        body.Children.Add(error);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        root.Children.Add(new ScrollViewer { Content = new Border { Padding = new Thickness(24), Child = body }, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var cancel = ClassroomStyle.Button("取消"); cancel.IsCancel = true; cancel.HorizontalAlignment = HorizontalAlignment.Left; cancel.Click += (_, _) => Close(); footer.Children.Add(cancel);
        var save = ClassroomStyle.Button("保存本机设置", true); Grid.SetColumn(save, 1); footer.Children.Add(save);
        save.Click += (_, _) =>
        {
            try
            {
                policy.Enabled = enabled.IsChecked == true;
                policy.AllowInteraction = interaction.IsChecked == true;
                policy.AllowAllFolders = allFolders.IsChecked == true;
                policy.AllowWindowCapture = capture.IsChecked == true;
                agent.SaveLocalPolicy(policy, binding);
                Close();
            }
            catch (Exception exception) { error.Text = "保存失败：" + exception.Message; }
        };
        var footerBox = DesktopStyle.DialogFooter(footer);
        Grid.SetRow(footerBox, 1); root.Children.Add(footerBox); Content = root;
        void Update(string text) => Dispatcher.UIThread.Post(() => status.Text = text);
        agent.StatusChanged += Update;
        Closed += (_, _) => agent.StatusChanged -= Update;
    }
}
