using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using ICeClass.Maintenance;

internal static class MaintenancePanelChecks
{
    internal static async Task Run(Window owner, Button entry, bool teacher, string output, Action<bool, string> check)
    {
        var lifetime = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var before = lifetime.Windows.ToArray();
        var width = (int)owner.Bounds.Width;
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Escape() => owner.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        Click(entry);
        await Task.Delay(130);
        var page = owner.GetVisualDescendants().OfType<MaintenancePanel>().Single();
        IEnumerable<T> Visible<T>() where T : Control => page.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
        Button Action(string title) => Visible<Button>().Single(b => b.Content as string == title);
        async Task Capture(string name)
        {
            await Task.Delay(95);
            owner.UpdateLayout();
            check(lifetime.Windows.SequenceEqual(before) && TopLevel.GetTopLevel(page) == owner,
                $"{name}/{width}: stays inside the original settings window");
            foreach (var button in Visible<Button>().Where(b => b.Content is string))
            {
                var label = button.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == (string)button.Content!);
                var p = button.TranslatePoint(default, page)!.Value;
                check(p.X >= 0 && p.X + button.Bounds.Width <= page.Bounds.Width + 1 &&
                    label.TextLayout.WidthIncludingTrailingWhitespace < label.Bounds.Width + 1 && label.TextLayout.TextLines.Count == 1,
                    $"{name}/{width}: {button.Content} fits");
            }
            if (Environment.GetEnvironmentVariable("ICECLASS_CAPTURE_UI") != "1") return;
            var root = (Control)owner.Content!;
            foreach (var scale in new[] { 1d, 1.5 })
            {
                using var bitmap = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(root.Bounds.Width * scale),
                    (int)Math.Ceiling(root.Bounds.Height * scale)), new Vector(96 * scale, 96 * scale));
                bitmap.Render(root);
                bitmap.Save(Path.Combine(output, $"maintenance-{name}-{width}-{scale * 100:0}.png"));
            }
        }
        check(!entry.IsEffectivelyVisible && Action("返回设置").IsFocused, "Safe focus on return, underlying settings hidden");
        var boxes = Visible<CheckBox>().ToArray();
        var own = boxes[teacher ? 1 : 0];
        check(boxes.Length == 2 && boxes.Count(b => b.IsChecked == true) == 1 && own.IsChecked == true &&
            AutomationProperties.GetName(own)!.Contains(teacher ? "教师端" : "教室端"), "Only this client initially checked");
        await Capture("list");
        own.IsChecked = false;
        check(!Action("彻底卸载").IsEnabled && !Visible<Button>().Any(b => b.Content as string == "其他操作"), "No action without a selection");
        Click(Action("重新检测"));
        await Task.Delay(65);
        check(own.IsChecked == true, "Rescan restores the initial selection");
        boxes[0].IsChecked = boxes[1].IsChecked = true;
        Click(Action("彻底卸载"));
        await Capture("review");
        check(!Action("确认卸载").IsEnabled && Action("取消").IsFocused &&
            Visible<SelectableTextBlock>().Count() == 2, "Read-only preview cannot delete and lists both selections");
        Escape();
        await Task.Delay(65);
        check(boxes.All(b => b.IsChecked == true) && Action("返回设置").IsFocused, "Escape from review preserves selection");
        Click(Action("其他操作"));
        await Task.Delay(100);
        var menu = (MenuFlyout)typeof(MaintenancePanel).GetField("_menu", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.GetValue(page)!;
        check(menu.IsOpen, "The secondary menu opens in settings");
        menu.Hide();
        menu.Items.OfType<MenuItem>().Single(i => i.Header as string == "重置，保留程序")
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Task.Delay(75);
        check(!Action("确认重置").IsEnabled && Visible<TextBlock>().Any(t => t.Text!.Contains("保留程序，永久删除")), "Reset has an explicit separate review");
        Click(Action("取消"));
        Click(Action("返回设置"));
        await Task.Delay(75);
        check(owner.IsVisible && entry.IsEffectivelyVisible && entry.IsFocused &&
            !owner.GetVisualDescendants().OfType<MaintenancePanel>().Any(), "Return restores the original settings and focus");
        Click(entry);
        await Task.Delay(65);
        Escape();
        await Task.Delay(65);
        check(owner.IsVisible && entry.IsEffectivelyVisible && lifetime.Windows.SequenceEqual(before), "Escape from maintenance returns to the same settings");
    }
}
