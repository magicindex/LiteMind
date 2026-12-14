using System.Runtime.InteropServices;
using System.Text.Json;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform.Windows;

public sealed class WindowsInputService : IInputService
{
    private readonly object _gate = new();
    private readonly List<StepDoc> _steps = new();
    private readonly HashSet<uint> _pressed = new();
    private readonly Win32.LowLevelProc _mouseProc;
    private readonly Win32.LowLevelProc _keyProc;

    private IntPtr _mouseHook;
    private IntPtr _keyHook;
    private Thread? _thread;
    private uint _threadId;
    private volatile bool _recording;
    /// <summary>人工节点弹窗期间暂停录制：人工自己的键鼠操作不进入流程。</summary>
    private volatile bool _recordingPaused;
    private volatile bool _pickingClick;
    private volatile bool _mouseLocked;
    private volatile bool _keyboardLocked;
    /// <summary>当前快捷键绑定（动作 → 虚拟键 + 修饰键），保存设置后整体替换。</summary>
    private volatile Dictionary<ShortcutAction, Hotkey> _boundShortcuts = new();
    /// <summary>同一按键连续触发去抖，避免长按重复插入卡片。</summary>
    private long _lastShortcutTick;
    private uint _lastShortcutVk;
    private volatile bool _swallowNextUp;
    private StepDoc? _lastStep;
    private long _lastTick;
    private long _counter;
    private PendingClick? _pendingClick;
    private StepDoc? _lastClickStep;
    private string? _lastClickButton;
    private long _lastClickTick;
    private int _lastClickX;
    private int _lastClickY;
    private DateTime _lastTextWarning = DateTime.MinValue;
    private int _clickDelayMs = 800;
    private long _lastMoveReportTick;
    private long _slowHookLogTick;
    private int _lastMoveX = int.MinValue;
    private int _lastMoveY = int.MinValue;

    public event Action? ToggleRecordingRequested;
    public event Action? StopRecordingRequested;
    public event Action? StopRequested;
    public event Action<string>? Log;
    public event Action<string>? ActionReported;
    public event Action<int>? StepCountChanged;

    /// <summary>是否有流程正在执行，供 Esc 快捷键判断是否拦截。</summary>
    public bool ExecutionActive { get; set; }

    /// <summary>积木流程页打开期间置为 true：此时 F10 作为「步进」全局热键，目标窗口在前台也能触发。</summary>
    public bool StepHotkeyEnabled { get; set; }

    /// <summary>全局 F10 步进请求（在键盘钩子线程触发，订阅方需自行切回 UI 线程）。</summary>
    public event Action? StepRequested;

    /// <summary>执行自动化时锁定物理鼠标：吞掉所有非注入的物理鼠标消息（移动/按键/滚轮），
    /// 程序通过 SendInput/SetCursorPos 注入的动作带 LLMHF_INJECTED，不受影响。结束或 Esc 停止后解锁。</summary>
    public void SetMouseLock(bool enabled) => _mouseLocked = enabled;

    /// <summary>人工节点继续后锁定物理键盘：吞掉所有非注入的按键，程序注入的按键不受影响，Esc 仍可停止执行。</summary>
    public void SetKeyboardLock(bool enabled) => _keyboardLocked = enabled;

    public bool KeyboardLocked => _keyboardLocked;

    /// <summary>应用快捷键配置：解析成「虚拟键 + 修饰键」的匹配表，钩子线程只做查表匹配。</summary>
    public void SetShortcuts(ShortcutSettings shortcuts)
    {
        var snapshot = (shortcuts ?? new ShortcutSettings()).Clone();
        var bound = new Dictionary<ShortcutAction, Hotkey>();
        foreach (var action in ShortcutCatalog.All)
        {
            if (TryParseHotkey(snapshot.Get(action), out var hotkey))
            {
                bound[action] = hotkey;
            }
        }
        _boundShortcuts = bound;
    }

    /// <summary>拾取坐标模式下捕获到的下一次鼠标点击位置。</summary>
    public event Action<int, int>? ClickPicked;
    public event Action? ClickPickCancelled;
    /// <summary>录制中按下插入人工卡片的快捷键后触发：录制已暂停，界面弹窗等人工完成后调用 ResumeRecordingAfterHuman。</summary>
    public event Action<HumanStepRequest>? HumanStepRecorded;
    /// <summary>录制中按下「插入文本」快捷键后触发：文本卡片已插入，界面弹窗录入后写回卡片内容。</summary>
    public event Action<TextStepRequest>? TextStepRecorded;

    /// <summary>进入拾取模式：下一次鼠标左键点击的位置通过 ClickPicked 返回，Esc 取消。</summary>
    public void BeginClickPick() => _pickingClick = true;

    public void CancelClickPick() => _pickingClick = false;

    public WindowsInputService()
    {
        _mouseProc = MouseHook;
        _keyProc = KeyboardHook;
    }

    public void Start()
    {
        if (_thread != null)
        {
            return;
        }
        _thread = new Thread(HookThread)
        {
            IsBackground = true,
            Name = "LiteMindInputHook"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void StartRecording(bool insertHomeStep = false)
    {
        int count = 0;
        lock (_gate)
        {
            _steps.Clear();
            _lastStep = null;
            _lastTick = Environment.TickCount64;
            _counter = 0;
            _pressed.Clear();
            _pendingClick = null;
            ResetClickDetection();
            _lastTextWarning = DateTime.MinValue;
            _recording = true;
            _recordingPaused = false;
            if (insertHomeStep)
            {
                // 勾选“录制前鼠标归零”时，首张卡片固定为鼠标归零节点。
                var home = new StepDoc
                {
                    Id = NextId(),
                    Type = "mouse_home",
                    Name = "鼠标归零",
                    Params = new Dictionary<string, JsonElement>
                    {
                        ["x"] = JsonSerializer.SerializeToElement(0),
                        ["y"] = JsonSerializer.SerializeToElement(0)
                    },
                    Timing = new TimingDoc { AfterMs = 0 }
                };
                _steps.Add(home);
                _lastStep = home;
                count = 1;
            }
        }
        ActionReported?.Invoke(insertHomeStep ? "开始录制（首节点：鼠标归零）…" : "开始录制，等待操作…");
        StepCountChanged?.Invoke(count);
    }

    public void ClearRecording()
    {
        lock (_gate)
        {
            _steps.Clear();
            _lastStep = null;
            _lastTick = Environment.TickCount64;
            _pendingClick = null;
            ResetClickDetection();
        }
        StepCountChanged?.Invoke(0);
        ActionReported?.Invoke("已清除录制");
    }

    public List<StepDoc> StopRecording()
    {
        lock (_gate)
        {
            _recording = false;
            _recordingPaused = false;
            _pendingClick = null;
            _pressed.Clear();
            ResetClickDetection();
            var result = _steps.ToList();
            _lastStep = null;
            return result;
        }
    }

    public void SetClickDelayMs(int delayMs)
    {
        _clickDelayMs = Math.Max(0, delayMs);
    }

    public void AddTextStep(string text)
    {
        if (!_recording)
        {
            return;
        }
        var step = new StepDoc
        {
            Id = NextId(),
            Type = "text",
            Name = "文本片段",
            Params = new Dictionary<string, JsonElement>
            {
                ["via"] = JsonSerializer.SerializeToElement("paste"),
                ["content"] = JsonSerializer.SerializeToElement(text)
            },
            Timing = new TimingDoc { AfterMs = 200 }
        };
        AddStep(step, Environment.TickCount64);
        ActionReported?.Invoke("粘贴文本：" + (text.Length > 24 ? text[..24] + "…" : text));
    }

    private void HookThread()
    {
        _threadId = Win32.GetCurrentThreadId();
        var module = Win32.GetModuleHandle(null);
        _mouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseProc, module, 0);
        _keyHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _keyProc, module, 0);

        if (_mouseHook == IntPtr.Zero || _keyHook == IntPtr.Zero)
        {
            Log?.Invoke("安装全局键鼠钩子失败，请尝试以管理员身份运行。");
        }

        while (Win32.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessage(ref msg);
        }

        if (_mouseHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        if (_keyHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_keyHook);
            _keyHook = IntPtr.Zero;
        }
    }

    private IntPtr MouseHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        var hookStarted = Environment.TickCount64;
        try
        {
        if (nCode >= 0)
        {
            var data = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
            if ((data.flags & Win32.LLMHF_INJECTED) == 0)
            {
                if (_mouseLocked)
                {
                    // 执行期锁定物理鼠标：吞掉移动/按键/滚轮，程序注入的动作不受影响。
                    return 1;
                }
                var message = (int)wParam;
                if (_pickingClick)
                {
                    if (message == Win32.WM_LBUTTONDOWN)
                    {
                        _pickingClick = false;
                        _swallowNextUp = true;
                        ClickPicked?.Invoke(data.pt.X, data.pt.Y);
                        return 1;
                    }
                }
                if (_swallowNextUp && message == Win32.WM_LBUTTONUP)
                {
                    _swallowNextUp = false;
                    return 1;
                }
                if (_recording && !_recordingPaused)
                {
                    if (message == Win32.WM_MOUSEMOVE)
                    {
                        ReportMove(data.pt);
                    }
                    else if (message is Win32.WM_LBUTTONDOWN or Win32.WM_RBUTTONDOWN or Win32.WM_MBUTTONDOWN)
                    {
                        CaptureMouseDown(data.pt, ButtonName(message));
                    }
                    else if (message is Win32.WM_LBUTTONUP or Win32.WM_RBUTTONUP or Win32.WM_MBUTTONUP)
                    {
                        CaptureMouseUp(data.pt, ButtonName(message));
                    }
                }
            }
        }
        }
        finally
        {
            // 低级钩子回调超过系统 LowLevelHooksTimeout（默认 300ms）会被静默摘除，
            // 表现为录制/热键“突然失效”；超过 150ms 时记一次日志，便于定位。
            ReportSlowHook("鼠标", hookStarted);
        }
        return Win32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var data = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(lParam);
            if ((data.flags & Win32.LLKHF_INJECTED) == 0)
            {
                var message = (int)wParam;
                var keyDown = message is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN;
                var keyUp = message is Win32.WM_KEYUP or Win32.WM_SYSKEYUP;

                if (keyDown)
                {
                    // 全局快捷键统一走可配置绑定：录制启停、停止、步进、录制中插入人工卡片。
                    var handled = DispatchShortcut(data.vkCode);
                    if (handled == 1)
                    {
                        return 1;
                    }
                    if (handled == 2)
                    {
                        return Win32.CallNextHookEx(_keyHook, nCode, wParam, lParam);
                    }
                }
                if (keyDown && data.vkCode == 0x1B && _pickingClick)
                {
                    _pickingClick = false;
                    ClickPickCancelled?.Invoke();
                    return 1;
                }

                if (_keyboardLocked)
                {
                    // 人工节点继续后锁定物理键盘：停止执行的快捷键已在上面放行，其余按键全部吞掉。
                    return 1;
                }

                if (_recording && !_recordingPaused)
                {
                    if (keyDown)
                    {
                        OnKeyDown(data.vkCode);
                    }
                    else if (keyUp)
                    {
                        OnKeyUp(data.vkCode);
                    }
                }
            }
        }
        return Win32.CallNextHookEx(_keyHook, nCode, wParam, lParam);
    }

    private void CaptureMouseDown(Win32.POINT point, string button)
    {
        if (IsOwnWindow(point))
        {
            return;
        }
        _pendingClick = new PendingClick(
            point.X,
            point.Y,
            button,
            Environment.TickCount64,
            WindowsWindowLocator.GetWindowAtPoint(point.X, point.Y));
    }

    private void CaptureMouseUp(Win32.POINT point, string button)
    {
        var pending = _pendingClick;
        _pendingClick = null;
        if (pending == null || pending.Button != button)
        {
            return;
        }

        var dx = point.X - pending.X;
        var dy = point.Y - pending.Y;
        var duration = (int)Math.Clamp(Environment.TickCount64 - pending.Tick, 0, 60000);

        if (Math.Abs(dx) + Math.Abs(dy) >= 12 && duration >= 100)
        {
            var dragParams = new Dictionary<string, JsonElement>
            {
                ["button"] = JsonSerializer.SerializeToElement(button),
                ["dx"] = JsonSerializer.SerializeToElement(dx),
                ["dy"] = JsonSerializer.SerializeToElement(dy),
                ["durationMs"] = JsonSerializer.SerializeToElement(Math.Clamp(duration, 150, 5000))
            };
            // 拖动起点也采集参考图，回放时可校正整条拖动路径的位置。
            // 模板尺寸 80×48（原 40×24 的 4 倍像素）：更大范围纳入按钮结构/边框/非纯色背景，
            // 避免采集到的模板 90% 都是同一种颜色（如蓝色长条），导致 MAE 评分无法区分。
            const int tplW = 80;
            const int tplH = 48;
            var dragTemplate = ScreenCapture.CaptureGray(pending.X - tplW / 2, pending.Y - tplH / 2, tplW, tplH);
            if (dragTemplate != null)
            {
                dragParams["template"] = JsonSerializer.SerializeToElement(Convert.ToBase64String(dragTemplate));
                dragParams["templateW"] = JsonSerializer.SerializeToElement(tplW);
                dragParams["templateH"] = JsonSerializer.SerializeToElement(tplH);
            }
            var drag = new StepDoc
            {
                Id = NextId(),
                Type = "drag",
                Name = $"拖动{ButtonLabel(button)} ({dx},{dy})",
                Locator = CreateLocator(pending),
                Params = dragParams,
                Timing = new TimingDoc { DelayMs = 0, AfterMs = 0 }
            };
            AddStep(drag, pending.Tick);
            ActionReported?.Invoke($"拖动 {ButtonLabel(button)} ({dx}, {dy})，{Math.Clamp(duration, 150, 5000)}ms");
            return;
        }

        // 两次点击在系统双击时间与距离内，合并为一个“双击”节点。
        var now = Environment.TickCount64;
        if (TryMergeDoubleClick(pending, button, now))
        {
            return;
        }

        var parameters = new Dictionary<string, JsonElement>
        {
            ["button"] = JsonSerializer.SerializeToElement(button),
            ["clicks"] = JsonSerializer.SerializeToElement(1)
        };
        // 右上角关闭按钮随窗口宽度移动：额外记录右锚点，回放时按当前窗口宽度还原。
        var rightOffset = pending.Window == null ? -1 : pending.Window.Left + pending.Window.Width - pending.X;
        var topOffset = pending.Window == null ? -1 : pending.Y - pending.Window.Top;
        if (rightOffset is >= 0 and <= 96 && topOffset is >= 0 and <= 72)
        {
            parameters["anchor"] = JsonSerializer.SerializeToElement("top-right");
            parameters["rightOffset"] = JsonSerializer.SerializeToElement(rightOffset);
            parameters["topOffset"] = JsonSerializer.SerializeToElement(topOffset);
            // 锚点只作为搜索中心：仍保留找图，弹窗在页面内挪动时由模板把点击拉回按钮本身；
            // 找图失败时自动回退到锚点坐标，两者互为兜底。
        }
        // 模板尺寸放大到 80×48（原 40×24 的 4 倍像素）：
        // 更多像素 → 更高 MAE 评分信噪比；更大范围 → 把按钮边框/相邻文本/背景一起纳入，
        // 避免整块模板落在蓝色长条这种纯色上，让 MAE 评分完全失去区分力。
        const int clickTplW = 80;
        const int clickTplH = 48;
        var template = ScreenCapture.CaptureGray(pending.X - clickTplW / 2, pending.Y - clickTplH / 2, clickTplW, clickTplH);
        if (template != null)
        {
            parameters["template"] = JsonSerializer.SerializeToElement(Convert.ToBase64String(template));
            parameters["templateW"] = JsonSerializer.SerializeToElement(clickTplW);
            parameters["templateH"] = JsonSerializer.SerializeToElement(clickTplH);
        }

        var step = new StepDoc
        {
            Id = NextId(),
            Type = "click",
            Name = $"点击{ButtonLabel(button)}",
            Locator = CreateLocator(pending),
            Params = parameters,
            Timing = new TimingDoc { DelayMs = _clickDelayMs, AfterMs = 0 }
        };
        AddStep(step, pending.Tick);
        _lastClickStep = step;
        _lastClickButton = button;
        _lastClickTick = now;
        _lastClickX = pending.X;
        _lastClickY = pending.Y;
        ActionReported?.Invoke($"鼠标{ButtonLabel(button)}点击 ({point.X}, {point.Y})");
    }

    private bool TryMergeDoubleClick(PendingClick pending, string button, long now)
    {
        var last = _lastClickStep;
        if (last == null
            || !ReferenceEquals(last, _lastStep)
            || !string.Equals(_lastClickButton, button, StringComparison.Ordinal)
            || GetClicks(last) != 1
            || now - _lastClickTick > Win32.GetDoubleClickTime())
        {
            return false;
        }

        var maxDx = Math.Max(2, Win32.GetSystemMetrics(Win32.SM_CXDOUBLECLK));
        var maxDy = Math.Max(2, Win32.GetSystemMetrics(Win32.SM_CYDOUBLECLK));
        if (Math.Abs(pending.X - _lastClickX) > maxDx || Math.Abs(pending.Y - _lastClickY) > maxDy)
        {
            return false;
        }

        last.Name = $"双击{ButtonLabel(button)}";
        last.Params!["clicks"] = JsonSerializer.SerializeToElement(2);
        _lastClickTick = now;
        _lastClickX = pending.X;
        _lastClickY = pending.Y;
        ActionReported?.Invoke($"鼠标{ButtonLabel(button)}双击 ({pending.X}, {pending.Y})");
        return true;
    }

    private static int GetClicks(StepDoc step)
    {
        if (step.Params != null
            && step.Params.TryGetValue("clicks", out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var clicks))
        {
            return clicks;
        }
        return 1;
    }

    private void ResetClickDetection()
    {
        _lastClickStep = null;
        _lastClickButton = null;
        _lastClickTick = 0;
    }

    private static LocatorDoc CreateLocator(PendingClick pending)
    {
        var locator = new LocatorDoc
        {
            Mode = "absolute",
            Absolute = new AbsoluteDoc { X = pending.X, Y = pending.Y }
        };
        if (pending.Window is { } window)
        {
            locator.Mode = "window";
            locator.Window = new WindowDoc
            {
                TitleRegex = NormalizeTitle(window.Title),
                ClassName = window.ClassName,
                Process = window.Process
            };
            locator.Offset = new OffsetDoc
            {
                Dx = pending.X - window.Left,
                Dy = pending.Y - window.Top
            };
        }
        return locator;
    }

    private void OnKeyDown(uint rawVk)
    {
        // 低级键盘钩子会返回左右修饰键的独立虚拟键码（如 0xA2=左 Ctrl），统一归一化。
        var vk = NormalizeVk(rawVk);
        if (!_pressed.Add(vk))
        {
            return;
        }
        if (IsModifier(vk))
        {
            return;
        }

        var ctrl = _pressed.Contains(0x11);
        var alt = _pressed.Contains(0x12);
        var shift = _pressed.Contains(0x10);
        var win = _pressed.Contains(0x5B) || _pressed.Contains(0x5C);

        if (!ctrl && !alt && !win && IsPrintable(vk))
        {
            var now = DateTime.UtcNow;
            if (now - _lastTextWarning > TimeSpan.FromSeconds(3))
            {
                _lastTextWarning = now;
                Log?.Invoke("普通字符不逐字录制，请在录制中插入文本片段。");
            }
            return;
        }

        var keys = new List<string>();
        if (ctrl) keys.Add("ctrl");
        if (alt) keys.Add("alt");
        if (shift) keys.Add("shift");
        if (win) keys.Add("win");
        keys.Add(VkName(vk));

        var step = new StepDoc
        {
            Id = NextId(),
            Type = "hotkey",
            Name = "快捷键 " + string.Join("+", keys),
            Params = new Dictionary<string, JsonElement>
            {
                ["keys"] = JsonSerializer.SerializeToElement(keys)
            },
            Timing = new TimingDoc { AfterMs = 0 }
        };
        AddStep(step, Environment.TickCount64);
        ActionReported?.Invoke("快捷键 " + string.Join(" + ", keys));
    }

    private void OnKeyUp(uint rawVk) => _pressed.Remove(NormalizeVk(rawVk));

    private static uint NormalizeVk(uint vk) => vk switch
    {
        0xA0 or 0xA1 => 0x10, // 左/右 Shift
        0xA2 or 0xA3 => 0x11, // 左/右 Ctrl
        0xA4 or 0xA5 => 0x12, // 左/右 Alt
        _ => vk
    };

    private void ReportMove(Win32.POINT point)
    {
        var now = Environment.TickCount64;
        if (now - _lastMoveReportTick < 250)
        {
            return;
        }
        if (Math.Abs(point.X - _lastMoveX) + Math.Abs(point.Y - _lastMoveY) < 8)
        {
            return;
        }
        _lastMoveReportTick = now;
        _lastMoveX = point.X;
        _lastMoveY = point.Y;
        ActionReported?.Invoke($"鼠标移动至 ({point.X}, {point.Y})");
    }

    /// <summary>钩子回调耗时监控：Windows 对低级钩子有 LowLevelHooksTimeout（默认 300ms），
    /// 超时会静默摘除钩子，表现为录制与全局热键“突然全部失效”，这里提前在 150ms 告警。</summary>
    private void ReportSlowHook(string hook, long started)
    {
        var elapsed = Environment.TickCount64 - started;
        if (elapsed < 150)
        {
            return;
        }
        var now = Environment.TickCount64;
        if (now - _slowHookLogTick < 10_000)
        {
            return;
        }
        _slowHookLogTick = now;
        Log?.Invoke($"录制{hook}钩子回调耗时 {elapsed}ms，超过 150ms 时 Windows 可能摘除钩子（录制/热键会失效）；"
            + "请关闭占用 CPU 的程序或降低操作频率。");
    }

    private static bool IsOwnWindow(Win32.POINT point)
    {
        var hwnd = Win32.WindowFromPoint(point);
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }
        Win32.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    private static string ButtonLabel(string button) => button switch
    {
        "right" => "右键",
        "middle" => "中键",
        _ => "左键"
    };

    /// <summary>快捷键分发：0=未匹配，1=已处理并吞掉按键，2=已处理但放行按键（保持 F9 原有行为）。</summary>
    private int DispatchShortcut(uint vk)
    {
        var bound = _boundShortcuts;
        foreach (var action in ShortcutCatalog.All)
        {
            if (!bound.TryGetValue(action, out var hotkey) || !MatchesHotkey(hotkey, vk))
            {
                continue;
            }
            var now = Environment.TickCount64;
            if (vk == _lastShortcutVk && now - _lastShortcutTick < 250)
            {
                return 1; // 长按产生的重复按键：吞掉，不重复执行
            }
            _lastShortcutVk = vk;
            _lastShortcutTick = now;
            return TriggerShortcut(action);
        }
        return 0;
    }

    private int TriggerShortcut(ShortcutAction action)
    {
        switch (action)
        {
            case ShortcutAction.ToggleRecording:
                ToggleRecordingRequested?.Invoke();
                return 2;
            case ShortcutAction.StopExecution:
                if (_recording)
                {
                    StopRecordingRequested?.Invoke();
                    return 1;
                }
                if (ExecutionActive)
                {
                    StopRequested?.Invoke();
                    return 1;
                }
                // 空闲时放行：Esc 仍可关闭弹窗、退出菜单。
                return 0;
            case ShortcutAction.StepForward:
                if (StepHotkeyEnabled)
                {
                    StepRequested?.Invoke();
                    return 1;
                }
                return 0;
            case ShortcutAction.InsertHumanAssist:
            case ShortcutAction.InsertHumanInput:
            case ShortcutAction.InsertHumanChoice:
                if (_recording && !_recordingPaused)
                {
                    InsertHumanStep(action);
                    return 1;
                }
                return 0;
            case ShortcutAction.InsertText:
                if (_recording && !_recordingPaused)
                {
                    InsertTextStep();
                    return 1;
                }
                return 0;
            default:
                // 新建录制是主窗口内快捷键，交给界面处理。
                return 0;
        }
    }

    /// <summary>录制过程中按快捷键插入一张人工卡片：记录当前光标坐标作为目标点，并暂停录制等人工操作。</summary>
    private void InsertHumanStep(ShortcutAction action)
    {
        var (type, name, prompt) = action switch
        {
            ShortcutAction.InsertHumanInput => ("human_input", "人工输入", "请录入内容，点击「录入完成」后自动粘贴到录入点。"),
            ShortcutAction.InsertHumanChoice => ("human_choice", "人工选择", "请选择内容，点击「录入完成」后自动粘贴到录入点。"),
            _ => ("human_assist", "人工辅助", "请人工完成操作后点击「录入完成」继续录制。")
        };
        // 用户先点到需要人工处理的坐标再按快捷键：用当前光标位置作为该卡片的目标点。
        Win32.GetCursorPos(out var cursor);
        LocatorDoc locator;
        lock (_gate)
        {
            // 刚刚那一下点击只是用来定位光标（人工辅助 / 录入点），把它合并进人工卡片，避免回放时多点一次。
            var absorbed = TryAbsorbPendingClick(cursor.X, cursor.Y);
            locator = absorbed?.Locator ?? CreateLocator(new PendingClick(
                cursor.X,
                cursor.Y,
                "left",
                Environment.TickCount64,
                WindowsWindowLocator.GetWindowAtPoint(cursor.X, cursor.Y)));
        }
        var parameters = new Dictionary<string, JsonElement>
        {
            ["prompt"] = JsonSerializer.SerializeToElement(prompt)
        };
        var options = Array.Empty<string>();
        if (type == "human_input")
        {
            parameters["default"] = JsonSerializer.SerializeToElement("");
        }
        else if (type == "human_choice")
        {
            parameters["options"] = JsonSerializer.SerializeToElement("选项一|选项二");
            options = new[] { "选项一", "选项二" };
        }
        var step = new StepDoc
        {
            Id = NextId(),
            Type = type,
            Name = name,
            Enabled = true,
            Locator = locator,
            Params = parameters,
            Timing = new TimingDoc { DelayMs = 1000, AfterMs = 0 }
        };
        AddStep(step, Environment.TickCount64);
        // 弹窗期间不录制人工自己的操作，点「录入完成」后再恢复录制。
        _recordingPaused = true;
        ActionReported?.Invoke($"已插入「{name}」卡片（{cursor.X}, {cursor.Y}），录制已暂停");
        HumanStepRecorded?.Invoke(new HumanStepRequest(
            type,
            name,
            prompt,
            "",
            options,
            cursor.X,
            cursor.Y));
    }

    /// <summary>人工操作完成：继续录制，从当前时刻重新计算下一张卡片的间隔。</summary>
    public void ResumeRecordingAfterHuman()
    {
        _recordingPaused = false;
        lock (_gate)
        {
            _lastTick = Environment.TickCount64;
        }
    }

    /// <summary>录制中按文本快捷键：插入一张待填内容的文本卡片（提交后把内容粘贴到输入点）并暂停录制。</summary>
    private void InsertTextStep()
    {
        Win32.GetCursorPos(out var cursor);
        LocatorDoc locator;
        lock (_gate)
        {
            var absorbed = TryAbsorbPendingClick(cursor.X, cursor.Y);
            locator = absorbed?.Locator ?? CreateLocator(new PendingClick(
                cursor.X,
                cursor.Y,
                "left",
                Environment.TickCount64,
                WindowsWindowLocator.GetWindowAtPoint(cursor.X, cursor.Y)));
        }
        var step = new StepDoc
        {
            Id = NextId(),
            Type = "text",
            Name = "文本",
            Enabled = true,
            Locator = locator,
            Params = new Dictionary<string, JsonElement>
            {
                ["content"] = JsonSerializer.SerializeToElement(""),
                ["via"] = JsonSerializer.SerializeToElement("paste")
            },
            Timing = new TimingDoc { DelayMs = 1000, AfterMs = 0 }
        };
        AddStep(step, Environment.TickCount64);
        _recordingPaused = true;
        ActionReported?.Invoke($"已插入文本卡片（{cursor.X}, {cursor.Y}），录制已暂停，等待录入内容");
        TextStepRecorded?.Invoke(new TextStepRequest(step, cursor.X, cursor.Y));
    }

    /// <summary>移除一张刚插入的录制卡片（文本弹窗被取消时使用）。</summary>
    public void RemoveRecordedStep(StepDoc step)
    {
        lock (_gate)
        {
            var index = _steps.IndexOf(step);
            if (index < 0)
            {
                return;
            }
            _steps.RemoveAt(index);
            _lastStep = _steps.Count > 0 ? _steps[^1] : null;
            _lastTick = Environment.TickCount64;
            StepCountChanged?.Invoke(_steps.Count);
        }
    }

    /// <summary>
    /// 插入人工卡片前吸收掉刚刚用来定位的那一下点击（3 秒内、落点在光标 8 像素内）。
    /// 这一下点击只是给人工节点选坐标，不应作为回放时的真实点击。
    /// </summary>
    private StepDoc? TryAbsorbPendingClick(int x, int y)
    {
        if (_steps.Count == 0)
        {
            return null;
        }
        var last = _steps[^1];
        var abs = last.Locator?.Absolute;
        if (last.Type != "click" || abs == null
            || Math.Abs(abs.X - x) > 8 || Math.Abs(abs.Y - y) > 8
            || Environment.TickCount64 - _lastTick > 3000)
        {
            return null;
        }
        _steps.RemoveAt(_steps.Count - 1);
        _lastStep = _steps.Count > 0 ? _steps[^1] : null;
        _lastTick = Environment.TickCount64;
        StepCountChanged?.Invoke(_steps.Count);
        return last;
    }

    private readonly record struct Hotkey(uint Vk, bool Ctrl, bool Shift, bool Alt, bool Win);

    private static bool MatchesHotkey(Hotkey hotkey, uint vk)
    {
        if (hotkey.Vk != vk)
        {
            return false;
        }
        return IsModifierDown(0x11) == hotkey.Ctrl
               && IsModifierDown(0x10) == hotkey.Shift
               && IsModifierDown(0x12) == hotkey.Alt
               && (IsModifierDown(0x5B) || IsModifierDown(0x5C)) == hotkey.Win;
    }

    private static bool IsModifierDown(int vk) => (Win32.GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>把规范化后的绑定文本解析成虚拟键 + 修饰键。</summary>
    private static bool TryParseHotkey(string? binding, out Hotkey hotkey)
    {
        hotkey = default;
        if (!ShortcutKeys.TryNormalize(binding, out var normalized, out _))
        {
            return false;
        }
        var parts = normalized.Split('+');
        var vk = VkFor(parts[^1]);
        if (vk == null)
        {
            return false;
        }
        hotkey = new Hotkey(
            vk.Value,
            parts.Contains("Ctrl"),
            parts.Contains("Shift"),
            parts.Contains("Alt"),
            parts.Contains("Win"));
        return true;
    }

    private static uint? VkFor(string key)
    {
        if (key.Length == 1)
        {
            var c = key[0];
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                return (uint)c;
            }
            var scan = Win32.VkKeyScan(c);
            return scan == -1 ? null : (uint)(scan & 0xFF);
        }
        if (key[0] == 'F' && int.TryParse(key[1..], out var number) && number is >= 1 and <= 24)
        {
            return (uint)(0x6F + number);
        }
        return key switch
        {
            "Esc" => 0x1B,
            "Enter" => 0x0D,
            "Tab" => 0x09,
            "Space" => 0x20,
            "Backspace" => 0x08,
            "Insert" => 0x2D,
            "Delete" => 0x2E,
            "Home" => 0x24,
            "End" => 0x23,
            "PageUp" => 0x21,
            "PageDown" => 0x22,
            "Up" => 0x26,
            "Down" => 0x28,
            "Left" => 0x25,
            "Right" => 0x27,
            "CapsLock" => 0x14,
            "Pause" => 0x13,
            "PrintScreen" => 0x2C,
            _ => null
        };
    }

    private void AddStep(StepDoc step, long eventTick)
    {
        int count;
        lock (_gate)
        {
            if (_lastStep != null)
            {
                _lastStep.Timing ??= new TimingDoc();
                _lastStep.Timing.AfterMs = (int)Math.Clamp(eventTick - _lastTick, 0, 5000);
            }
            _steps.Add(step);
            _lastStep = step;
            _lastTick = eventTick;
            count = _steps.Count;
        }
        StepCountChanged?.Invoke(count);
    }

    private string NextId() => "n" + Interlocked.Increment(ref _counter);

    private static bool IsModifier(uint vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C;
    private static bool IsPrintable(uint vk)
    {
        return vk is >= 0x20 and <= 0x7E
               || vk is >= 0x30 and <= 0x39
               || vk is >= 0x41 and <= 0x5A
               || vk is >= 0x60 and <= 0x6F
               || vk is >= 0xBA and <= 0xE2;
    }

    private static string VkName(uint vk)
    {
        if (vk is >= 0x41 and <= 0x5A)
        {
            return ((char)vk).ToString().ToLowerInvariant();
        }
        if (vk is >= 0x30 and <= 0x39)
        {
            return ((char)vk).ToString();
        }
        var known = vk switch
        {
            0x0D => "enter",
            0x09 => "tab",
            0x1B => "esc",
            0x20 => "space",
            0x08 => "backspace",
            0x2E => "delete",
            0x2D => "insert",
            0x25 => "left",
            0x26 => "up",
            0x27 => "right",
            0x28 => "down",
            0x24 => "home",
            0x23 => "end",
            0x21 => "pageup",
            0x22 => "pagedown",
            0x70 => "f1",
            0x71 => "f2",
            0x72 => "f3",
            0x73 => "f4",
            0x74 => "f5",
            0x75 => "f6",
            0x76 => "f7",
            0x77 => "f8",
            0x78 => "f9",
            0x79 => "f10",
            0x7A => "f11",
            0x7B => "f12",
            0xBD => "-",
            0xBB => "=",
            0xBC => ",",
            0xBE => ".",
            0xBF => "/",
            0xBA => ";",
            0xDE => "'",
            0xDB => "[",
            0xDD => "]",
            0xDC => "\\",
            0xC0 => "`",
            _ => $"vk_0x{vk:X2}"
        };
        return known;
    }

    private static string ButtonName(int message) => message switch
    {
        Win32.WM_RBUTTONDOWN or Win32.WM_RBUTTONUP => "right",
        Win32.WM_MBUTTONDOWN or Win32.WM_MBUTTONUP => "middle",
        _ => "left"
    };

    private static string NormalizeTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return title;
        }
        var index = title.LastIndexOf(" - ", StringComparison.Ordinal);
        if (index > 0 && index + 3 < title.Length)
        {
            return title[(index + 3)..].Trim();
        }
        return title.Trim();
    }

    public void Dispose()
    {
        _recording = false;
        _recordingPaused = false;
        _mouseLocked = false;
        _keyboardLocked = false;
        if (_threadId != 0)
        {
            Win32.PostThreadMessage(_threadId, 0x0012, IntPtr.Zero, IntPtr.Zero);
        }
        _thread?.Join(1000);
        _thread = null;
    }

    private sealed record PendingClick(int X, int Y, string Button, long Tick, WindowInfo? Window);
}
