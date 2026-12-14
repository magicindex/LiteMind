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
    public ConfirmWindow(string title, string message, string confirmText = "确定", string cancelText = "取消", bool centerOnOwner = true)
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

        var cancel = new Button { Content = cancelText, Classes = { "btn", "btn-ghost" } };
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
            if (!centerOnOwner || centered || Owner is not { } owner)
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

/// <summary>高精度任务人工复核的选择结果。Abort 为默认值，弹窗被强制关闭时按退出处理。</summary>
public enum HighPrecisionReviewChoice
{
    Abort = 0,
    Continue = 1,
    Correct = 2,
    DisableFindImage = 3
}

/// <summary>
/// 高精度任务的异常复核弹窗：继续任务 / 修正坐标 / 关闭找图 / 退出任务。
/// 「修正坐标」只在卡片有可校准落点时显示；「关闭找图」只在找图类故障时显示。
/// </summary>
public sealed class HighPrecisionReviewWindow : Window
{
    public HighPrecisionReviewWindow(string title, string message, bool allowCorrect,
        bool allowDisableFindImage = false,
        string confirmText = "继续任务", string correctText = "修正坐标",
        string disableFindImageText = "关闭找图并继续", string cancelText = "退出任务")
    {
        Title = title;
        Icon = AppIcons.Window;
        Width = 540;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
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
        if (allowDisableFindImage)
        {
            var disableFindImage = new Button { Content = disableFindImageText, Classes = { "btn", "btn-ghost" } };
            disableFindImage.Click += (_, _) => Close(HighPrecisionReviewChoice.DisableFindImage);
            buttons.Children.Add(disableFindImage);
        }
        if (allowCorrect)
        {
            var correct = new Button { Content = correctText, Classes = { "btn", "btn-ghost" } };
            correct.Click += (_, _) => Close(HighPrecisionReviewChoice.Correct);
            buttons.Children.Add(correct);
        }
        var cancel = new Button { Content = cancelText, Classes = { "btn", "btn-ghost" } };
        cancel.Click += (_, _) => Close(HighPrecisionReviewChoice.Abort);
        buttons.Children.Add(cancel);
        var confirm = new Button { Content = confirmText, Classes = { "btn", "btn-primary" } };
        confirm.Click += (_, _) => Close(HighPrecisionReviewChoice.Continue);
        buttons.Children.Add(confirm);

        var panel = new StackPanel();
        panel.Children.Add(heading);
        panel.Children.Add(body);
        panel.Children.Add(buttons);
        Content = new Border { Padding = new Thickness(22), Child = panel };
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

/// <summary>
/// 人工节点弹窗（人工辅助 / 人工输入 / 人工选择）：始终置顶、可拖动。
/// 人工操作完成后点「继续」才返回，返回值 null 表示取消（任务应停止）。
/// </summary>
public sealed class HumanStepWindow : Window
{
    private readonly TextBox? _input;
    private readonly List<RadioButton> _options = new();

    /// <param name="title">窗口标题。</param>
    /// <param name="message">提示内容（含卡片号与卡片名称）。</param>
    /// <param name="initialText">非 null 表示人工输入：预填内容并自动聚焦输入框。</param>
    /// <param name="options">非 null 表示人工选择：每个选项一个单选项。</param>
    /// <param name="confirmText">继续按钮文字。</param>
    public HumanStepWindow(string title, string message, string? initialText = null, IReadOnlyList<string>? options = null, string confirmText = "继续")
    {
        Title = title;
        Icon = AppIcons.Window;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        // 置顶弹窗保留任务栏入口，被目标程序遮挡时也能从任务栏切回来。
        ShowInTaskbar = true;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = new SolidColorBrush(Color.Parse("#F3F6F4"));

        var heading = new TextBlock
        {
            Text = title,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };
        // 标题区域作为拖动把手：除了系统标题栏，按住标题也能拖动弹窗。
        var dragBar = new Border
        {
            Background = Brushes.Transparent,
            Child = heading,
            Cursor = new Cursor(StandardCursorType.SizeAll)
        };
        dragBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                BeginMoveDrag(e);
            }
        };

        var body = new TextBlock
        {
            Text = message,
            FontSize = 13,
            Margin = new Thickness(0, 10, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#4B5B52"))
        };

        var panel = new StackPanel();
        panel.Children.Add(dragBar);
        panel.Children.Add(body);

        if (initialText != null)
        {
            _input = new TextBox
            {
                Text = initialText,
                Height = 36,
                Margin = new Thickness(0, 12, 0, 0),
                Watermark = "在此录入内容"
            };
            _input.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    Accept();
                }
            };
            panel.Children.Add(_input);
        }

        if (options is { Count: > 0 })
        {
            var list = new StackPanel { Margin = new Thickness(0, 12, 0, 0), Spacing = 6 };
            for (var i = 0; i < options.Count; i++)
            {
                var radio = new RadioButton
                {
                    Content = options[i],
                    GroupName = "human-choice",
                    IsChecked = i == 0,
                    FontSize = 13,
                    Padding = new Thickness(8, 4)
                };
                _options.Add(radio);
                list.Children.Add(radio);
            }
            panel.Children.Add(list);
        }

        var confirm = new Button { Content = confirmText, Classes = { "btn", "btn-primary" } };
        confirm.Click += (_, _) => Accept();
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        buttons.Children.Add(confirm);
        panel.Children.Add(buttons);

        Content = new Border { Padding = new Thickness(22), Child = panel };

        // 弹出时按主屏幕工作区居中：与主窗口、mini 胶囊的位置都无关。
        var shown = false;
        void CenterOnScreen()
        {
            if (Screens.Primary is not { } primary)
            {
                return;
            }
            var area = primary.WorkingArea;
            var scale = primary.Scaling;
            var width = Bounds.Width > 1 ? Bounds.Width : Width;
            var height = Bounds.Height > 1 ? Bounds.Height : 160;
            Position = new PixelPoint(
                area.X + (int)Math.Round((area.Width - width * scale) / 2),
                area.Y + (int)Math.Round((area.Height - height * scale) / 2));
            shown = true;
        }
        Opened += (_, _) =>
        {
            CenterOnScreen();
            if (_input != null)
            {
                // 弹窗显示后立即聚焦输入框，人工可直接键入内容。
                _input.Focus();
                _input.SelectAll();
            }
        };
        SizeChanged += (_, _) =>
        {
            if (!shown)
            {
                CenterOnScreen();
            }
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close(null);
            }
        };
    }

    private void Accept()
    {
        string value;
        if (_input != null)
        {
            value = _input.Text ?? "";
        }
        else if (_options.Count > 0)
        {
            value = _options.FirstOrDefault(radio => radio.IsChecked == true)?.Content?.ToString() ?? "";
        }
        else
        {
            value = "";
        }
        Close(value);
    }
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
