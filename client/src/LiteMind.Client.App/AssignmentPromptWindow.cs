using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace LiteMind.Client.App;

/// <summary>收到服务器下发任务时的确认窗口。</summary>
public sealed class AssignmentPromptWindow : Window
{
    private bool _decided;

    public event Action? Accepted;
    public event Action? Declined;

    public AssignmentPromptWindow(string projectName, int loops)
    {
        Title = "LiteMind 远程任务";
        Icon = AppIcons.Window;
        Width = 400;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Topmost = true;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.Parse("#F3F6F4"));

        var title = new TextBlock
        {
            Text = "收到远程任务",
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };
        var name = new TextBlock
        {
            Text = "项目：" + projectName,
            FontSize = 14,
            Margin = new Thickness(0, 12, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };
        var loop = new TextBlock
        {
            Text = $"循环次数：{loops}",
            FontSize = 13,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = new SolidColorBrush(Color.Parse("#66756D"))
        };
        var hint = new TextBlock
        {
            Text = "开始执行后将锁定物理鼠标并接管键鼠，按 Esc 可随时停止并恢复鼠标。",
            FontSize = 12,
            Margin = new Thickness(0, 10, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#66756D"))
        };

        var accept = new Button { Content = "开始执行", Classes = { "btn", "btn-primary" } };
        accept.Click += (_, _) => Decide(true);

        var decline = new Button { Content = "忽略", Classes = { "btn", "btn-ghost" } };
        decline.Click += (_, _) => Decide(false);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        buttons.Children.Add(decline);
        buttons.Children.Add(accept);

        var panel = new StackPanel();
        panel.Children.Add(title);
        panel.Children.Add(name);
        panel.Children.Add(loop);
        panel.Children.Add(hint);
        panel.Children.Add(buttons);

        Content = new Border { Padding = new Thickness(22), Child = panel };

        // 键盘快捷操作：Enter 开始执行，Esc 忽略。
        KeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case Key.Enter:
                    Decide(true);
                    e.Handled = true;
                    break;
                case Key.Escape:
                    Decide(false);
                    e.Handled = true;
                    break;
            }
        };
        Opened += (_, _) => accept.Focus();

        Closed += (_, _) =>
        {
            if (_decided)
            {
                return;
            }
            _decided = true;
            Declined?.Invoke();
        };
    }

    private void Decide(bool accepted)
    {
        if (_decided)
        {
            return;
        }
        _decided = true;
        if (accepted)
        {
            Accepted?.Invoke();
        }
        else
        {
            Declined?.Invoke();
        }
        Close();
    }
}
