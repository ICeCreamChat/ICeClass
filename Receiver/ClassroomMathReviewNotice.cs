using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace ICeClass.Receiver;

/// <summary>Local feedback for the teacher without replacing a booth result or sending a phone event.</summary>
internal static class ClassroomMathReviewNotice
{
    internal static void Show(string message)
    {
        var window = new Window
        {
            Title = "课件共享授权未完成", Width = 460, SizeToContent = SizeToContent.Height,
            CanResize = false, Topmost = true, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Background = DesktopStyle.Brush("#E5F0F8")
        };
        ClassroomStyle.Apply(window);
        DesktopStyle.KeepWindowInWorkingArea(window);
        var detail = ClassroomStyle.Text(message);
        AutomationProperties.SetLiveSetting(detail, AutomationLiveSetting.Assertive);
        var close = ClassroomStyle.Button("知道了", true);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.IsDefault = true;
        close.Click += (_, _) => window.Close();
        window.KeyDown += (_, args) => { if (args.Key == Key.Escape) { args.Handled = true; window.Close(); } };
        window.Opened += (_, _) => close.Focus();
        window.Content = new StackPanel { Margin = new Thickness(24), Spacing = 16, Children = { detail, close } };
        window.Show();
        window.Activate();
    }
}
