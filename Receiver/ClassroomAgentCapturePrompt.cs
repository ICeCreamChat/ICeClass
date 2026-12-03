using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace ICeClass.Receiver;

internal static class ClassroomAgentCapturePrompt
{
    internal static async Task ConfirmAsync(string target, bool includesInput, Func<CancellationToken, Task> approved, CancellationToken token)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            using var visible = CancellationTokenSource.CreateLinkedTokenSource(token);
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var window = new Window { Title = "班班共享窗口画面", Width = 460, SizeToContent = SizeToContent.Height,
                CanResize = false, Topmost = true, WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Background = DesktopStyle.Brush("#F5F7FB"), Icon = new WindowIcon(AppIconFactory.CreateStream()) };
            ClassroomStyle.Apply(window, glass: false);
            DesktopStyle.KeepWindowInWorkingArea(window);

            var label = new string(target.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format).Take(160).ToArray());
            var heading = ClassroomStyle.SectionTitle("允许共享窗口画面？");
            var detail = ClassroomStyle.Caption(includesInput ? "本次会操作该窗口，再将画面发送到学校平台。" : "本次会将该窗口画面发送到学校平台。");
            AutomationProperties.SetLiveSetting(heading, AutomationLiveSetting.Assertive);
            var deny = ClassroomStyle.Button("拒绝");
            deny.IsCancel = true;
            var allow = ClassroomStyle.Button("仅允许本次", true);
            deny.Click += (_, _) => window.Close();
            allow.Click += (_, _) =>
            {
                if (window.WindowState == WindowState.Normal && window.IsVisible &&
                    window.TryGetPlatformHandle() is { Handle: var handle } && IsWindowVisible(handle) && !IsIconic(handle))
                    decision.TrySetResult(true);
                else window.Close();
            };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 10, Children = { deny, allow } };
            window.Content = new StackPanel { Margin = new Thickness(20), Spacing = 10, Children =
                { heading, ClassroomStyle.Text(label, 16, true), detail, actions } };
            var finished = false;
            window.Closed += (_, _) =>
            {
                decision.TrySetResult(false);
                if (!finished) visible.Cancel();
            };
            window.PropertyChanged += (_, args) =>
            {
                if (args.Property == Window.WindowStateProperty && window.WindowState != WindowState.Normal) window.Close();
            };
            using var cancelled = token.Register(() => Dispatcher.UIThread.Post(() => { if (window.IsVisible) window.Close(); }));
            try
            {
                window.Show();
                window.Activate();
                deny.Focus();
                if (!await decision.Task.WaitAsync(token)) throw new InvalidOperationException("教室端未同意共享本次窗口画面。");
                visible.Token.ThrowIfCancellationRequested();
                heading.Text = "正在共享窗口画面";
                detail.Text = "关闭此提示可停止本次共享。";
                allow.IsVisible = false;
                deny.Content = "停止共享";
                deny.Focus();
                var screen = window.Screens.ScreenFromWindow(window);
                if (screen is not null)
                {
                    var width = (window.FrameSize?.Width ?? window.Width) * window.RenderScaling;
                    window.Position = new PixelPoint(Math.Max(screen.WorkingArea.X, screen.WorkingArea.Right - (int)Math.Ceiling(width) - 16),
                        screen.WorkingArea.Y + 16);
                }
                await Task.Run(() => approved(visible.Token), visible.Token);
            }
            finally
            {
                finished = true;
                if (window.IsVisible) window.Close();
            }
        });
    }

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
}
