using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using LiteMind.Client.Core;

namespace LiteMind.Client.App;

/// <summary>
/// 全局快捷键设置页：逐项自定义软件快捷键，实时检测冲突与不可用按键，保存后立即生效。
/// </summary>
public sealed class ShortcutSettingsWindow : Window
{
    private readonly ShortcutSettings _draft;
    private readonly Dictionary<ShortcutAction, TextBox> _boxes = new();
    private readonly Dictionary<ShortcutAction, Border> _rowBorders = new();
    private readonly TextBlock _errorText = new();
    private readonly Button _saveButton;
    private ShortcutAction? _capturing;

    public ShortcutSettingsWindow(ShortcutSettings current)
    {
        _draft = (current ?? new ShortcutSettings()).Clone();
        Title = "全局快捷键设置";
        Icon = AppIcons.Window;
        Width = 680;
        Height = 640;
        MinWidth = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.Parse("#F3F6F4"));

        var heading = new TextBlock
        {
            Text = "全局快捷键",
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };
        var hint = new TextBlock
        {
            Text = "点「拾取」后直接按下组合键即可重新绑定；也可手动输入（如 F2、Ctrl+Shift+R）。" +
                   "录制中可用 F2 / F3 / F4 直接插入人工辅助 / 人工输入 / 人工选择卡片。",
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#66756D"))
        };

        var rows = new StackPanel { Spacing = 6 };
        foreach (var action in ShortcutCatalog.All)
        {
            rows.Children.Add(BuildRow(action));
        }

        var scroll = new ScrollViewer
        {
            Content = rows,
            Margin = new Thickness(0, 12, 0, 0),
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };

        _errorText.FontSize = 12;
        _errorText.TextWrapping = TextWrapping.Wrap;
        _errorText.Foreground = new SolidColorBrush(Color.Parse("#C0392B"));
        _errorText.Margin = new Thickness(0, 10, 0, 0);

        var resetAll = new Button { Content = "全部恢复默认", Classes = { "btn", "btn-ghost" } };
        resetAll.Click += (_, _) => ResetAll();
        var cancel = new Button { Content = "取消", Classes = { "btn", "btn-ghost" } };
        cancel.Click += (_, _) => Close(null);
        _saveButton = new Button { Content = "保存", Classes = { "btn", "btn-primary" } };
        _saveButton.Click += (_, _) => Save();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        buttons.Children.Add(resetAll);
        buttons.Children.Add(cancel);
        buttons.Children.Add(_saveButton);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            Margin = new Thickness(20)
        };
        var header = new StackPanel();
        header.Children.Add(heading);
        header.Children.Add(hint);
        root.Children.Add(header);
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Grid.SetRow(_errorText, 2);
        root.Children.Add(_errorText);
        Grid.SetRow(buttons, 3);
        root.Children.Add(buttons);
        Content = root;

        // 拾取模式必须在隧道阶段拦截，避免输入框先吃掉字母/数字键。
        AddHandler(KeyDownEvent, OnCaptureKeyDown, RoutingStrategies.Tunnel);
        Opened += (_, _) => ValidateAndRefresh();
    }

    private Control BuildRow(ShortcutAction action)
    {
        var name = new TextBlock
        {
            Text = ShortcutCatalog.Name(action),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };
        var desc = new TextBlock
        {
            Text = ShortcutCatalog.Description(action),
            FontSize = 11,
            Margin = new Thickness(0, 1, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#66756D"))
        };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(name);
        text.Children.Add(desc);

        var box = new TextBox
        {
            Text = _draft.Get(action),
            Width = 160,
            Height = 28,
            MinHeight = 0,
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            Watermark = "如 F9 / Ctrl+N"
        };
        box.TextChanged += (_, _) =>
        {
            if (_capturing == action)
            {
                return;
            }
            _draft.Set(action, box.Text ?? "");
            ValidateAndRefresh();
        };
        _boxes[action] = box;

        var pick = new Button
        {
            Content = "拾取",
            Height = 28,
            MinHeight = 0,
            FontSize = 12,
            Padding = new Thickness(10, 0),
            Margin = new Thickness(6, 0, 0, 0)
        };
        pick.Classes.Add("btn");
        pick.Classes.Add("btn-ghost");
        ToolTip.SetTip(pick, "点击后直接按下组合键自动填入，Esc 取消");
        pick.Click += (_, _) => BeginCapture(action);

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(text);
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(box);
        right.Children.Add(pick);
        Grid.SetColumn(right, 1);
        row.Children.Add(right);

        var border = new Border
        {
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.Parse("#E1E9E4")),
            Background = new SolidColorBrush(Colors.White),
            Child = row
        };
        _rowBorders[action] = border;
        return border;
    }

    private void BeginCapture(ShortcutAction action)
    {
        _capturing = action;
        if (_boxes.TryGetValue(action, out var box))
        {
            box.Text = "请按组合键…（Esc 取消）";
            box.Focus();
        }
    }

    private void OnCaptureKeyDown(object? sender, KeyEventArgs e)
    {
        if (_capturing is not { } action || !_boxes.TryGetValue(action, out var box))
        {
            return;
        }
        e.Handled = true;
        if (e.Key == Key.Escape)
        {
            _capturing = null;
            box.Text = _draft.Get(action);
            ValidateAndRefresh();
            return;
        }
        var text = AvaloniaShortcutKeys.Compose(e);
        if (text == null)
        {
            return; // 只按下了修饰键，继续等待主按键
        }
        _capturing = null;
        box.Text = text;
        _draft.Set(action, text);
        ValidateAndRefresh();
    }

    private void ResetAll()
    {
        foreach (var action in ShortcutCatalog.All)
        {
            _draft.Set(action, ShortcutCatalog.Default(action));
            if (_boxes.TryGetValue(action, out var box))
            {
                box.Text = _draft.Get(action);
            }
        }
        _capturing = null;
        ValidateAndRefresh();
    }

    private void ValidateAndRefresh()
    {
        var result = ShortcutKeys.Validate(_draft);
        foreach (var (action, border) in _rowBorders)
        {
            var hasError = result.Errors.ContainsKey(action);
            var hasWarning = result.Warnings.ContainsKey(action);
            border.BorderBrush = new SolidColorBrush(Color.Parse(hasError ? "#C0392B" : hasWarning ? "#D97706" : "#E1E9E4"));
            border.Background = new SolidColorBrush(Color.Parse(hasError ? "#FDF3F2" : hasWarning ? "#FEF9EC" : "#FFFFFF"));
        }
        var errorLines = result.Errors
            .OrderBy(pair => Array.IndexOf(ShortcutCatalog.All, pair.Key))
            .Select(pair => $"· {ShortcutCatalog.Name(pair.Key)}：{pair.Value}")
            .ToList();
        var warningLines = result.Warnings
            .OrderBy(pair => Array.IndexOf(ShortcutCatalog.All, pair.Key))
            .Select(pair => $"· {ShortcutCatalog.Name(pair.Key)}：{pair.Value}")
            .ToList();

        if (errorLines.Count == 0 && warningLines.Count == 0)
        {
            _errorText.Text = "快捷键配置正常，保存后立即生效。";
            _errorText.Foreground = new SolidColorBrush(Color.Parse("#0B8F52"));
        }
        else if (errorLines.Count == 0)
        {
            _errorText.Text = "提示（不影响保存）：\n" + string.Join("\n", warningLines);
            _errorText.Foreground = new SolidColorBrush(Color.Parse("#B26A00"));
        }
        else
        {
            var summary = "检测到快捷键冲突，修正后才能保存：\n" + string.Join("\n", errorLines);
            if (warningLines.Count > 0)
            {
                summary += "\n\n另外还有以下风险提示：\n" + string.Join("\n", warningLines);
            }
            _errorText.Text = summary;
            _errorText.Foreground = new SolidColorBrush(Color.Parse("#C0392B"));
        }
        // 冲突（重复占用 / 无法识别）阻止保存；系统保留键、Esc 复用只提示。
        _saveButton.IsEnabled = result.Errors.Count == 0;
    }

    private void Save()
    {
        var result = ShortcutKeys.Validate(_draft);
        if (result.Errors.Count > 0)
        {
            ValidateAndRefresh();
            return;
        }
        foreach (var action in ShortcutCatalog.All)
        {
            if (ShortcutKeys.TryNormalize(_draft.Get(action), out var normalized, out _))
            {
                _draft.Set(action, normalized);
            }
        }
        Close(_draft);
    }
}

/// <summary>Avalonia 按键 → 规范化键名；与 <see cref="ShortcutKeys"/> 使用同一套键名约定。</summary>
internal static class AvaloniaShortcutKeys
{
    /// <summary>把一次按键事件拼成 Ctrl+Shift+F2 形式的文本；只按修饰键时返回 null。</summary>
    public static string? Compose(KeyEventArgs e) => Compose(e.Key, e.KeyModifiers);

    public static string? Compose(Key key, KeyModifiers modifiers)
    {
        var name = Name(key);
        if (name == null)
        {
            return null;
        }
        var parts = new List<string>();
        if ((modifiers & KeyModifiers.Control) != 0)
        {
            parts.Add("Ctrl");
        }
        if ((modifiers & KeyModifiers.Shift) != 0)
        {
            parts.Add("Shift");
        }
        if ((modifiers & KeyModifiers.Alt) != 0)
        {
            parts.Add("Alt");
        }
        if ((modifiers & KeyModifiers.Meta) != 0)
        {
            parts.Add("Win");
        }
        parts.Add(name);
        return string.Join("+", parts);
    }

    public static string? Name(Key key)
    {
        var code = (int)key;
        if (code >= (int)Key.F1 && code <= (int)Key.F12)
        {
            return "F" + (code - (int)Key.F1 + 1);
        }
        if (code >= (int)Key.A && code <= (int)Key.Z)
        {
            return ((char)('A' + code - (int)Key.A)).ToString();
        }
        if (code >= (int)Key.D0 && code <= (int)Key.D9)
        {
            return ((char)('0' + code - (int)Key.D0)).ToString();
        }
        return key switch
        {
            Key.Enter => "Enter",
            Key.Tab => "Tab",
            Key.Space => "Space",
            Key.Back => "Backspace",
            Key.Insert => "Insert",
            Key.Delete => "Delete",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            _ => null
        };
    }
}
