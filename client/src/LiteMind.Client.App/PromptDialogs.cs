using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace LiteMind.Client.App;

/// <summary>保存录制时重命名的小弹窗，留空则使用自动名称。</summary>
public sealed class NamePromptWindow : Window
{
    private readonly string _autoName;
    private readonly TextBox _box;

    public NamePromptWindow(string autoName, string windowTitle = "保存录制项目", string heading = "为本次录制命名", string? hintText = null)
    {
        _autoName = autoName;
        Title = windowTitle;
        Icon = AppIcons.Window;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#F3F6F4"));

        var title = new TextBlock
        {
            Text = heading,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };
        var hint = new TextBlock
        {
            Text = hintText ?? $"留空将使用自动名称：{autoName}",
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#66756D"))
        };
        _box = new TextBox
        {
            Text = autoName,
            Height = 36,
            Margin = new Thickness(0, 12, 0, 0)
        };
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Accept();
            }
        };

        var cancel = new Button { Content = "取消", Classes = { "btn", "btn-ghost" } };
        cancel.Click += (_, _) => Close(null);
        var save = new Button { Content = "保存", Classes = { "btn", "btn-primary" } };
        save.Click += (_, _) => Accept();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);

        var panel = new StackPanel();
        panel.Children.Add(title);
        panel.Children.Add(hint);
        panel.Children.Add(_box);
        panel.Children.Add(buttons);
        Content = new Border { Padding = new Thickness(22), Child = panel };

        Opened += (_, _) =>
        {
            _box.Focus();
            _box.SelectAll();
        };
    }

    private void Accept()
    {
        var name = (_box.Text ?? "").Trim();
        Close(string.IsNullOrWhiteSpace(name) ? _autoName : name);
    }
}

/// <summary>通用确认弹窗，返回 true 表示确认。</summary>
public sealed class ConfirmWindow : Window
{
    public ConfirmWindow(string title, string message, string confirmText = "确定")
    {
        Title = title;
        Icon = AppIcons.Window;
        Width = 400;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#F3F6F4"));

        var heading = new TextBlock
        {
            Text = title,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };
        var body = new TextBlock
        {
            Text = message,
            FontSize = 13,
            Margin = new Thickness(0, 10, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#4B5B52"))
        };

        var cancel = new Button { Content = "取消", Classes = { "btn", "btn-ghost" } };
        cancel.Click += (_, _) => Close(false);
        var confirm = new Button { Content = confirmText, Classes = { "btn", "btn-danger" } };
        confirm.Click += (_, _) => Close(true);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);

        var panel = new StackPanel();
        panel.Children.Add(heading);
        panel.Children.Add(body);
        panel.Children.Add(buttons);
        Content = new Border { Padding = new Thickness(22), Child = panel };

        // SizeToContent 下 CenterOwner 会按布局前的尺寸定位，弹窗常被摆到屏幕底部，看起来像「没有反应」。
        // 这里在窗口真正显示后按实测尺寸重新居中到所属窗口。
        var opened = false;
        var centered = false;
        void CenterOnOwner()
        {
            if (centered || Owner is not { } owner)
            {
                return;
            }
            var size = Bounds.Size;
            if (size.Width <= 1 || size.Height <= 1)
            {
                return;
            }
            var scale = owner.RenderScaling;
            var origin = owner.PointToScreen(new Point(0, 0));
            var x = origin.X + (int)((owner.Bounds.Width - size.Width) * scale / 2);
            var y = origin.Y + (int)((owner.Bounds.Height - size.Height) * scale / 2);
            Position = new PixelPoint(Math.Max(0, x), Math.Max(0, y));
            centered = true;
        }
        Opened += (_, _) =>
        {
            opened = true;
            CenterOnOwner();
        };
        SizeChanged += (_, _) =>
        {
            if (opened)
            {
                CenterOnOwner();
            }
        };
    }
}

/// <summary>密码输入弹窗，返回输入的密码；取消返回 null。用于删除项目等需验证身份的高危操作。</summary>
public sealed class PasswordPromptWindow : Window
{
    private readonly TextBox _box;

    public PasswordPromptWindow(string title, string heading, string hintText, string confirmText = "确认")
    {
        Title = title;
        Icon = AppIcons.Window;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#F3F6F4"));

        var headingTb = new TextBlock
        {
            Text = heading,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };
        var hint = new TextBlock
        {
            Text = hintText,
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#66756D"))
        };
        _box = new TextBox
        {
            Height = 36,
            Margin = new Thickness(0, 12, 0, 0),
            PasswordChar = '•'
        };
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Accept();
            }
        };

        var cancel = new Button { Content = "取消", Classes = { "btn", "btn-ghost" } };
        cancel.Click += (_, _) => Close(null);
        var confirm = new Button { Content = confirmText, Classes = { "btn", "btn-danger" } };
        confirm.Click += (_, _) => Accept();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);

        var panel = new StackPanel();
        panel.Children.Add(headingTb);
        panel.Children.Add(hint);
        panel.Children.Add(_box);
        panel.Children.Add(buttons);
        Content = new Border { Padding = new Thickness(22), Child = panel };

        Opened += (_, _) => _box.Focus();
    }

    private void Accept() => Close(_box.Text ?? "");
}

/// <summary>多选项弹窗：返回所点按钮的下标（从 0 开始）；取消或直接关闭返回 -1。</summary>
public sealed class ChoiceWindow : Window
{
    public ChoiceWindow(string title, string message, IReadOnlyList<string> options)
    {
        Title = title;
        Icon = AppIcons.Window;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#F3F6F4"));

        var heading = new TextBlock
        {
            Text = title,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };
        var body = new TextBlock
        {
            Text = message,
            FontSize = 13,
            Margin = new Thickness(0, 10, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#4B5B52"))
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        var cancel = new Button { Content = "取消", Classes = { "btn", "btn-ghost" } };
        cancel.Click += (_, _) => Close(-1);
        buttons.Children.Add(cancel);
        for (var i = 0; i < options.Count; i++)
        {
            var index = i;
            var button = new Button
            {
                Content = options[i],
                Classes = { "btn", i == 0 ? "btn-primary" : "btn-ghost" }
            };
            button.Click += (_, _) => Close(index);
            buttons.Children.Add(button);
        }

        var panel = new StackPanel();
        panel.Children.Add(heading);
        panel.Children.Add(body);
        panel.Children.Add(buttons);
        Content = new Border { Padding = new Thickness(22), Child = panel };

        // SizeToContent 下 CenterOwner 会按布局前尺寸定位，显示后按实测尺寸重新居中（同 ConfirmWindow）。
        var opened = false;
        var centered = false;
        void CenterOnOwner()
        {
            if (centered || Owner is not { } owner)
            {
                return;
            }
            var size = Bounds.Size;
            if (size.Width <= 1 || size.Height <= 1)
            {
                return;
            }
            var scale = owner.RenderScaling;
            var origin = owner.PointToScreen(new Point(0, 0));
            var x = origin.X + (int)((owner.Bounds.Width - size.Width) * scale / 2);
            var y = origin.Y + (int)((owner.Bounds.Height - size.Height) * scale / 2);
            Position = new PixelPoint(Math.Max(0, x), Math.Max(0, y));
            centered = true;
        }
        Opened += (_, _) =>
        {
            opened = true;
            CenterOnOwner();
        };
        SizeChanged += (_, _) =>
        {
            if (opened)
            {
                CenterOnOwner();
            }
        };
    }
}
