using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.Media;
using LiteMind.Client.App.Platform;
using LiteMind.Client.Core;

namespace LiteMind.Client.App;

/// <summary>客户端积木流程页面：可视化节点、执行一次、现场校准并保存。</summary>
public sealed class FlowWindow : Window
{
    private readonly ServerClient? _server;
    private readonly Func<ProjectDoc, Task<ProjectDoc>>? _saveLocal;
    private readonly Func<string, Task<ProjectDoc>>? _reloadLocal;
    private readonly Func<ProjectDoc, Task> _runOnce;
    private readonly Action<string> _log;
    private readonly IInputService? _hooks;
    /// <summary>全局快捷键配置：执行当前动作、步进等按键由设置页统一管理。</summary>
    private readonly ShortcutSettings _shortcuts;
    private readonly TextBlock _titleText;
    private readonly StackPanel _blocks = new();
    /// <summary>流程列表外层滚动容器：步进时用它把当前卡片顶到可视区顶部。</summary>
    private ScrollViewer? _scroll;
    /// <summary>当前渲染出的卡片控件，按节点顺序排列，用于步进跳转时滚动到目标卡片。</summary>
    private readonly List<Control> _cards = new();
    /// <summary>卡片外框与其主题色：切换选中态时只改边框/背景样式，避免全量重建控件树。</summary>
    private readonly List<(Border Card, Color Accent)> _cardStyles = new();
    private readonly TextBlock _status = new();

    private ProjectDoc _project;
    private int _selected = -1;
    private bool _running;
    private VirtualCursorWindow? _virtualPicker;
    private StepDoc? _clipboard;
    /// <summary>已展开「详情」的卡片（按节点 Id 记录），与服务器端编辑器的详情展开状态一致。</summary>
    private readonly HashSet<string> _expanded = new();
    /// <summary>拖拽积木刚结束的时间点，用于忽略紧随其后的按钮点击，避免重复插入。</summary>
    private long _suppressToolboxClickUntil;
    /// <summary>积木流程是否锁定：默认锁定，解锁后才能编辑卡片、积木箱与统一延时。</summary>
    private bool _locked = true;
    /// <summary>窗口已关闭：全局 F10 回调可能在关窗后才排队执行，用于拦截避免关闭后仍注入键鼠。</summary>
    private bool _closed;
    /// <summary>当前打开的积木流程窗数量：F10 步进热键按窗口数开关，避免关掉一个窗口把另一个窗口的热键也关掉。</summary>
    private static int s_openWindows;
    private const string StepDragFormat = "litemind/step-type";
    /// <summary>精简步进视图：只显示当前卡片与底部按钮行，窗口收缩到最小以减少遮挡。</summary>
    private bool _compact;
    /// <summary>精简视图下隐藏的顶部区域（标题、提示、积木箱）。</summary>
    private readonly Control _headerPanel;
    /// <summary>精简视图下隐藏的统一延时控件与分隔线。</summary>
    private readonly Control _batchPanel;
    private readonly Control _batchSeparator;
    /// <summary>仅在精简视图显示的「展开」按钮：点它恢复完整窗口。</summary>
    private readonly Button _expandButton;
    /// <summary>锁状态切换入口：精简视图隐藏了锁图标，进入时需要自动解锁以便修正卡片。</summary>
    private Action<bool>? _applyLock;

    public FlowWindow(ProjectDoc project, ServerClient? server, Func<ProjectDoc, Task> runOnce, Action<string> log, IInputService? hooks = null, Func<ProjectDoc, Task<ProjectDoc>>? saveLocal = null, Func<string, Task<ProjectDoc>>? reloadLocal = null, ShortcutSettings? shortcuts = null)
    {
        _project = project;
        _server = server;
        _saveLocal = saveLocal;
        _reloadLocal = reloadLocal;
        _runOnce = runOnce;
        _log = log;
        _hooks = hooks;
        _shortcuts = (shortcuts ?? new ShortcutSettings()).Clone();

        Title = "积木流程 · " + project.Name;
        Icon = AppIcons.Window;
        Width = 620;
        Height = 680;
        MinWidth = 520;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.Parse("#F3F6F4"));

        var title = new TextBlock
        {
            Text = project.Name,
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };
        _titleText = title;
        var hint = new TextBlock
        {
            Text = "点选卡片可执行当前动作；卡片右上角为上移 / 下移，右下角依次为启用、找图、复制、删除、详情。默认锁定，点积木箱右侧锁图标解锁后才能编辑。",
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 10),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#66756D"))
        };
        var header = new StackPanel();
        header.Children.Add(title);
        header.Children.Add(hint);
        _headerPanel = header;

        // 积木箱：可插入其他动作卡片（插到当前选中卡片之后；没有选中则追加到末尾）。
        var toolbox = new WrapPanel { Orientation = Orientation.Horizontal };
        toolbox.Children.Add(new TextBlock
        {
            Text = "积木箱",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#66756D")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 4)
        });
        // 积木箱每项配一个与网页端一致的彩色线描图标（路径数据与 editor.html 中的 SVG 同源）。
        var icons = new Dictionary<string, (string data, string stroke)>
        {
            ["click"] = ("M3 3l7.07 16.97 2.51-7.39 7.39-2.51L3 3z M13 13l6 6", "#2f6fed"),
            ["drag"] = ("M5 9l-3 3 3 3 M9 5l3-3 3 3 M15 19l-3 3-3-3 M19 9l3 3-3 3 M2 12h20 M12 2v20", "#0891b2"),
            ["hotkey"] = ("M5 5h14a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2z M8 10h.01 M12 10h.01 M16 10h.01 M7 14h10", "#c026d3"),
            ["text"] = ("M4 7V5h16v2 M12 5v14 M9 19h6", "#7c3aed"),
            ["wait"] = ("M12 4a8 8 0 1 0 0 16a8 8 0 0 0 0-16z M12 8v4l3 2", "#d97706"),
            ["mouse_home"] = ("M12 4a8 8 0 1 0 0 16a8 8 0 0 0 0-16z M12 4v16 M4 12h16", "#0d9488"),
            ["human_assist"] = ("M12 4a3.5 3.5 0 1 0 0 7a3.5 3.5 0 0 0 0-7z M5 20v-1a6 6 0 0 1 6-6h2a6 6 0 0 1 6 6v1", "#b45309"),
            ["human_input"] = ("M4 20h4L18 10a2.5 2.5 0 0 0-3.5-3.5L4 16.5V20z M14 8l2 2", "#4338ca"),
            ["human_choice"] = ("M4 6h10 M4 12h10 M4 18h6 M16 16l2 2 4-4", "#be185d"),
            ["locate_text"] = ("M5 4h14a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2z M8 9h8 M8 13h5", "#0369a1"),
            ["if_text"] = ("M4 4h16v12H4z M8 20h8 M9 8l2 2 4-4", "#15803d"),
        };
        foreach (var (type, label) in new[]
        {
            ("click", "点击"),
            ("drag", "拖动"),
            ("hotkey", "快捷键"),
            ("text", "文本"),
            ("wait", "等待"),
            ("mouse_home", "归零"),
            ("human_assist", "人工辅助"),
            ("human_input", "人工输入"),
            ("human_choice", "人工选择"),
            ("locate_text", "定位文字"),
            ("if_text", "文字判断")
        })
        {
            var (data, stroke) = icons[type];
            var toolIcon = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(data),
                Stroke = new SolidColorBrush(Color.Parse(stroke)),
                StrokeThickness = 1.8,
                StrokeLineCap = PenLineCap.Round,
                Width = 15,
                Height = 15,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            var toolLabel = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            var tile = new Button
            {
                Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { toolIcon, toolLabel } },
                Height = 26,
                FontSize = 12,
                Padding = new Thickness(10, 0),
                Margin = new Thickness(0, 0, 6, 4),
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            tile.Classes.Add("btn");
            tile.Classes.Add("btn-ghost");
            ToolTip.SetTip(tile, $"点击插入到选中卡片之后，或直接拖到流程中的目标位置");
            // 点击插入（保持原行为）；刚拖拽结束时忽略随之而来的点击。
            tile.Click += (_, _) =>
            {
                if (Environment.TickCount64 < _suppressToolboxClickUntil)
                {
                    return;
                }
                InsertStepOfType(type);
            };
            // 拖拽插入：按下后移动超过阈值即开始拖动，可放到流程中任意两张卡片之间。
            tile.PointerPressed += (_, e) => tile.Tag = e.GetPosition(tile);
            tile.PointerMoved += async (_, e) =>
            {
                if (tile.Tag is not Point start)
                {
                    return;
                }
                if (!e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed)
                {
                    tile.Tag = null;
                    return;
                }
                var now = e.GetPosition(tile);
                if (Math.Abs(now.X - start.X) + Math.Abs(now.Y - start.Y) < 6)
                {
                    return;
                }
                tile.Tag = null;
                var data = new DataObject();
                data.Set(StepDragFormat, type);
                await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy);
                _suppressToolboxClickUntil = Environment.TickCount64 + 350;
            };
            tile.PointerReleased += (_, _) => tile.Tag = null;
            toolbox.Children.Add(tile);
        }
        // 锁定开关固定在积木箱这一行的最右侧；只禁用动作卡片，锁本身始终可点。
        var lockButton = MakeIconButton(LockIconPath(true), "已锁定：点击解锁后可编辑", "#C0392B");
        lockButton.Name = "LockButton";
        lockButton.Margin = new Thickness(8, 0, 0, 4);
        lockButton.VerticalAlignment = VerticalAlignment.Center;
        // 行内布局：左侧积木卡片从左依次排列（放不下自动换行），右侧锁图标贴右对齐。
        var toolboxRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(lockButton, Dock.Right);
        toolboxRow.Children.Add(lockButton);
        toolboxRow.Children.Add(toolbox);

        var toolboxBorder = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#EAF0EC")),
            BorderBrush = new SolidColorBrush(Color.Parse("#D7E2DB")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6, 4, 2),
            Margin = new Thickness(0, 0, 0, 10),
            Child = toolboxRow
        };
        header.Children.Add(toolboxBorder);

        var scroll = new ScrollViewer
        {
            Content = _blocks,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        _scroll = scroll;

        // 积木箱卡片可直接拖到流程列表的指定位置插入（拖到空白处追加到末尾）。
        foreach (var target in new Control[] { scroll, _blocks })
        {
            DragDrop.SetAllowDrop(target, true);
            target.AddHandler(DragDrop.DragOverEvent, OnBlocksDragOver);
            target.AddHandler(DragDrop.DropEvent, OnBlocksDrop);
        }

        // 底部工具条：图标按钮 + 悬浮提示，整合成一排。
        var run = MakeIconButton("M8,5 L19,12 L8,19 Z", $"执行当前选中的动作（仅验证这一步）· {_shortcuts.Get(ShortcutAction.ExecuteCurrent)}", "#FFFFFF", primary: true);
        run.Click += async (_, _) => await ExecuteSelectedAsync();
        // 步进：竖杠 + 播放三角，执行当前卡片后自动跳到下一张，便于逐步验证、随时修正。
        var step = MakeIconButton("M5,4 L5,20 M8,5 L19,12 L8,19 Z", $"步进：执行当前卡片后跳到下一张，逐步验证并随时修正 · {_shortcuts.Get(ShortcutAction.StepForward)}（全局生效，焦点在目标程序上也能直接按）", "#FFFFFF", primary: true);
        step.Click += async (_, _) => await StepForwardAsync();
        var pickAbsolute = MakeIconButton("M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 M12,7 V17 M7,12 H17", "拾取坐标：记录屏幕上的固定像素位置，窗口移动后位置不变", "#14201A");
        pickAbsolute.Click += (_, _) => PickPoint(false);
        var save = MakeIconButton("M5,4 H16 L19,7 V20 H5 Z M8,4 V9 H15 V4 M8,20 V14 H16 V20", "保存当前流程（在线存服务器 / 单机存本地项目库）", "#14201A");
        save.Click += async (_, _) => await SaveAsync();
        // 另存：复制当前全部卡片，用新名称创建新任务，原任务保持不变。
        var saveAs = MakeIconButton("M5,4 H16 L19,7 V20 H5 Z M8,4 V9 H15 V4 M12,13 V19 M9,16 H15", "另存为新任务：复制当前流程并用新名称创建，原任务不变", "#14201A");
        saveAs.Click += async (_, _) => await SaveAsAsync();

        var batchLabel = new TextBlock
        {
            Text = "统一延时",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#66756D")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        var batchDelayBox = new TextBox
        {
            // 与下拉框等高，宽度只放两位数字即可，避免挤压右侧按钮。
            Width = 40,
            Height = 26,
            MinHeight = 0,
            FontSize = 12,
            Padding = new Thickness(4, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        batchDelayBox.Text = BatchDelayText(0);
        // 统一设置的目标：延时执行（本卡动作前等待）或延时跳转（本卡完成后等待下一卡）。
        var batchMode = MakeCombo(new[] { "延时执行", "延时跳转" }, 0,
            index => batchDelayBox.Text = BatchDelayText(index), 100);
        batchMode.VerticalAlignment = VerticalAlignment.Center;
        var batchUnit = new TextBlock
        {
            Text = "秒",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#66756D")),
            VerticalAlignment = VerticalAlignment.Center
        };
        // 用文字按钮替代对勾图标，避免被误认为「保存」。
        var batchApply = new Button
        {
            Content = "同步更新",
            Height = 26,
            MinHeight = 0,
            FontSize = 11.5,
            Padding = new Thickness(9, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.Parse("#F4F6F5")),
            BorderBrush = new SolidColorBrush(Color.Parse("#DDE5E0")),
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        ToolTip.SetTip(batchApply, "把选中的延时项目同步更新到全部卡片");
        batchApply.Click += (_, _) => ApplyDelayToAll(batchDelayBox, batchMode.SelectedIndex == 1);
        // 统一延时控件成组，锁定状态下整体禁用。
        var batchPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        batchPanel.Children.Add(batchLabel);
        batchPanel.Children.Add(batchMode);
        batchPanel.Children.Add(batchDelayBox);
        batchPanel.Children.Add(batchUnit);
        batchPanel.Children.Add(batchApply);

        var separator = new Border
        {
            Width = 1,
            Height = 24,
            Background = new SolidColorBrush(Color.Parse("#E1E9E4")),
            Margin = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(run);
        row.Children.Add(step);
        row.Children.Add(pickAbsolute);
        row.Children.Add(save);
        row.Children.Add(saveAs);
        row.Children.Add(separator);
        row.Children.Add(batchPanel);
        _batchPanel = batchPanel;
        _batchSeparator = separator;

        // 精简步进视图下才出现的「展开」按钮：一键恢复完整窗口，继续编辑其它卡片。
        var expand = MakeIconButton("M4,9 V4 H9 M20,9 V4 H15 M4,15 V20 H9 M20,15 V20 H15", "退出精简步进视图：恢复完整窗口（显示全部卡片、积木箱与统一延时）", "#14201A");
        expand.IsVisible = false;
        expand.Click += (_, _) => SetCompactStepMode(false);
        _expandButton = expand;
        row.Children.Add(expand);

        var toolbar = new Grid
        {
            Margin = new Thickness(0, 12, 0, 0)
        };
        toolbar.Children.Add(row);

        void ApplyLock(bool locked)
        {
            _locked = locked;
            _blocks.IsHitTestVisible = !locked;
            foreach (var tool in toolbox.Children.OfType<Button>().Where(button => !ReferenceEquals(button, lockButton)))
            {
                tool.IsEnabled = !locked;
                tool.Opacity = locked ? 0.55 : 1;
            }
            batchPanel.IsEnabled = !locked;
            batchPanel.Opacity = locked ? 0.55 : 1;
            pickAbsolute.IsEnabled = !locked;
            if (lockButton.Content is Avalonia.Controls.Shapes.Path icon)
            {
                icon.Data = Geometry.Parse(LockIconPath(locked));
                icon.Stroke = new SolidColorBrush(Color.Parse(locked ? "#C0392B" : "#12A56B"));
            }
            ToolTip.SetTip(lockButton, locked ? "已锁定：点击解锁后可编辑" : "已解锁：点击锁定，防止误改");
            SetStatus(locked ? "已锁定，点击积木箱右侧锁图标解锁后可编辑卡片。" : "已解锁，可以编辑卡片，修改后记得保存。");
        }
        lockButton.Click += (_, _) => ApplyLock(!_locked);
        _applyLock = ApplyLock;

        _status.Text = string.Empty;
        _status.FontSize = 12;
        _status.Margin = new Thickness(0, 8, 0, 0);
        _status.TextWrapping = TextWrapping.Wrap;
        _status.Foreground = new SolidColorBrush(Color.Parse("#66756D"));

        Closed += (_, _) =>
        {
            _closed = true;
            var picker = _virtualPicker;
            _virtualPicker = null;
            picker?.Close();
        };

        // F10 步进改为全局热键：执行完一步后即使焦点在目标程序上，也能直接再按 F10 继续，
        // 不需要先用鼠标点回积木窗口。
        Opened += (_, _) =>
        {
            if (_hooks == null)
            {
                return;
            }
            _hooks.StepRequested += OnGlobalStepRequested;
            // 多开流程窗时按窗口数开关热键：关掉其中一个不应影响其它窗口的 F10。
            s_openWindows++;
            _hooks.StepHotkeyEnabled = true;
        };
        Closed += (_, _) =>
        {
            if (_hooks == null)
            {
                return;
            }
            _hooks.StepRequested -= OnGlobalStepRequested;
            s_openWindows = Math.Max(0, s_openWindows - 1);
            _hooks.StepHotkeyEnabled = s_openWindows > 0;
        };

        // 积木流程页快捷键：F5 执行当前动作、F10 步进（与常见调试器习惯一致）。
        KeyDown += OnWindowKeyDown;

        var bottom = new StackPanel();
        bottom.Children.Add(toolbar);
        bottom.Children.Add(_status);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(16)
        };
        root.Children.Add(header);
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Grid.SetRow(bottom, 2);
        root.Children.Add(bottom);
        Content = root;

        ApplyLock(true);
        RenderBlocks();
    }

    /// <summary>生成一个仅含图标的方形按钮，并挂上悬浮提示（鼠标悬停显示）。</summary>
    private static Button MakeIconButton(string data, string tooltip, string stroke, bool primary = false)
    {
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data),
            Stroke = new SolidColorBrush(Color.Parse(stroke)),
            StrokeThickness = 1.8,
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var button = new Button
        {
            Content = icon,
            Width = 36,
            Height = 36,
            Padding = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        button.Classes.Add("btn");
        button.Classes.Add(primary ? "btn-primary" : "btn-ghost");
        ToolTip.SetTip(button, tooltip);
        return button;
    }

    /// <summary>锁图标路径：锁定为闭合锁梁，解锁为开口锁梁。</summary>
    private static string LockIconPath(bool locked)
        => locked
            ? "M7,11 H17 A1.5,1.5 0 0 1 18.5,12.5 V19 A1.5,1.5 0 0 1 17,20.5 H7 A1.5,1.5 0 0 1 5.5,19 V12.5 A1.5,1.5 0 0 1 7,11 Z M8.5,11 V8 A3.5,3.5 0 0 1 15.5,8 V11"
            : "M7,11 H17 A1.5,1.5 0 0 1 18.5,12.5 V19 A1.5,1.5 0 0 1 17,20.5 H7 A1.5,1.5 0 0 1 5.5,19 V12.5 A1.5,1.5 0 0 1 7,11 Z M8.5,11 V8 A3.5,3.5 0 0 1 15.5,8";

    private void RenderBlocks()
    {
        _blocks.Children.Clear();
        _cards.Clear();
        _cardStyles.Clear();
        // 步骤被增删（保存 / 重载 / 删除 / 撤销）后下标可能越界，渲染前统一收敛。
        ClampSelection();
        if (_project.Steps.Count == 0)
        {
            _blocks.Children.Add(new TextBlock
            {
                Text = "项目还没有节点。",
                Foreground = new SolidColorBrush(Color.Parse("#66756D")),
                Margin = new Thickness(6)
            });
            return;
        }

        if (_compact)
        {
            // 精简步进视图只渲染当前卡片：长流程也不会把窗口撑高，避免遮挡目标程序。
            var only = _selected >= 0 && _selected < _project.Steps.Count ? _selected : 0;
            var current = _project.Steps[only];
            current.Name = LocalizeName(current.Name);
            var single = BuildCard(current, only, true);
            _cards.Add(single);
            _blocks.Children.Add(single);
            return;
        }

        for (var i = 0; i < _project.Steps.Count; i++)
        {
            var step = _project.Steps[i];
            step.Name = LocalizeName(step.Name);
            var card = BuildCard(step, i, i == _selected);
            _cards.Add(card);
            _blocks.Children.Add(card);
        }
    }

    /// <summary>
    /// 精简步进视图开关：开启时只保留当前卡片与底部按钮行，隐藏标题、提示、积木箱和统一延时，
    /// 并把窗口高度收缩到内容大小，尽量少遮挡正在被调试的目标程序。
    /// </summary>
    private void SetCompactStepMode(bool compact)
    {
        if (_compact == compact)
        {
            return;
        }
        _compact = compact;
        _headerPanel.IsVisible = !compact;
        _batchPanel.IsVisible = !compact;
        _batchSeparator.IsVisible = !compact;
        _expandButton.IsVisible = compact;
        if (compact)
        {
            // 高度随内容收缩；宽度略窄但卡片字段仍能完整显示。
            Width = 560;
            MinWidth = 420;
            MinHeight = 0;
            // 卡片很高（展开详情）时也别让窗口顶出屏幕。
            var screen = Screens.Primary;
            MaxHeight = screen != null
                ? Math.Max(220, screen.WorkingArea.Height / screen.Scaling - 80)
                : 900;
            SizeToContent = SizeToContent.Height;
            // 精简视图隐藏了锁图标：自动解锁，保证边步进边修正当前卡片（坐标、找图、上下移）。
            if (_locked)
            {
                _applyLock?.Invoke(false);
            }
            SetStatus("已进入精简步进视图：只显示当前卡片与按钮行，点右侧「展开」可恢复完整窗口。");
        }
        else
        {
            SizeToContent = SizeToContent.Manual;
            MaxHeight = double.PositiveInfinity;
            Width = 620;
            Height = 680;
            MinWidth = 520;
            MinHeight = 520;
            SetStatus("已恢复完整窗口。");
        }
        RenderBlocks();
        ScrollToCard(_selected);
    }

    /// <summary>
    /// 把指定卡片滚动到可视区顶部（留一点间距），让步进后的当前卡片完整显示。
    /// BringIntoView 只做最小滚动，卡片经常卡在底部只露出半张，所以这里直接算偏移量。
    /// </summary>
    private void ScrollToCard(int index)
    {
        // 精简视图里只渲染了一张卡片，下标固定为 0。
        if (_compact && _cards.Count > 0)
        {
            index = 0;
        }
        if (index < 0 || index >= _cards.Count || _scroll == null)
        {
            return;
        }
        var card = _cards[index];
        // 等这一轮渲染/布局完成后再定位，否则拿到的还是旧坐标。
        void Align(int retry)
        {
            var position = card.TranslatePoint(new Point(0, 0), _blocks);
            var viewport = _scroll!.Viewport.Height;
            var extent = _scroll.Extent.Height;
            if (position == null || viewport <= 0 || extent <= 0)
            {
                // 布局还没算完：再等一轮；仍失败就退回最小滚动。
                if (retry > 0)
                {
                    Dispatcher.UIThread.Post(() => Align(retry - 1), DispatcherPriority.Background);
                }
                else
                {
                    card.BringIntoView();
                }
                return;
            }
            var target = Math.Max(0, position.Value.Y - 6);
            _scroll.Offset = new Vector(_scroll.Offset.X, Math.Min(target, Math.Max(0, extent - viewport)));
        }
        Dispatcher.UIThread.Post(() => Align(1), DispatcherPriority.Loaded);
    }

    /// <summary>构建单张卡片：名称栏配色、内联编辑字段、延时框与右键菜单，与服务器端编辑器保持一致。</summary>
    private Control BuildCard(StepDoc step, int index, bool selected)
    {
        var accent = Color.Parse(ColorOf(step.Type));
        var accentBrush = new SolidColorBrush(accent);
        var muted = new SolidColorBrush(Color.Parse("#66756D"));

        var stripe = new Border
        {
            Width = 4,
            Background = accentBrush,
            CornerRadius = new CornerRadius(2)
        };

        var pillText = new TextBlock
        {
            Text = StepTypeLabel(step),
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = accentBrush
        };
        var pill = new Border
        {
            Background = new SolidColorBrush(Blend(accent, Colors.White, 0.13)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 2),
            Margin = new Thickness(0, 0, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = pillText
        };

        var nameBox = new TextBox
        {
            Text = step.Name ?? "",
            Watermark = "节点名称",
            Width = 132,
            Height = 24,
            MinHeight = 0,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = accentBrush,
            Background = new SolidColorBrush(Blend(accent, Colors.White, 0.10)),
            BorderBrush = new SolidColorBrush(Blend(accent, Colors.White, 0.30)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        nameBox.TextChanged += (_, _) => step.Name = nameBox.Text ?? "";
        nameBox.LostFocus += (_, _) => SetStatus("节点名称已修改，点击保存后生效。");

        var summary = new TextBlock
        {
            Text = Summary(step),
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = muted
        };

        var mainRow = new WrapPanel { Orientation = Orientation.Horizontal };
        mainRow.Children.Add(pill);
        mainRow.Children.Add(Cell(nameBox));
        foreach (var field in BuildFields(step, summary, pillText))
        {
            mainRow.Children.Add(field);
        }

        // 上移 / 下移放在卡片右上角（靠右对齐）：不依赖拖拽，任何情况下都能调整顺序。
        var moveButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4, 0, 0, 0)
        };
        var up = MakeMiniButton("M12,6 V18 M6,12 L12,6 L18,12", "上移一张卡片", "#5C6B63");
        up.IsEnabled = index > 0;
        // 阻止冒泡到卡片：否则按下会先触发选中重绘，按钮在松手前被重建，点击丢失。
        up.PointerPressed += (_, e) => e.Handled = true;
        up.Click += (_, _) => MoveStep(index, index - 1);
        moveButtons.Children.Add(up);
        var down = MakeMiniButton("M12,6 V18 M6,12 L12,18 L18,12", "下移一张卡片", "#5C6B63");
        down.IsEnabled = index < _project.Steps.Count - 1;
        down.PointerPressed += (_, e) => e.Handled = true;
        down.Click += (_, _) => MoveStep(index, index + 1);
        moveButtons.Children.Add(down);

        var headRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(moveButtons, Dock.Right);
        headRow.Children.Add(moveButtons);
        headRow.Children.Add(mainRow);

        var content = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        content.Children.Add(headRow);
        content.Children.Add(summary);
        content.Children.Add(BuildBottomRow(step, index, summary));
        if (_expanded.Contains(StepKey(step, index)))
        {
            content.Children.Add(BuildDetails(step));
        }

        // 左侧信息栏：流程编号 + 本卡时长 + 累计时长，后面用竖线分隔内容。
        var cumulativeMs = 0;
        for (var i = 0; i <= index && i < _project.Steps.Count; i++)
        {
            cumulativeMs += CardDurationMs(_project.Steps[i]);
        }

        var meta = new StackPanel
        {
            Width = 62,
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        meta.Children.Add(new TextBlock
        {
            Text = $"#{index + 1}",
            FontSize = 12.5,
            FontWeight = FontWeight.Bold,
            Foreground = accentBrush,
            HorizontalAlignment = HorizontalAlignment.Right
        });
        meta.Children.Add(new TextBlock
        {
            Text = FormatDuration(CardDurationMs(step)),
            FontSize = 10.5,
            Foreground = muted,
            HorizontalAlignment = HorizontalAlignment.Right
        });
        meta.Children.Add(new TextBlock
        {
            Text = "共 " + FormatDuration(cumulativeMs),
            FontSize = 10.5,
            Foreground = muted,
            HorizontalAlignment = HorizontalAlignment.Right
        });

        // 左侧信息栏只是展示编号与时长；卡片顺序统一用右上角的上移 / 下移按钮调整。
        meta.Background = Brushes.Transparent;

        var metaSeparator = new Border
        {
            Width = 1,
            Background = new SolidColorBrush(Color.Parse("#D8E2DC")),
            Margin = new Thickness(0, 2, 10, 2),
            VerticalAlignment = VerticalAlignment.Stretch
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*") };
        grid.Children.Add(meta);
        Grid.SetColumn(metaSeparator, 1);
        grid.Children.Add(metaSeparator);
        Grid.SetColumn(stripe, 2);
        grid.Children.Add(stripe);
        Grid.SetColumn(content, 3);
        grid.Children.Add(content);

        var card = new Border
        {
            Background = new SolidColorBrush(Blend(accent, Colors.White, selected ? 0.12 : 0.06)),
            BorderBrush = new SolidColorBrush(selected ? accent : Blend(accent, Color.Parse("#E1E8E4"), 0.35)),
            BorderThickness = new Thickness(selected ? 2 : 1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7),
            Margin = new Thickness(0, 0, 0, 4),
            // 与服务器端一致：停用的卡片整体变淡，执行时会被跳过。
            Opacity = step.Enabled ? 1 : 0.55,
            Child = grid,
            ContextMenu = BuildMenu(step, index)
        };
        card.PointerPressed += (_, _) =>
        {
            if (_selected == index)
            {
                return;
            }
            _selected = index;
            // 只刷新选中样式：全量重建会让已打开的右键菜单变孤儿、输入框丢焦点，长流程还会卡顿。
            ApplySelectionStyles();
            SetStatus($"已选中 #{index + 1} {StepTypeLabel(step)}，可拾取坐标或用当前鼠标位置校准。");
        };
        _cardStyles.Add((card, accent));
        return card;
    }

    /// <summary>按当前选中下标刷新每张卡片的背景与边框，不重建控件。</summary>
    private void ApplySelectionStyles()
    {
        for (var i = 0; i < _cardStyles.Count; i++)
        {
            var (card, accent) = _cardStyles[i];
            var selected = _compact ? i == 0 : i == _selected;
            card.Background = new SolidColorBrush(Blend(accent, Colors.White, selected ? 0.12 : 0.06));
            card.BorderBrush = new SolidColorBrush(selected ? accent : Blend(accent, Color.Parse("#E1E8E4"), 0.35));
            card.BorderThickness = new Thickness(selected ? 2 : 1);
        }
    }

    /// <summary>找图定位开关（放大镜图标）：亮色=按录制模板微调落点，灰色=严格按录制坐标执行。</summary>
    private Control BuildFindImageToggle(StepDoc step, int index)
    {
        var on = GetBool(step.Params, "findImage", true);
        var color = Color.Parse(on ? "#12A56B" : "#9AA6A0");
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M10.5,4 A6.5,6.5 0 1 1 10.5,17 A6.5,6.5 0 1 1 10.5,4 M15.5,15.6 L20.4,20.5"),
            Stroke = new SolidColorBrush(color),
            StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round,
            Stretch = Stretch.Uniform,
            Width = 13,
            Height = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var button = new Button
        {
            Content = icon,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(on ? Colors.White : Color.Parse("#F4F6F5")),
            BorderBrush = new SolidColorBrush(Color.Parse("#DDE5E0")),
            BorderThickness = new Thickness(1),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        ToolTip.SetTip(button, on
            ? "找图定位：开（按录制模板微调落点），点击关闭"
            : "找图定位：关（严格按录制坐标执行），点击开启");
        button.Click += (_, _) =>
        {
            SetParam(step, "findImage", JsonSerializer.SerializeToElement(!on));
            RenderBlocks();
            SetStatus($"#{index + 1} 找图定位已{(on ? "关闭" : "开启")}，点击保存后生效。");
        };
        return button;
    }

    /// <summary>卡片右下角操作区：启用 → 找图 → 复制 → 删除 → 详情，顺序与服务器端编辑器一致。</summary>
    private Control BuildActions(StepDoc step, int index)
    {
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };

        var enabled = step.Enabled;
        var power = MakeMiniButton(
            "M12,3 V12 M18.4,6.6 A9,9 0 1 1 5.6,6.6",
            enabled ? "卡片状态：已启用（点击停用，执行时跳过本卡片）" : "卡片状态：已停用（点击启用）",
            enabled ? "#12A56B" : "#9AA6A0",
            enabled);
        power.Click += (_, _) => ToggleStepEnabled(step, index);
        actions.Children.Add(power);

        if (step.Type is "click" or "drag")
        {
            actions.Children.Add(BuildFindImageToggle(step, index));
        }

        var duplicate = MakeMiniButton(
            "M8,4 H17 A2,2 0 0 1 19,6 V15 M5,8 H14 A2,2 0 0 1 16,10 V19 A2,2 0 0 1 14,21 H5 A2,2 0 0 1 3,19 V10 A2,2 0 0 1 5,8",
            "复制卡片：在当前卡片后面插入一份副本",
            "#5C6B63");
        duplicate.Click += (_, _) => DuplicateStep(index);
        actions.Children.Add(duplicate);

        var remove = MakeMiniButton("M6,6 L18,18 M18,6 L6,18", "删除卡片（删除前需确认）", "#C0392B");
        remove.Click += async (_, _) => await DeleteStepConfirmedAsync(index);
        actions.Children.Add(remove);

        var expanded = _expanded.Contains(StepKey(step, index));
        var details = new Button
        {
            Content = expanded ? "收起" : "详情",
            Height = 24,
            MinHeight = 0,
            FontSize = 11,
            Padding = new Thickness(8, 0),
            // 与卡片其它小按钮统一：同高、同圆角、同边框颜色。
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.Parse("#F4F6F5")),
            BorderBrush = new SolidColorBrush(Color.Parse("#DDE5E0")),
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        details.Classes.Add("btn");
        details.Classes.Add("btn-ghost");
        ToolTip.SetTip(details, "展开或收起卡片详情（定位方式、窗口信息、找图参考、错误处理）");
        details.Click += (_, _) => ToggleDetails(step, index);
        actions.Children.Add(details);

        return actions;
    }

    /// <summary>生成 24×24 的小图标按钮，与卡片右下角操作区的尺寸保持一致。</summary>
    private static Button MakeMiniButton(string data, string tooltip, string stroke, bool on = false)
    {
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data),
            Stroke = new SolidColorBrush(Color.Parse(stroke)),
            StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round,
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var button = new Button
        {
            Content = icon,
            Width = 24,
            Height = 24,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(on ? Colors.White : Color.Parse("#F4F6F5")),
            BorderBrush = new SolidColorBrush(Color.Parse("#DDE5E0")),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        ToolTip.SetTip(button, tooltip);
        return button;
    }

    private string StepKey(StepDoc step, int index)
        => string.IsNullOrEmpty(step.Id) ? "idx:" + index : step.Id;

    /// <summary>启用/停用卡片：停用后执行与步进都会跳过，与服务器端「启用」开关一致。</summary>
    private void ToggleStepEnabled(StepDoc step, int index)
    {
        step.Enabled = !step.Enabled;
        RenderBlocks();
        SetStatus(step.Enabled
            ? $"已启用 #{index + 1}，点击保存后生效。"
            : $"已停用 #{index + 1}（执行时跳过），点击保存后生效。");
    }

    /// <summary>复制卡片：副本紧跟在当前卡片后面，与服务器端「复制卡片」一致。</summary>
    private void DuplicateStep(int index)
    {
        if (index < 0 || index >= _project.Steps.Count)
        {
            return;
        }
        var copy = CloneStep(_project.Steps[index]);
        copy.Id = "n" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var insert = index + 1;
        _project.Steps.Insert(insert, copy);
        _selected = insert;
        RenderBlocks();
        SetStatus($"已复制卡片到 #{insert + 1}，点击保存后生效。");
    }

    /// <summary>删除卡片前二次确认，与服务器端一致；确认后点击保存才真正生效。</summary>
    private async Task DeleteStepConfirmedAsync(int index)
    {
        if (index < 0 || index >= _project.Steps.Count)
        {
            return;
        }
        var step = _project.Steps[index];
        var confirm = new ConfirmWindow(
            "删除卡片",
            $"确定删除卡片 {index + 1}「{StepTypeLabel(step)}」吗？删除后需点击保存才会生效。",
            "删除");
        // 打开积木流程时主窗口会进入 mini 置顶模式，普通子窗口容易被积木流程压在下层，
        // 这里显式置顶，保证确认窗始终显示在积木流程之上。
        confirm.Topmost = true;
        bool confirmed;
        try
        {
            confirmed = await confirm.ShowDialog<bool>(this);
        }
        catch (Exception ex)
        {
            // 弹窗在流程窗已关闭 / 属主失效等情况下可能抛异常，
            // 这里必须自行消化：async 事件处理器里的未捕获异常会让整个进程崩溃。
            SetStatus("删除确认弹窗打开失败：" + ex.Message);
            return;
        }
        if (confirmed)
        {
            // 等待确认期间流程可能被改动（重载 / 保存），删除前重新校验下标。
            if (index >= 0 && index < _project.Steps.Count)
            {
                DeleteStep(index);
            }
        }
    }

    private void ToggleDetails(StepDoc step, int index)
    {
        var key = StepKey(step, index);
        if (!_expanded.Remove(key))
        {
            _expanded.Add(key);
        }
        RenderBlocks();
    }

    /// <summary>详情区：展示定位方式、窗口信息、找图参考与错误处理，与服务器端卡片详情保持一致。</summary>
    private Control BuildDetails(StepDoc step)
    {
        var muted = new SolidColorBrush(Color.Parse("#66756D"));
        var rows = new StackPanel { Spacing = 2 };
        void Line(string label, string value)
        {
            rows.Children.Add(new TextBlock
            {
                FontSize = 11,
                Foreground = muted,
                TextWrapping = TextWrapping.Wrap,
                Text = label + "：" + (string.IsNullOrWhiteSpace(value) ? "—" : value)
            });
        }

        var locator = step.Locator;
        var human = step.Type is "human_assist" or "human_input" or "human_choice";
        if (human)
        {
            Line("提示", GetString(step.Params, "prompt", ""));
            if (step.Type == "human_input")
            {
                Line("预填内容", GetString(step.Params, "default", ""));
            }
            if (step.Type == "human_choice")
            {
                Line("选项", ChoiceOptionsText(step.Params));
            }
            Line("目标坐标", HumanPointText(step).TrimStart(' ', '·', ' '));
            Line("执行方式", step.Type == "human_assist"
                ? "回放时先把光标移到目标坐标，再弹出置顶窗口；点「继续」后重新锁定键鼠执行下一张卡片"
                : "回放时先点击坐标激活录入点，再弹窗录入；点「继续」后重新点击录入点并粘贴录入内容");
        }
        var windowMode = locator?.Mode == "window";
        if (!human)
        {
            Line("定位方式", windowMode ? "窗口相对" : "绝对坐标");
            if (windowMode)
            {
                Line("窗口标题", locator?.Window?.TitleRegex ?? "");
                if (!string.IsNullOrWhiteSpace(locator?.Window?.ClassName))
                {
                    Line("窗口类名", locator!.Window!.ClassName);
                }
                if (!string.IsNullOrWhiteSpace(locator?.Window?.Process))
                {
                    Line("进程名", locator!.Window!.Process);
                }
                Line("窗口偏移", $"{locator.Offset?.Dx ?? 0}, {locator.Offset?.Dy ?? 0}");
            }
            else
            {
                Line("绝对坐标", $"{locator?.Absolute?.X ?? 0}, {locator?.Absolute?.Y ?? 0}");
            }
            var template = GetString(step.Params, "template", "");
            Line("找图参考", string.IsNullOrEmpty(template) ? "未录制参考图" : "已保存参考图，执行时自动校正落点");
        }
        var onError = step.OnError;
        if (onError != null)
        {
            Line("错误处理", onError.Action == "retry"
                ? $"重试 {onError.Count} 次，间隔 {onError.IntervalMs} ms"
                : "停止执行");
        }

        return new Border
        {
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(8, 6),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.Parse("#F7FAF8")),
            BorderBrush = new SolidColorBrush(Color.Parse("#E5ECE8")),
            BorderThickness = new Thickness(1),
            Child = rows
        };
    }

    /// <summary>只执行当前选中的卡片，用于手工验证单个动作。</summary>
    private async Task ExecuteSelectedAsync()
    {
        if (_running)
        {
            SetStatus("正在执行，请稍候。");
            return;
        }
        if (_selected < 0 || _selected >= _project.Steps.Count)
        {
            SetStatus("请先在列表中点击选择要验证的卡片。");
            return;
        }

        var step = _project.Steps[_selected];
        var single = new ProjectDoc
        {
            Id = _project.Id,
            Name = _project.Name,
            Steps = new List<StepDoc> { step }
        };

        _running = true;
        try
        {
            SetStatus($"执行当前动作 #{_selected + 1} {StepTypeLabel(step)}…");
            await RunSingleAsync(single);
            SetStatus("当前动作执行完成。");
        }
        catch (OperationCanceledException)
        {
            SetStatus("执行已停止。");
        }
        catch (Exception ex)
        {
            SetStatus("执行失败：" + ex.Message);
        }
        finally
        {
            _running = false;
        }
    }

    /// <summary>
    /// 步进执行：先执行当前选中的卡片，执行完成后自动选中下一张启用的卡片，
    /// 方便逐张验证、随时用「拾取坐标」修正后再点步进继续。没有选中时从第一张启用卡片开始。
    /// </summary>
    private async Task StepForwardAsync()
    {
        if (_closed)
        {
            // 窗口已关闭：不再执行任何键鼠注入，也不操作已销毁的控件。
            return;
        }
        if (_running)
        {
            SetStatus("正在执行，请稍候。");
            return;
        }
        if (_project.Steps.Count == 0)
        {
            SetStatus("项目还没有卡片。");
            return;
        }
        // 未选中或当前卡片已禁用时，落到第一张启用的卡片。
        if (_selected < 0 || _selected >= _project.Steps.Count || !_project.Steps[_selected].Enabled)
        {
            _selected = NextEnabledIndex(0) ?? -1;
            if (_selected < 0)
            {
                SetStatus("没有可执行的启用卡片。");
                return;
            }
            RenderBlocks();
        }

        var step = _project.Steps[_selected];
        var single = new ProjectDoc
        {
            Id = _project.Id,
            Name = _project.Name,
            Steps = new List<StepDoc> { step }
        };
        var executedIndex = _selected;

        _running = true;
        try
        {
            // 步进调试自动切到精简视图：只留当前卡片和按钮行，减少对目标程序的遮挡。
            SetCompactStepMode(true);
            ScrollToCard(executedIndex);
            SetStatus($"步进执行 #{executedIndex + 1} {StepTypeLabel(step)}…");
            await RunSingleAsync(single);
            // 执行成功后跳到下一张启用的卡片，便于继续验证或随时修正。
            var next = NextEnabledIndex(executedIndex + 1);
            if (next != null)
            {
                _selected = next.Value;
                RenderBlocks();
                ScrollToCard(_selected);
                SetStatus($"#{executedIndex + 1} 执行完成，已跳到 #{next.Value + 1} {StepTypeLabel(_project.Steps[next.Value])}，可修正后再次点步进继续。");
            }
            else
            {
                SetStatus($"#{executedIndex + 1} 执行完成（已是最后一张启用卡片），可修正后从任意卡片继续步进。");
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("步进执行已停止。");
        }
        catch (Exception ex)
        {
            SetStatus($"步进执行 #{executedIndex + 1} 失败：" + ex.Message);
        }
        finally
        {
            _running = false;
        }
    }

    /// <summary>
    /// 执行单张卡片前先最小化积木窗口，把前台交还给目标应用。
    /// 快捷键与文本（Ctrl+V）都是发给当前前台窗口的；若积木窗口保持在前台，
    /// 录制的快捷键会被积木窗口自己吃掉，表现为「没有反应、没有动作」。
    /// 执行结束再恢复窗口并聚焦回去。
    /// </summary>
    private async Task RunSingleAsync(ProjectDoc single)
    {
        // 单步/调试属于人工操作：上报“人工任务中”，供服务端终端页展示。
        ClientActivity.Set(ClientActivity.Manual, _project.Name);
        try
        {
            await RunSingleCoreAsync(single);
        }
        finally
        {
            ClientActivity.Reset();
        }
    }

    private async Task RunSingleCoreAsync(ProjectDoc single)
    {
        // 只有键盘类动作（快捷键、文本）依赖前台窗口；鼠标类动作按坐标注入，不受焦点影响。
        var needsForeground = single.Steps.Count > 0 && single.Steps[0].Type is "hotkey" or "text";
        if (!needsForeground)
        {
            await _runOnce(single);
            return;
        }

        var previous = WindowState;
        WindowState = WindowState.Minimized;
        try
        {
            await Task.Delay(120); // 等待系统完成前台窗口切换
            await _runOnce(single);
        }
        finally
        {
            WindowState = previous == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            Activate();
        }
    }

    /// <summary>
    /// 窗口级快捷键：F5 执行当前选中动作，F10 步进到下一张。
    /// 在文本框内编辑名称/按键/延时时不拦截，避免影响正常输入。
    /// </summary>
    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox)
        {
            return;
        }
        var pressed = AvaloniaShortcutKeys.Compose(e);
        if (pressed == null)
        {
            return;
        }
        // 执行当前动作与步进都走快捷键设置里的绑定（默认 F5 / F10），避免与用户自定义冲突。
        if (ShortcutKeys.Matches(_shortcuts.Get(ShortcutAction.ExecuteCurrent), pressed))
        {
            e.Handled = true;
            await ExecuteSelectedAsync();
        }
        else if (ShortcutKeys.Matches(_shortcuts.Get(ShortcutAction.StepForward), pressed))
        {
            e.Handled = true;
            await StepForwardAsync();
        }
    }

    /// <summary>从 start 开始（含）向下查找第一张启用的卡片索引，找不到返回 null。</summary>
    private int? NextEnabledIndex(int start)
    {
        for (var i = Math.Max(0, start); i < _project.Steps.Count; i++)
        {
            if (_project.Steps[i].Enabled)
            {
                return i;
            }
        }
        return null;
    }

    /// <summary>底部「统一延时」输入框的显示值：按选中的延时类型取第一张卡片的秒数。</summary>
    private string BatchDelayText(int mode)
    {
        var ms = _project.Steps.Count == 0
            ? (mode == 0 ? DefaultDelayMs : 0)
            : (mode == 0 ? DelayMs(_project.Steps[0]) : AfterMs(_project.Steps[0]));
        return (ms / 1000.0).ToString("0.#", CultureInfo.InvariantCulture);
    }

    /// <summary>一键把所有卡片的「延时执行」或「延时跳转」统一为指定秒数。</summary>
    private void ApplyDelayToAll(TextBox box, bool afterDelay)
    {
        if (!double.TryParse((box.Text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            seconds = afterDelay ? 0 : 1;
        }
        var ms = Math.Max(0, (int)Math.Round(seconds * 1000));
        foreach (var step in _project.Steps)
        {
            if (afterDelay)
            {
                SetAfterMs(step, ms);
            }
            else
            {
                SetDelayMs(step, ms);
            }
        }
        var display = (ms / 1000.0).ToString("0.#", CultureInfo.InvariantCulture);
        box.Text = display;
        RenderBlocks();
        SetStatus($"已将 {_project.Steps.Count} 个卡片的{(afterDelay ? "延时跳转" : "延时执行")}统一为 {display} 秒，记得保存。");
    }

    private void PickPoint(bool windowMode)
    {
        if (_selected < 0 || _selected >= _project.Steps.Count)
        {
            SetStatus("请先在列表中点击选择一个节点。");
            return;
        }
        var step = _project.Steps[_selected];
        if (step.Type is not ("click" or "drag" or "mouse_home" or "text" or "human_assist" or "human_input" or "human_choice"))
        {
            SetStatus("只有点击、拖动、文本、鼠标归零、人工辅助 / 输入 / 选择节点支持坐标校准。");
            return;
        }

        var (currentX, currentY) = CurrentPickPoint(step);

        _virtualPicker?.Close();
        if (step.Type == "drag")
        {
            PickDragPath(step, currentX, currentY);
            return;
        }
        var picker = new VirtualCursorWindow(currentX, currentY);
        _virtualPicker = picker;
        picker.Confirmed += (x, y) => Dispatcher.UIThread.Post(() =>
        {
            if (_virtualPicker == picker)
            {
                _virtualPicker = null;
            }
            if (!IsVisible)
            {
                return;
            }
            RestoreAfterPick();
            ApplyPoint(step, x, y, windowMode);
        });
        picker.Cancelled += () => Dispatcher.UIThread.Post(() =>
        {
            if (_virtualPicker == picker)
            {
                _virtualPicker = null;
            }
            if (!IsVisible)
            {
                return;
            }
            RestoreAfterPick();
            SetStatus("已取消修改坐标。");
        });

        SetStatus("拖动屏幕上的虚拟鼠标调整坐标，Enter 或双击确认，Esc 取消。");
        WindowState = WindowState.Minimized;
        picker.Show();
    }

    private void RestoreAfterPick()
    {
        WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>拖动节点拾取：一次「按下起点 → 移动 → 松开终点」手势，自动写回起点与位移。</summary>
    private void PickDragPath(StepDoc step, int currentX, int currentY)
    {
        var picker = new VirtualCursorWindow(currentX, currentY, dragMode: true);
        _virtualPicker = picker;
        picker.DragConfirmed += (sx, sy, ex, ey) => Dispatcher.UIThread.Post(() =>
        {
            if (_virtualPicker == picker)
            {
                _virtualPicker = null;
            }
            if (!IsVisible)
            {
                return;
            }
            RestoreAfterPick();
            ApplyDragPath(step, sx, sy, ex, ey);
        });
        picker.Cancelled += () => Dispatcher.UIThread.Post(() =>
        {
            if (_virtualPicker == picker)
            {
                _virtualPicker = null;
            }
            if (!IsVisible)
            {
                return;
            }
            RestoreAfterPick();
            SetStatus("已取消拾取拖动路径。");
        });

        SetStatus("在起点按住左键，拖到终点后松开，自动记录起点与位移；Esc 取消。");
        WindowState = WindowState.Minimized;
        picker.Show();
    }

    private void ApplyDragPath(StepDoc step, int startX, int startY, int endX, int endY)
    {
        var absolute = EnsureAbsolute(step);
        absolute.X = startX;
        absolute.Y = startY;
        step.Locator!.Mode = "absolute";
        step.Locator.Window = null;
        step.Locator.Offset = null;
        UseExactCoordinate(step);
        SetParam(step, "dx", JsonSerializer.SerializeToElement(endX - startX));
        SetParam(step, "dy", JsonSerializer.SerializeToElement(endY - startY));
        // 执行时 path 优先于 dx/dy，必须清掉旧路径，否则拾取的终点不生效。
        step.Params!.Remove("path");
        RenderBlocks();
        SetStatus($"拖动路径已更新：起点 ({startX}, {startY}) → 终点 ({endX}, {endY})，位移 ({endX - startX}, {endY - startY})，记得保存。");
    }

    /// <summary>计算节点实际执行位置；窗口相对模式下按窗口偏移换算，保证浮层起点与执行点一致。</summary>
    private static (int X, int Y) CurrentPickPoint(StepDoc step)
    {
        if (step.Type == "mouse_home")
        {
            return (GetInt(step.Params, "x", 0), GetInt(step.Params, "y", 0));
        }
        var locator = step.Locator;
        var x = locator?.Absolute?.X ?? 0;
        var y = locator?.Absolute?.Y ?? 0;
        if (locator != null
            && string.Equals(locator.Mode, "window", StringComparison.OrdinalIgnoreCase)
            && locator.Window is { } window
            && locator.Offset is { } offset)
        {
            var found = PlatformFactory.WindowLocator.Find(
                new WindowQuery(window.TitleRegex, window.ClassName, window.Process));
            if (found != null)
            {
                return (found.Left + offset.Dx, found.Top + offset.Dy);
            }
        }
        return (x, y);
    }

    private void ApplyPoint(StepDoc step, int x, int y, bool windowMode)
    {
        if (step.Type == "mouse_home")
        {
            step.Params ??= new Dictionary<string, JsonElement>();
            step.Params["x"] = JsonSerializer.SerializeToElement(x);
            step.Params["y"] = JsonSerializer.SerializeToElement(y);
            RenderBlocks();
            SetStatus($"归零坐标已更新为 ({x}, {y})，记得保存。");
            return;
        }

        step.Locator ??= new LocatorDoc();
        step.Locator.Absolute = new AbsoluteDoc { X = x, Y = y };
        UseExactCoordinate(step);
        if (!windowMode)
        {
            // 切换为绝对坐标时清掉旧的窗口偏移，避免执行时仍按窗口相对坐标定位。
            step.Locator.Mode = "absolute";
            step.Locator.Window = null;
            step.Locator.Offset = null;
            RenderBlocks();
            SetStatus($"绝对坐标已更新为 ({x}, {y})，执行时按精确坐标点击，记得保存。");
            return;
        }

        var window = PlatformFactory.WindowLocator.GetAtPoint(x, y);
        if (window == null)
        {
            step.Locator.Mode = "absolute";
            step.Locator.Window = null;
            step.Locator.Offset = null;
            RenderBlocks();
            SetStatus("点击位置没有可用窗口，已更新绝对坐标。");
            return;
        }
        step.Locator.Mode = "window";
        step.Locator.Window = new WindowDoc
        {
            TitleRegex = NormalizeTitle(window.Title),
            ClassName = window.ClassName,
            Process = window.Process
        };
        step.Locator.Offset = new OffsetDoc
        {
            Dx = x - window.Left,
            Dy = y - window.Top
        };
        RenderBlocks();
        SetStatus($"已拾取窗口「{NormalizeTitle(window.Title)}」，相对偏移 ({x - window.Left}, {y - window.Top})，记得保存。");
    }

    /// <summary>手动校准坐标后关闭找图校正，保证执行落点与拾取位置完全一致。</summary>
    private static void UseExactCoordinate(StepDoc step)
    {
        step.Params ??= new Dictionary<string, JsonElement>();
        step.Params["findImage"] = JsonSerializer.SerializeToElement(false);
    }

    private async Task SaveAsync()
    {
        try
        {
            if (_saveLocal != null)
            {
                _project.UpdatedAt = DateTimeOffset.Now;
                // 保存返回的是反序列化出来的新对象：整份替换会把「等待保存期间」用户刚改的
                // 卡片内容丢掉，所以只同步服务端可能改写的元信息，步骤以本地对象为准。
                var saved = await _saveLocal(_project);
                _project.Id = saved.Id;
                _project.UpdatedAt = saved.UpdatedAt;
                ClampSelection();
                RenderBlocks();
                SetStatus("已保存到本地项目库。");
                _log($"流程校准已保存：{_project.Name}");
                return;
            }
            if (_server == null)
            {
                SetStatus("保存失败：未连接服务器且无本地项目。");
                return;
            }
            var updated = await _server.UpdateProjectAsync(_project.Id, _project.Name, _project.Steps, CancellationToken.None);
            _project.Id = updated.Id;
            _project.UpdatedAt = updated.UpdatedAt;
            ClampSelection();
            RenderBlocks();
            SetStatus("已保存到服务器。");
            _log($"流程校准已保存：{_project.Name}");
        }
        catch (Exception ex)
        {
            SetStatus("保存失败：" + ex.Message);
        }
    }

    /// <summary>步骤被增删后把选中下标收敛到合法范围，避免高亮/滚动指向越界卡片。</summary>
    private void ClampSelection()
    {
        _selected = Math.Clamp(_selected, -1, _project.Steps.Count - 1);
    }

    /// <summary>全局 F10 步进：键盘钩子线程回调，切回 UI 线程执行，执行中忽略重复触发。</summary>
    private void OnGlobalStepRequested()
    {
        Dispatcher.UIThread.Post(async () =>
        {
            // 窗口关闭后排队到这里的热键回调直接忽略，不再执行真实键鼠注入。
            if (_closed || _running)
            {
                return;
            }
            await StepForwardAsync();
        });
    }

    /// <summary>另存为：复制当前全部卡片，用新名称创建一个新任务，原任务保持不变；之后保存写入新任务。</summary>
    private async Task SaveAsAsync()
    {
        var dialog = new NamePromptWindow(
            _project.Name + " 副本",
            "另存为新任务",
            "输入新任务名称",
            "会用当前全部卡片创建新任务，原任务保持不变；另存后「保存」写入新任务。");
        dialog.Topmost = true;
        string? name;
        try
        {
            name = await dialog.ShowDialog<string?>(this);
        }
        catch (Exception ex)
        {
            // 弹窗异常不能抛进 async 事件处理器，否则会成为未捕获异常导致进程退出。
            SetStatus("另存为弹窗打开失败：" + ex.Message);
            return;
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }
        name = name.Trim();
        try
        {
            var steps = _project.Steps.Select(CloneStep).ToList();
            if (_saveLocal != null)
            {
                var copy = new ProjectDoc
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = name,
                    Steps = steps,
                    CreatedAt = DateTimeOffset.Now,
                    UpdatedAt = DateTimeOffset.Now
                };
                _project = await _saveLocal(copy);
            }
            else if (_server != null)
            {
                _project = await _server.UploadProjectAsync(name, steps, CancellationToken.None);
            }
            else
            {
                SetStatus("另存失败：未连接服务器且无本地项目。");
                return;
            }
            _selected = -1;
            Title = "积木流程 · " + _project.Name;
            _titleText.Text = _project.Name;
            RenderBlocks();
            SetStatus($"已另存为新任务「{_project.Name}」，后续保存将写入该任务。");
            _log($"流程已另存为新任务：{_project.Name}");
        }
        catch (Exception ex)
        {
            SetStatus("另存失败：" + ex.Message);
        }
    }

    private async Task RefreshAsync()
    {
        try
        {
            if (_reloadLocal != null)
            {
                // 按当前项目 Id 重读：另存为新任务后，刷新要作用于新任务而不是原任务。
                _project = await _reloadLocal(_project.Id);
                _selected = -1;
                RenderBlocks();
                SetStatus("已从本地项目库刷新。");
                return;
            }
            if (_server == null)
            {
                SetStatus("刷新失败：未连接服务器且无本地项目。");
                return;
            }
            _project = await _server.GetProjectAsync(_project.Id, CancellationToken.None);
            _selected = -1;
            RenderBlocks();
            SetStatus("已刷新服务器版本。");
        }
        catch (Exception ex)
        {
            SetStatus("刷新失败：" + ex.Message);
        }
    }

    private void SetStatus(string text)
    {
        _status.Text = text;
        _log("[流程] " + text);
    }

    private static string ColorOf(string type) => type switch
    {
        "click" => "#2F6FED",
        "text" => "#7C3AED",
        "hotkey" => "#C026D3",
        "wait" => "#D97706",
        "mouse_home" => "#0D9488",
        "drag" => "#0891B2",
        "human_assist" => "#B45309",
        "human_input" => "#4338CA",
        "human_choice" => "#BE185D",
        "locate_text" => "#0369A1",
        "if_text" => "#15803D",
        _ => "#64748B"
    };

    private static readonly Regex LegacyButtonName = new(
        @"^(点击|双击|拖动)\s*(left|right|middle)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>将旧录制生成的英文按键名称转换为中文，如“点击 left”→“点击左键”。</summary>
    private static string LocalizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return name;
        }
        return LegacyButtonName.Replace(name, match =>
        {
            var label = match.Groups[2].Value.ToLowerInvariant() switch
            {
                "right" => "右键",
                "middle" => "中键",
                _ => "左键"
            };
            return match.Groups[1].Value + label;
        });
    }

    /// <summary>卡片底行：左侧「延时执行 + 延时跳转」排在同一行，右侧操作按钮（启用 → 找图 → 复制 → 删除 → 详情）。</summary>
    private Control BuildBottomRow(StepDoc step, int index, TextBlock summary)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 2, 0, 0)
        };
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var delay = BuildDelayRow(step, summary);
        delay.Margin = new Thickness(0, 0, 6, 0);
        left.Children.Add(delay);
        // 两种延时之间用极细分隔线区分，避免并排后看成一整块。
        left.Children.Add(new Border
        {
            Width = 1,
            Height = 14,
            Background = new SolidColorBrush(Color.Parse("#DCE5DF")),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        left.Children.Add(BuildAfterDelayRow(step));
        grid.Children.Add(left);
        var actions = BuildActions(step, index);
        Grid.SetColumn(actions, 1);
        actions.VerticalAlignment = VerticalAlignment.Center;
        actions.Margin = new Thickness(8, 0, 0, 0);
        grid.Children.Add(actions);
        return grid;
    }

    private Control BuildDelayRow(StepDoc step, TextBlock summary) => BuildTimeRow(
        "延时执行",
        DelayMs(step),
        "延时执行已修改，点击保存后生效。",
        ms =>
        {
            SetDelayMs(step, ms);
            summary.Text = Summary(step);
        });

    /// <summary>延时跳转：本卡执行完成后等待该时间再执行下一张（默认 0 秒，立即继续）。</summary>
    private Control BuildAfterDelayRow(StepDoc step) => BuildTimeRow(
        "延时跳转",
        AfterMs(step),
        "延时跳转已修改：本卡执行完成后等待该时间再执行下一张，点击保存后生效。",
        ms => SetAfterMs(step, ms));

    /// <summary>时间输入行：标签 + 秒数输入框 + 秒 + 上下微调按钮，供延时执行 / 延时跳转复用。
    /// 尺寸压到最小，保证两种延时并排后不会与右侧操作按钮重叠。</summary>
    private Control BuildTimeRow(string title, int initialMs, string statusText, Action<int> apply)
    {
        var muted = new SolidColorBrush(Color.Parse("#66756D"));
        var line = new SolidColorBrush(Color.Parse("#E3E9E5"));
        var label = InlineLabel(title);
        label.FontSize = 10.5;
        label.Margin = new Thickness(0, 0, 3, 0);

        TextBox? valueBox = null;
        valueBox = MakeCommitBox(FormatSeconds(initialMs), text =>
        {
            var ms = Math.Clamp(ParseSeconds(text), 0, MaxDelayMs);
            apply(ms);
            valueBox!.Text = FormatSeconds(ms);
            SetStatus(statusText);
        }, 26);
        valueBox.BorderThickness = new Thickness(0);
        valueBox.Background = Brushes.Transparent;
        valueBox.Padding = new Thickness(0);
        valueBox.FontSize = 11;
        valueBox.HorizontalContentAlignment = HorizontalAlignment.Center;

        var unit = new TextBlock
        {
            Text = "秒",
            FontSize = 10.5,
            Margin = new Thickness(0, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = muted
        };

        Button StepButton(string glyph, int delta)
        {
            var button = new Button
            {
                Content = glyph,
                Width = 14,
                Height = 10,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                FontSize = 8,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            button.Click += (_, _) =>
            {
                var next = Math.Clamp(ParseSeconds(valueBox!.Text) + delta, 0, MaxDelayMs);
                apply(next);
                valueBox.Text = FormatSeconds(next);
                SetStatus(statusText);
            };
            return button;
        }

        var stepper = new StackPanel { Orientation = Orientation.Vertical };
        stepper.Children.Add(StepButton("＋", DelayStepMs));
        stepper.Children.Add(StepButton("−", -DelayStepMs));

        var stepperBox = new Border
        {
            BorderThickness = new Thickness(1, 0, 0, 0),
            BorderBrush = line,
            Child = stepper
        };

        var inner = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        inner.Children.Add(valueBox);
        inner.Children.Add(unit);
        inner.Children.Add(stepperBox);

        var box = new Border
        {
            Height = 22,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = line,
            Background = new SolidColorBrush(Color.Parse("#F2F5F3")),
            VerticalAlignment = VerticalAlignment.Center,
            Child = inner
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(label);
        row.Children.Add(Cell(box));
        return row;
    }

    /// <summary>卡片主行内联编辑字段，与服务器端积木主行保持一致。</summary>
    private List<Control> BuildFields(StepDoc step, TextBlock summary, TextBlock pillText)
    {
        var fields = new List<Control>();
        var p = step.Params;
        switch (step.Type)
        {
            case "click":
            {
                fields.Add(InlineLabel("按键"));
                fields.Add(Cell(MakeCombo(new[] { "左键", "右键", "中键" }, ButtonIndex(GetString(p, "button", "left")), i =>
                {
                    SetParam(step, "button", JsonSerializer.SerializeToElement(ButtonValue(i)));
                    summary.Text = Summary(step);
                })));
                var clicks = GetInt(p, "clicks", 1);
                var items = clicks > 2 ? new[] { "单击", "双击", $"连击×{clicks}" } : new[] { "单击", "双击" };
                var selected = clicks > 2 ? 2 : Math.Max(0, clicks - 1);
                fields.Add(Cell(MakeCombo(items, selected, i =>
                {
                    var value = i == 2 ? Math.Max(3, clicks) : i + 1;
                    SetParam(step, "clicks", JsonSerializer.SerializeToElement(value));
                    pillText.Text = ClickLabel(step.Params);
                    summary.Text = Summary(step);
                }, 84)));
                break;
            }
            case "drag":
            {
                fields.Add(InlineLabel("按键"));
                fields.Add(Cell(MakeCombo(new[] { "左键", "右键", "中键" }, ButtonIndex(GetString(p, "button", "left")), i =>
                {
                    SetParam(step, "button", JsonSerializer.SerializeToElement(ButtonValue(i)));
                    summary.Text = Summary(step);
                })));
                fields.Add(InlineLabel("起点"));
                fields.Add(Cell(MakePointBox(step.Locator?.Absolute?.X ?? 0, step.Locator?.Absolute?.Y ?? 0, (nx, ny) =>
                {
                    var absolute = EnsureAbsolute(step);
                    absolute.X = nx;
                    absolute.Y = ny;
                    summary.Text = Summary(step);
                })));
                fields.Add(InlineLabel("位移"));
                fields.Add(Cell(MakePointBox(GetInt(p, "dx", 0), GetInt(p, "dy", 0), (nx, ny) =>
                {
                    SetParam(step, "dx", JsonSerializer.SerializeToElement(nx));
                    SetParam(step, "dy", JsonSerializer.SerializeToElement(ny));
                    summary.Text = Summary(step);
                })));
                fields.Add(InlineLabel("时长"));
                fields.Add(Cell(MakeNumberBox(GetInt(p, "durationMs", 600), v =>
                {
                    SetParam(step, "durationMs", JsonSerializer.SerializeToElement(Math.Max(0, v)));
                    summary.Text = Summary(step);
                })));
                fields.Add(InlineLabel("ms"));
                break;
            }
            case "wait":
            {
                fields.Add(InlineLabel("等待"));
                fields.Add(Cell(MakeNumberBox(GetInt(p, "ms", 500), v =>
                {
                    SetParam(step, "ms", JsonSerializer.SerializeToElement(Math.Max(0, v)));
                    summary.Text = Summary(step);
                })));
                fields.Add(InlineLabel("ms"));
                break;
            }
            case "text":
            {
                fields.Add(InlineLabel("方式"));
                fields.Add(Cell(MakeCombo(new[] { "粘贴", "输入" },
                    GetString(p, "via", "paste") == "type" ? 1 : 0, i =>
                    {
                        SetParam(step, "via", JsonSerializer.SerializeToElement(i == 1 ? "type" : "paste"));
                        summary.Text = Summary(step);
                    }, 70)));
                fields.Add(Cell(MakeCommitBox(GetString(p, "content", ""), text =>
                {
                    SetParam(step, "content", JsonSerializer.SerializeToElement(text));
                    summary.Text = Summary(step);
                }, 200)));
                // 带坐标的文本卡片会先点击输入点再粘贴；没坐标则直接输入到当前焦点。
                fields.Add(HumanPointField(step, summary));
                break;
            }
            case "hotkey":
            {
                fields.Add(InlineLabel("按下"));
                var keyBox = MakeCommitBox(KeysSummary(p), text =>
                {
                    var keys = text
                        .Split(new[] { ',', '+', '，', '、', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(k => k.Trim().ToLowerInvariant())
                        .Where(k => k.Length > 0)
                        .ToArray();
                    if (keys.Length > 0)
                    {
                        SetParam(step, "keys", JsonSerializer.SerializeToElement(keys));
                        summary.Text = Summary(step);
                    }
                }, 150);
                fields.Add(Cell(keyBox));
                var pickKey = new Button
                {
                    Content = "拾取",
                    Height = 26,
                    FontSize = 12,
                    Padding = new Thickness(8, 0),
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                ToolTip.SetTip(pickKey, "点击后按下键盘组合键自动填入（如 Ctrl+C），Esc 取消");
                pickKey.Click += (_, _) => CaptureHotkey(step, keyBox, summary);
                fields.Add(Cell(pickKey));
                break;
            }
            case "mouse_home":
            {
                fields.Add(InlineLabel("归零到"));
                fields.Add(Cell(MakePointBox(GetInt(p, "x", 0), GetInt(p, "y", 0), (nx, ny) =>
                {
                    SetParam(step, "x", JsonSerializer.SerializeToElement(nx));
                    SetParam(step, "y", JsonSerializer.SerializeToElement(ny));
                    summary.Text = Summary(step);
                })));
                break;
            }
            case "human_assist":
            {
                fields.Add(InlineLabel("提示"));
                fields.Add(Cell(MakeCommitBox(GetString(p, "prompt", ""), text =>
                {
                    SetParam(step, "prompt", JsonSerializer.SerializeToElement(text));
                    summary.Text = Summary(step);
                }, 220)));
                fields.Add(HumanPointField(step, summary));
                break;
            }
            case "human_input":
            {
                fields.Add(InlineLabel("提示"));
                fields.Add(Cell(MakeCommitBox(GetString(p, "prompt", ""), text =>
                {
                    SetParam(step, "prompt", JsonSerializer.SerializeToElement(text));
                    summary.Text = Summary(step);
                }, 160)));
                fields.Add(InlineLabel("预填"));
                fields.Add(Cell(MakeCommitBox(GetString(p, "default", ""), text =>
                {
                    SetParam(step, "default", JsonSerializer.SerializeToElement(text));
                    summary.Text = Summary(step);
                }, 130)));
                fields.Add(HumanPointField(step, summary));
                break;
            }
            case "human_choice":
            {
                fields.Add(InlineLabel("提示"));
                fields.Add(Cell(MakeCommitBox(GetString(p, "prompt", ""), text =>
                {
                    SetParam(step, "prompt", JsonSerializer.SerializeToElement(text));
                    summary.Text = Summary(step);
                }, 150)));
                fields.Add(InlineLabel("选项"));
                fields.Add(Cell(MakeCommitBox(GetString(p, "options", ""), text =>
                {
                    SetParam(step, "options", JsonSerializer.SerializeToElement(text));
                    summary.Text = Summary(step);
                }, 190)));
                fields.Add(HumanPointField(step, summary));
                break;
            }
        }
        return fields;
    }

    /// <summary>人工节点的目标坐标：人工辅助把光标移到这里，人工输入/选择先点一下激活录入点。</summary>
    private static Control HumanPointField(StepDoc step, TextBlock summary)
    {
        var fields = new List<Control> { InlineLabel("坐标") };
        fields.Add(Cell(MakePointBox(step.Locator?.Absolute?.X ?? 0, step.Locator?.Absolute?.Y ?? 0, (x, y) =>
        {
            step.Locator ??= new LocatorDoc();
            step.Locator.Absolute = new AbsoluteDoc { X = x, Y = y };
            // 手动改坐标即视为精确坐标：清掉窗口偏移，避免执行时仍按窗口相对定位。
            step.Locator.Mode = "absolute";
            step.Locator.Window = null;
            step.Locator.Offset = null;
            summary.Text = Summary(step);
        })));
        return new WrapPanel { Children = { fields[0], fields[1] } };
    }

    private ContextMenu BuildMenu(StepDoc step, int index)
    {
        var count = _project.Steps.Count;
        var menu = new ContextMenu();
        void Add(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        Add("上移", () => MoveStep(index, index - 1), index > 0);
        Add("下移", () => MoveStep(index, index + 1), index < count - 1);
        menu.Items.Add(new Separator());
        Add("复制", () =>
        {
            _clipboard = CloneStep(step);
            SetStatus("已复制节点。");
        });
        Add("粘贴", () => PasteStep(index), _clipboard != null);
        menu.Items.Add(new Separator());
        Add("删除", () => DeleteStep(index));
        menu.Items.Add(new Separator());
        Add("置顶", () => MoveStep(index, 0), index > 0);
        Add("置尾", () => MoveStep(index, count - 1), index < count - 1);
        return menu;
    }

    private void MoveStep(int from, int to)
    {
        if (to < 0 || to >= _project.Steps.Count || from == to)
        {
            return;
        }
        var step = _project.Steps[from];
        _project.Steps.RemoveAt(from);
        _project.Steps.Insert(to, step);
        _selected = to;
        RenderBlocks();
        SetStatus("节点顺序已调整，点击保存后生效。");
    }

    private void DeleteStep(int index)
    {
        if (index < 0 || index >= _project.Steps.Count)
        {
            return;
        }
        _project.Steps.RemoveAt(index);
        if (_selected == index)
        {
            _selected = -1;
        }
        else if (_selected > index)
        {
            _selected--;
        }
        RenderBlocks();
        SetStatus("已删除节点，点击保存后生效。");
    }

    private void PasteStep(int index)
    {
        if (_clipboard == null)
        {
            return;
        }
        var copy = CloneStep(_clipboard);
        copy.Id = "n" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var insert = Math.Min(index + 1, _project.Steps.Count);
        _project.Steps.Insert(insert, copy);
        _selected = insert;
        RenderBlocks();
        SetStatus("已粘贴节点，点击保存后生效。");
    }

    /// <summary>积木箱动作：把一张新的动作卡片插到当前选中卡片之后；没有选中则追加到末尾。</summary>
    private void InsertStepOfType(string type)
    {
        var insert = _selected >= 0 && _selected < _project.Steps.Count
            ? _selected + 1
            : _project.Steps.Count;
        InsertStepAt(type, insert);
    }

    /// <summary>在指定下标插入一张新卡片（拖拽到两张卡片之间时使用）。</summary>
    private void InsertStepAt(string type, int index)
    {
        var step = CreateStep(type);
        index = Math.Clamp(index, 0, _project.Steps.Count);
        _project.Steps.Insert(index, step);
        _selected = index;
        RenderBlocks();
        SetStatus($"已插入「{TypeLabel(type)}」卡片（#{index + 1}），配置参数或拾取坐标后点击保存。");
    }

    private void OnBlocksDragOver(object? sender, DragEventArgs e)
    {
        // 只接受从积木箱拖入的新卡片（插入）；卡片之间的顺序调整统一用上移 / 下移按钮。
        e.DragEffects = e.Data.Contains(StepDragFormat) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnBlocksDrop(object? sender, DragEventArgs e)
    {
        if (!e.Data.Contains(StepDragFormat) || e.Data.Get(StepDragFormat) is not string type || type.Length == 0)
        {
            return;
        }
        InsertStepAt(type, DropIndex(e.GetPosition(_blocks)));
        e.Handled = true;
    }

    /// <summary>按落点纵坐标计算插入下标：落在某张卡片上半区就插在它前面，否则插到末尾。</summary>
    private int DropIndex(Point point)
    {
        for (var i = 0; i < _blocks.Children.Count; i++)
        {
            var bounds = _blocks.Children[i].Bounds;
            if (point.Y < bounds.Y + bounds.Height / 2)
            {
                return Math.Min(i, _project.Steps.Count);
            }
        }
        return _project.Steps.Count;
    }

    /// <summary>按动作类型创建一张带合理默认值的空卡片，坐标默认为当前鼠标位置。</summary>
    /// <summary>延时执行 / 延时跳转的取值范围：0 ~ 60 秒，微调步长 0.5 秒。</summary>
    private const int MaxDelayMs = 60000;
    /// <summary>新建卡片的「延时执行」默认 1 秒；「延时跳转」默认 0 秒。</summary>
    private const int DefaultDelayMs = 1000;
    private const int DelayStepMs = 500;

    private static StepDoc CreateStep(string type)
    {
        var (cx, cy) = CurrentCursor();
        var id = "n" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
            + Guid.NewGuid().ToString("N")[..3];
        var step = new StepDoc
        {
            Id = id,
            Type = type,
            Enabled = true,
            Timing = new TimingDoc { DelayMs = DefaultDelayMs, AfterMs = 0 },
            Params = new Dictionary<string, JsonElement>()
        };
        switch (type)
        {
            case "click":
                step.Name = "点击左键";
                step.Locator = new LocatorDoc { Mode = "absolute", Absolute = new AbsoluteDoc { X = cx, Y = cy } };
                step.Params["button"] = JsonSerializer.SerializeToElement("left");
                step.Params["clicks"] = JsonSerializer.SerializeToElement(1);
                break;
            case "drag":
                step.Name = "拖动左键";
                step.Locator = new LocatorDoc { Mode = "absolute", Absolute = new AbsoluteDoc { X = cx, Y = cy } };
                step.Params["button"] = JsonSerializer.SerializeToElement("left");
                step.Params["dx"] = JsonSerializer.SerializeToElement(0);
                step.Params["dy"] = JsonSerializer.SerializeToElement(0);
                step.Params["durationMs"] = JsonSerializer.SerializeToElement(600);
                break;
            case "text":
                step.Name = "文本";
                step.Params["via"] = JsonSerializer.SerializeToElement("paste");
                step.Params["content"] = JsonSerializer.SerializeToElement("");
                break;
            case "hotkey":
                step.Name = "快捷键";
                step.Params["keys"] = JsonSerializer.SerializeToElement(Array.Empty<string>());
                break;
            case "wait":
                step.Name = "等待";
                step.Params["ms"] = JsonSerializer.SerializeToElement(500);
                break;
            case "mouse_home":
                step.Name = "鼠标归零";
                step.Params["x"] = JsonSerializer.SerializeToElement(0);
                step.Params["y"] = JsonSerializer.SerializeToElement(0);
                break;
            case "human_assist":
                step.Name = "人工辅助";
                step.Params["prompt"] = JsonSerializer.SerializeToElement("请人工完成操作后点击「继续」。");
                break;
            case "human_input":
                step.Name = "人工输入";
                step.Params["prompt"] = JsonSerializer.SerializeToElement("请录入内容，点击「继续」后自动输入到目标窗口。");
                step.Params["default"] = JsonSerializer.SerializeToElement("");
                break;
            case "human_choice":
                step.Name = "人工选择";
                step.Params["prompt"] = JsonSerializer.SerializeToElement("请选择内容，点击「继续」后自动输入到目标窗口。");
                step.Params["options"] = JsonSerializer.SerializeToElement("选项一|选项二");
                break;
            case "locate_text":
                step.Name = "定位文字";
                step.Locator = new LocatorDoc { Mode = "absolute", Absolute = new AbsoluteDoc { X = cx, Y = cy } };
                step.Params["target"] = JsonSerializer.SerializeToElement("确定");
                step.Params["radius"] = JsonSerializer.SerializeToElement(80);
                break;
            case "if_text":
                step.Name = "文字判断";
                step.Locator = new LocatorDoc { Mode = "absolute", Absolute = new AbsoluteDoc { X = cx, Y = cy } };
                step.Params["target"] = JsonSerializer.SerializeToElement("确定");
                step.Params["radius"] = JsonSerializer.SerializeToElement(80);
                step.Params["skip"] = JsonSerializer.SerializeToElement(1);
                break;
        }
        return step;
    }

    /// <summary>读取当前鼠标位置，作为新点击/拖动卡片的默认起点。</summary>
    private static (int X, int Y) CurrentCursor()
    {
        return PlatformFactory.GetCursorPosition();
    }

    internal static StepDoc CloneStep(StepDoc src) => new()
    {
        Id = src.Id,
        Type = src.Type,
        Name = src.Name,
        Enabled = src.Enabled,
        Locator = src.Locator == null ? null : new LocatorDoc
        {
            Mode = src.Locator.Mode,
            Absolute = src.Locator.Absolute == null
                ? null
                : new AbsoluteDoc { X = src.Locator.Absolute.X, Y = src.Locator.Absolute.Y },
            Window = src.Locator.Window == null
                ? null
                : new WindowDoc
                {
                    TitleRegex = src.Locator.Window.TitleRegex,
                    ClassName = src.Locator.Window.ClassName,
                    Process = src.Locator.Window.Process
                },
            Offset = src.Locator.Offset == null
                ? null
                : new OffsetDoc { Dx = src.Locator.Offset.Dx, Dy = src.Locator.Offset.Dy }
        },
        Params = src.Params == null ? null : new Dictionary<string, JsonElement>(src.Params),
        Timing = src.Timing == null ? null : new TimingDoc { DelayMs = src.Timing.DelayMs, AfterMs = src.Timing.AfterMs },
        OnError = src.OnError == null
            ? null
            : new OnErrorDoc
            {
                Action = src.OnError.Action,
                Count = src.OnError.Count,
                IntervalMs = src.OnError.IntervalMs
            }
    };

    private static ComboBox MakeCombo(IReadOnlyList<string> items, int selected, Action<int> changed, double width = 76)
    {
        var combo = new ComboBox
        {
            ItemsSource = items,
            Width = width,
            Height = 26,
            MinHeight = 0,
            FontSize = 12,
            Padding = new Thickness(8, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        combo.SelectedIndex = Math.Clamp(selected, 0, items.Count - 1);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex >= 0)
            {
                changed(combo.SelectedIndex);
            }
        };
        return combo;
    }

    private static TextBox MakeCommitBox(string text, Action<string> commit, double width)
    {
        var box = new TextBox
        {
            Text = text,
            Width = width,
            Height = 22,
            MinHeight = 0,
            FontSize = 11.5,
            Padding = new Thickness(5, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        void Apply() => commit(box.Text ?? "");
        box.LostFocus += (_, _) => Apply();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Apply();
                e.Handled = true;
            }
        };
        return box;
    }

    private static TextBox MakeNumberBox(int value, Action<int> commit, double width = 54)
    {
        // 基准值随每次提交更新：否则「500 → 600 → 再改回 500」会被判定为没有变化而不提交，
        // 界面显示 500 而模型仍是 600，保存后写入错误数值。
        var current = value;
        TextBox? box = null;
        box = MakeCommitBox(current.ToString(CultureInfo.InvariantCulture), text =>
        {
            if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                if (parsed != current)
                {
                    current = parsed;
                    commit(parsed);
                }
                box!.Text = parsed.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                box!.Text = current.ToString(CultureInfo.InvariantCulture);
            }
        }, width);
        return box;
    }

    /// <summary>坐标输入框：横轴与纵轴合并为一个输入框，用中文逗号分隔。</summary>
    private static TextBox MakePointBox(int x, int y, Action<int, int> commit, double width = 118)
    {
        // 同 MakeNumberBox：基准坐标要随提交更新，避免改回原值时不提交导致界面与模型不一致。
        var currentX = x;
        var currentY = y;
        TextBox? box = null;
        box = MakeCommitBox($"{x}，{y}", text =>
        {
            var parts = text.Split(new[] { ',', '，', ';', '；', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2
                && int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var nx)
                && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ny))
            {
                if (nx != currentX || ny != currentY)
                {
                    currentX = nx;
                    currentY = ny;
                    commit(nx, ny);
                }
                box!.Text = $"{nx}，{ny}";
            }
            else
            {
                box!.Text = $"{currentX}，{currentY}";
            }
        }, width);
        return box;
    }

    /// <summary>包装内联控件：保留间距，并阻止点击控件时触发卡片选中重绘。</summary>
    private static T Cell<T>(T control) where T : Control
    {
        control.Margin = new Thickness(0, 0, 6, 4);
        control.VerticalAlignment = VerticalAlignment.Center;
        control.PointerPressed += (_, e) => e.Handled = true;
        return control;
    }

    private static TextBlock InlineLabel(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Margin = new Thickness(0, 0, 5, 4),
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = new SolidColorBrush(Color.Parse("#66756D"))
    };

    private static void SetParam(StepDoc step, string key, JsonElement value)
    {
        step.Params ??= new Dictionary<string, JsonElement>();
        step.Params[key] = value;
    }

    private static AbsoluteDoc EnsureAbsolute(StepDoc step)
    {
        step.Locator ??= new LocatorDoc();
        step.Locator.Absolute ??= new AbsoluteDoc();
        return step.Locator.Absolute;
    }

    private static int ButtonIndex(string button) => button switch
    {
        "right" => 1,
        "middle" => 2,
        _ => 0
    };

    private static string ButtonValue(int index) => index switch
    {
        1 => "right",
        2 => "middle",
        _ => "left"
    };

    private static Color Blend(Color color, Color background, double ratio) => Color.FromRgb(
        (byte)Math.Round(color.R * ratio + background.R * (1 - ratio)),
        (byte)Math.Round(color.G * ratio + background.G * (1 - ratio)),
        (byte)Math.Round(color.B * ratio + background.B * (1 - ratio)));

    private static int DelayMs(StepDoc step) => Math.Max(0, step.Timing?.DelayMs ?? 0);

    /// <summary>单张卡片的执行耗时：延时执行 + 动作自身时长（拖动 / 等待）。</summary>
    private static int CardDurationMs(StepDoc step)
    {
        var own = step.Type switch
        {
            "drag" => GetInt(step.Params, "durationMs", 600),
            "wait" => GetInt(step.Params, "ms", 500),
            _ => 0
        };
        return DelayMs(step) + own;
    }

    private static string FormatDuration(int ms)
    {
        if (ms <= 0)
        {
            return "—";
        }
        return ms >= 1000
            ? (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "s"
            : ms + "ms";
    }

    private static void SetDelayMs(StepDoc step, int ms)
    {
        step.Timing ??= new TimingDoc();
        step.Timing.DelayMs = Math.Clamp(ms, 0, MaxDelayMs);
    }

    /// <summary>延时跳转：本卡执行完成后、执行下一张之前的等待时间（复用 Timing.AfterMs）。</summary>
    private static int AfterMs(StepDoc step) => Math.Clamp(step.Timing?.AfterMs ?? 0, 0, MaxDelayMs);

    private static void SetAfterMs(StepDoc step, int ms)
    {
        step.Timing ??= new TimingDoc();
        step.Timing.AfterMs = Math.Clamp(ms, 0, MaxDelayMs);
    }

    private static int ParseSeconds(string? text)
    {
        var value = (text ?? "").Trim();
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || double.TryParse(value, out seconds))
        {
            return (int)Math.Round(seconds * 1000);
        }
        return 0;
    }

    private static string FormatSeconds(int ms)
    {
        var seconds = Math.Max(0, ms) / 1000.0;
        return seconds.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static string TypeLabel(string type) => type switch
    {
        "click" => "点击",
        "text" => "文本",
        "hotkey" => "快捷键",
        "wait" => "等待",
        "mouse_home" => "归零",
        "drag" => "拖动",
        "human_assist" => "人工辅助",
        "human_input" => "人工输入",
        "human_choice" => "人工选择",
        "locate_text" => "定位文字",
        "if_text" => "文字判断",
        _ => type
    };

    private static string ClickLabel(Dictionary<string, JsonElement>? p)
    {
        var clicks = GetInt(p, "clicks", 1);
        return clicks >= 3 ? $"连击×{clicks}" : clicks == 2 ? "双击" : "单击";
    }

    private static string StepTypeLabel(StepDoc step) =>
        step.Type == "click" ? ClickLabel(step.Params) : TypeLabel(step.Type);

    private static string Summary(StepDoc step)
    {
        var p = step.Params;
        switch (step.Type)
        {
            case "click":
            {
                var x = step.Locator?.Absolute?.X ?? 0;
                var y = step.Locator?.Absolute?.Y ?? 0;
                var mode = step.Locator?.Mode == "window" ? " · 窗口相对" : "";
                return $"{ButtonLabel(GetString(p, "button", "left"))} · ({x}, {y}){mode}";
            }
            case "drag":
            {
                var x = step.Locator?.Absolute?.X ?? 0;
                var y = step.Locator?.Absolute?.Y ?? 0;
                return $"拖动 {ButtonLabel(GetString(p, "button", "left"))} · 起点 ({x}, {y}) · 位移 ({GetInt(p, "dx", 0)}, {GetInt(p, "dy", 0)}) · {GetInt(p, "durationMs", 600)}ms";
            }
            case "text":
                return "文本：" + Truncate(GetString(p, "content", ""), 30);
            case "hotkey":
                return "快捷键 " + KeysSummary(p);
            case "wait":
                return $"等待 {GetInt(p, "ms", 500)} ms";
            case "mouse_home":
                return $"鼠标归零 ({GetInt(p, "x", 0)}, {GetInt(p, "y", 0)})";
            case "human_assist":
                return "人工辅助：" + Truncate(GetString(p, "prompt", ""), 24) + HumanPointText(step);
            case "human_input":
            {
                var prefill = GetString(p, "default", "");
                return "人工输入：" + Truncate(GetString(p, "prompt", ""), 20)
                    + (prefill.Length > 0 ? " · 预填 " + Truncate(prefill, 10) : "")
                    + HumanPointText(step);
            }
            case "human_choice":
                return "人工选择：" + Truncate(ChoiceOptionsText(p), 24) + HumanPointText(step);
            case "locate_text":
                return "定位文字「" + Truncate(GetString(p, "target", ""), 20) + $"」 · 半径 {GetInt(p, "radius", 80)}px";
            case "if_text":
                return "判断「" + Truncate(GetString(p, "target", ""), 20) + $"」是否存在 · 不存在跳过 {GetInt(p, "skip", 0)} 步";
            default:
                return step.Type;
        }
    }

    private static int GetInt(Dictionary<string, JsonElement>? p, string key, int fallback)
    {
        if (p != null && p.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
        {
            return n;
        }
        return fallback;
    }

    private static bool GetBool(Dictionary<string, JsonElement>? p, string key, bool fallback)
    {
        if (p == null || !p.TryGetValue(key, out var v))
        {
            return fallback;
        }
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback
        };
    }

    private static string GetString(Dictionary<string, JsonElement>? p, string key, string fallback)
    {
        if (p != null && p.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String)
        {
            return v.GetString() ?? fallback;
        }
        return fallback;
    }

    private static string KeysSummary(Dictionary<string, JsonElement>? p)
    {
        if (p == null || !p.TryGetValue("keys", out var v))
        {
            return "";
        }
        if (v.ValueKind == JsonValueKind.Array)
        {
            return string.Join(" + ", v.EnumerateArray().Select(x => x.GetString()));
        }
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    private static string ButtonLabel(string button) => button switch
    {
        "right" => "右键",
        "middle" => "中键",
        _ => "左键"
    };

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

    /// <summary>人工选择的选项：兼容换行、竖线、分号分隔。</summary>
    private static string[] SplitChoiceOptions(string raw)
        => raw.Split(new[] { '\n', '\r', '|', ';', '；' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string ChoiceOptionsText(Dictionary<string, JsonElement>? p)
    {
        var items = SplitChoiceOptions(GetString(p, "options", ""));
        return items.Length == 0 ? "未配置选项" : string.Join(" | ", items);
    }

    /// <summary>人工节点的目标坐标摘要；未设置（0,0）时不显示。</summary>
    private static string HumanPointText(StepDoc step)
    {
        var abs = step.Locator?.Absolute;
        if (abs == null || (abs.X == 0 && abs.Y == 0))
        {
            return " · 未设置坐标";
        }
        return $" · ({abs.X},{abs.Y})";
    }

    private static string NormalizeTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return title;
        }
        var index = title.LastIndexOf(" - ", StringComparison.Ordinal);
        return index > 0 && index + 3 < title.Length ? title[(index + 3)..].Trim() : title.Trim();
    }

    /// <summary>快捷键拾取：弹出捕获小窗，按下组合键后自动填入 keys。</summary>
    private void CaptureHotkey(StepDoc step, TextBox box, TextBlock summary)
    {
        var dialog = new HotkeyCaptureWindow();
        dialog.Confirmed += keys =>
        {
            SetParam(step, "keys", JsonSerializer.SerializeToElement(keys));
            box.Text = string.Join(" + ", keys);
            summary.Text = Summary(step);
            SetStatus($"已拾取快捷键 {string.Join("+", keys)}，记得保存。");
        };
        dialog.Cancelled += () => SetStatus("已取消拾取快捷键。");
        _ = dialog.ShowDialog(this);
    }

    /// <summary>快捷键拾取小窗：聚焦后捕获键盘组合键，含主键时自动完成，Esc 取消。</summary>
    private sealed class HotkeyCaptureWindow : Window
    {
        private readonly TextBlock _preview = new();
        private readonly TextBlock _tip = new();
        private bool _finished;

        public event Action<string[]>? Confirmed;
        public event Action? Cancelled;

        public HotkeyCaptureWindow()
        {
            Title = "拾取快捷键";
            Icon = AppIcons.Window;
            Width = 380;
            Height = 180;
            CanResize = false;
            ShowInTaskbar = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.Parse("#FFFFFF"));

            var title = new TextBlock
            {
                Text = "请按下要拾取的组合键",
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(Color.Parse("#14201A"))
            };
            _preview.Text = "…";
            _preview.FontSize = 24;
            _preview.FontWeight = FontWeight.SemiBold;
            _preview.HorizontalAlignment = HorizontalAlignment.Center;
            _preview.Margin = new Thickness(0, 14, 0, 6);
            _preview.Foreground = new SolidColorBrush(Color.Parse("#EA580C"));
            _tip.Text = "支持 Ctrl / Shift / Alt / Win 组合；Esc 取消";
            _tip.FontSize = 12;
            _tip.TextWrapping = TextWrapping.Wrap;
            _tip.TextAlignment = TextAlignment.Center;
            _tip.HorizontalAlignment = HorizontalAlignment.Center;
            _tip.Foreground = new SolidColorBrush(Color.Parse("#66756D"));

            var panel = new StackPanel
            {
                Margin = new Thickness(20, 18),
                VerticalAlignment = VerticalAlignment.Center
            };
            panel.Children.Add(title);
            panel.Children.Add(_preview);
            panel.Children.Add(_tip);
            Content = panel;

            KeyDown += OnKeyDown;
            Closed += (_, _) =>
            {
                if (!_finished)
                {
                    _finished = true;
                    Cancelled?.Invoke();
                }
            };
        }

        private void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (_finished)
            {
                return;
            }
            e.Handled = true;
            if (e.Key == Key.Escape)
            {
                _finished = true;
                Close();
                Cancelled?.Invoke();
                return;
            }
            var modifiers = ModifierNames(e.KeyModifiers);
            var name = CaptureKeyName(e.Key);
            if (name == null)
            {
                // 修饰键或未支持的键：仅更新预览。
                _preview.Text = modifiers.Count > 0 ? string.Join(" + ", modifiers) + " + …" : "…";
                return;
            }

            var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            var win = e.KeyModifiers.HasFlag(KeyModifiers.Meta);
            if (name.Length == 1 && !ctrl && !alt && !win)
            {
                // 与录制端一致：普通字符不单独作为快捷键，引导使用文本节点。
                _preview.Text = string.Join(" + ", modifiers.Concat(new[] { name }));
                _tip.Text = "普通字符建议用文本节点；请配合 Ctrl/Alt/Win，或改用功能键。";
                return;
            }

            var keys = modifiers.Concat(new[] { name }).ToArray();
            _finished = true;
            Close();
            Confirmed?.Invoke(keys);
        }

        private static List<string> ModifierNames(KeyModifiers modifiers)
        {
            var list = new List<string>();
            if (modifiers.HasFlag(KeyModifiers.Control)) list.Add("ctrl");
            if (modifiers.HasFlag(KeyModifiers.Alt)) list.Add("alt");
            if (modifiers.HasFlag(KeyModifiers.Shift)) list.Add("shift");
            if (modifiers.HasFlag(KeyModifiers.Meta)) list.Add("win");
            return list;
        }

        /// <summary>Avalonia 按键 → 与录制端 VkName / 执行端 NamedKeys 一致的键名。</summary>
        private static string? CaptureKeyName(Key key)
        {
            var k = (int)key;
            if (k >= (int)Key.A && k <= (int)Key.Z)
            {
                return key.ToString().ToLowerInvariant();
            }
            if (k >= (int)Key.D0 && k <= (int)Key.D9)
            {
                return ((char)('0' + k - (int)Key.D0)).ToString();
            }
            if (k >= (int)Key.NumPad0 && k <= (int)Key.NumPad9)
            {
                return "vk_0x" + (0x60 + k - (int)Key.NumPad0).ToString("X2");
            }
            if (k >= (int)Key.F1 && k <= (int)Key.F12)
            {
                return key.ToString().ToLowerInvariant();
            }
            return key switch
            {
                Key.Enter => "enter",
                Key.Tab => "tab",
                Key.Space => "space",
                Key.Back => "backspace",
                Key.Delete => "delete",
                Key.Insert => "insert",
                Key.Left => "left",
                Key.Up => "up",
                Key.Right => "right",
                Key.Down => "down",
                Key.Home => "home",
                Key.End => "end",
                Key.PageUp => "pageup",
                Key.PageDown => "pagedown",
                Key.OemMinus => "-",
                Key.OemPlus => "=",
                Key.OemComma => ",",
                Key.OemPeriod => ".",
                Key.OemQuestion => "/",
                Key.OemSemicolon => ";",
                Key.OemQuotes => "'",
                Key.OemOpenBrackets => "[",
                Key.OemCloseBrackets => "]",
                Key.OemPipe => "\\",
                Key.OemTilde => "`",
                _ => null
            };
        }
    }
}
