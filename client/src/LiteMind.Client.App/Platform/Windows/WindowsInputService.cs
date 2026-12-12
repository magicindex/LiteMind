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
    private volatile bool _pickingClick;
    private volatile bool _mouseLocked;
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

    /// <summary>拾取坐标模式下捕获到的下一次鼠标点击位置。</summary>
    public event Action<int, int>? ClickPicked;
    public event Action? ClickPickCancelled;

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
                if (_recording)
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

                if (keyDown && data.vkCode == 0x78)
                {
                    ToggleRecordingRequested?.Invoke();
                    return Win32.CallNextHookEx(_keyHook, nCode, wParam, lParam);
                }
                if (keyDown && data.vkCode == 0x79 && StepHotkeyEnabled)
                {
                    // F10：积木流程页打开时作为全局步进热键。吞掉按键，避免触发目标程序的菜单。
                    StepRequested?.Invoke();
                    return 1;
                }
                if (keyDown && data.vkCode == 0x1B && _pickingClick)
                {
                    _pickingClick = false;
                    ClickPickCancelled?.Invoke();
                    return 1;
                }
                if (keyDown && data.vkCode == 0x1B)
                {
                    // Esc：录制中停止录制，执行中停止执行；空闲时不拦截。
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
                }

                if (_recording)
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
        _mouseLocked = false;
        if (_threadId != 0)
        {
            Win32.PostThreadMessage(_threadId, 0x0012, IntPtr.Zero, IntPtr.Zero);
        }
        _thread?.Join(1000);
        _thread = null;
    }

    private sealed record PendingClick(int X, int Y, string Button, long Tick, WindowInfo? Window);
}
