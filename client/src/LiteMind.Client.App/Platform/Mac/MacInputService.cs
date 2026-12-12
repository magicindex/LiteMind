using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform.Mac;

/// <summary>
/// macOS 键鼠录制与全局热键。
///
/// 用 CGEventTap 在会话层监听（需要「辅助功能」权限），事件语义与 Windows 版低级钩子保持一致：
///   · 鼠标按下/抬起 → 点击/拖动节点（含窗口相对坐标与参考图）
///   · 带修饰键的按键 → 快捷键节点；普通字符不逐字录制
///   · F9 切换录制、F10 步进、Esc 停止录制或执行
///   · 执行期锁定物理鼠标（吞掉真实鼠标事件，程序注入事件带标记不受影响）
/// </summary>
public sealed class MacInputService : IInputService
{
    /// <summary>双击合并的时间/距离阈值（macOS 默认双击间隔 500ms）。</summary>
    private const long DoubleClickMs = 500;
    private const int DoubleClickTolerancePx = 8;

    /// <summary>kCGKeyboardEventKeycode。</summary>
    private const uint KeyboardKeycodeField = 9;

    private const ushort KeyCodeF9 = 0x65;
    private const ushort KeyCodeF10 = 0x6D;
    private const ushort KeyCodeEscape = 0x35;

    private readonly object _gate = new();
    private readonly List<StepDoc> _steps = new();
    private readonly HashSet<string> _pressed = new(StringComparer.OrdinalIgnoreCase);
    private readonly MacEventTapCallback _callback;
    private readonly MacWindowLocator _windows = new();

    private IntPtr _tap;
    private IntPtr _runLoop;
    private Thread? _thread;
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
    public event Action? StepRequested;
    public event Action<int, int>? ClickPicked;
    public event Action? ClickPickCancelled;

    public bool ExecutionActive { get; set; }
    public bool StepHotkeyEnabled { get; set; }

    public MacInputService()
    {
        _callback = OnEventTap;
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
            Name = "LiteMindEventTap"
        };
        _thread.Start();
    }

    private void HookThread()
    {
        if (!MacNative.AXIsProcessTrusted())
        {
            Log?.Invoke("尚未获得「辅助功能」权限：请到 系统设置 → 隐私与安全性 → 辅助功能 勾选 LiteMind 后重启客户端，否则无法录制全局键鼠与响应全局热键。");
        }

        var mask = BuildEventMask();
        _tap = MacNative.CGEventTapCreate(
            MacNative.CGSessionEventTap,
            MacNative.CGHeadInsertEventTap,
            MacNative.CGEventTapOptionDefault,
            mask,
            Marshal.GetFunctionPointerForDelegate(_callback),
            IntPtr.Zero);
        if (_tap == IntPtr.Zero)
        {
            Log?.Invoke("安装全局键鼠监听失败（通常是未授予辅助功能权限）。界面内按钮仍可正常录制/执行，但 F9/F10/Esc 全局热键不可用。");
            return;
        }

        var source = MacNative.CFMachPortCreateRunLoopSource(IntPtr.Zero, _tap, 0);
        _runLoop = MacNative.CFRunLoopGetCurrent();
        MacNative.CFRunLoopAddSource(_runLoop, source, MacConstants.RunLoopCommonModes);
        MacNative.CGEventTapEnable(_tap, true);

        MacNative.CFRunLoopRun();

        MacNative.CGEventTapEnable(_tap, false);
        if (source != IntPtr.Zero)
        {
            MacNative.CFRelease(source);
        }
        _tap = IntPtr.Zero;
    }

    private static ulong BuildEventMask()
    {
        uint[] types =
        {
            MacNative.CGEventLeftMouseDown, MacNative.CGEventLeftMouseUp,
            MacNative.CGEventRightMouseDown, MacNative.CGEventRightMouseUp,
            MacNative.CGEventOtherMouseDown, MacNative.CGEventOtherMouseUp,
            MacNative.CGEventMouseMoved,
            MacNative.CGEventLeftMouseDragged, MacNative.CGEventRightMouseDragged, MacNative.CGEventOtherMouseDragged,
            MacNative.CGEventKeyDown, MacNative.CGEventKeyUp, MacNative.CGEventFlagsChanged
        };
        var mask = 0UL;
        foreach (var type in types)
        {
            mask |= 1UL << (int)type;
        }
        return mask;
    }

    private IntPtr OnEventTap(IntPtr proxy, uint type, IntPtr eventRef, IntPtr userInfo)
    {
        try
        {
            return HandleEvent(type, eventRef);
        }
        catch
        {
            // 回调运行在原生线程上，任何异常都不能逃出去。
            return eventRef;
        }
    }

    private IntPtr HandleEvent(uint type, IntPtr eventRef)
    {
        if (type is MacNative.CGEventTapDisabledByTimeout or MacNative.CGEventTapDisabledByUserInput)
        {
            var tap = _tap;
            if (tap != IntPtr.Zero)
            {
                MacNative.CGEventTapEnable(tap, true);
            }
            return eventRef;
        }

        // 自身注入的事件（回放/移动光标）不参与录制，也不被鼠标锁定吞掉。
        var injected = MacNative.CGEventGetIntegerValueField(eventRef, MacNative.CGEventSourceUserData) == MacNative.InjectMark;
        if (injected)
        {
            return eventRef;
        }

        if (_mouseLocked && IsMouseEvent(type))
        {
            return IntPtr.Zero;
        }

        var point = MacGeometry.ToPixels(MacNative.CGEventGetLocation(eventRef));

        if (_pickingClick)
        {
            if (type == MacNative.CGEventLeftMouseDown)
            {
                _pickingClick = false;
                _swallowNextUp = true;
                ClickPicked?.Invoke(point.X, point.Y);
                return IntPtr.Zero;
            }
            if (_swallowNextUp && type == MacNative.CGEventLeftMouseUp)
            {
                _swallowNextUp = false;
                return IntPtr.Zero;
            }
        }

        switch (type)
        {
            case MacNative.CGEventLeftMouseDown:
                if (_recording)
                {
                    CaptureMouseDown(point.X, point.Y, "left");
                }
                break;
            case MacNative.CGEventRightMouseDown:
                if (_recording)
                {
                    CaptureMouseDown(point.X, point.Y, "right");
                }
                break;
            case MacNative.CGEventOtherMouseDown:
                if (_recording)
                {
                    CaptureMouseDown(point.X, point.Y, "middle");
                }
                break;
            case MacNative.CGEventLeftMouseUp:
                if (_recording)
                {
                    CaptureMouseUp(point.X, point.Y, "left");
                }
                break;
            case MacNative.CGEventRightMouseUp:
                if (_recording)
                {
                    CaptureMouseUp(point.X, point.Y, "right");
                }
                break;
            case MacNative.CGEventOtherMouseUp:
                if (_recording)
                {
                    CaptureMouseUp(point.X, point.Y, "middle");
                }
                break;
            case MacNative.CGEventMouseMoved:
            case MacNative.CGEventLeftMouseDragged:
            case MacNative.CGEventRightMouseDragged:
            case MacNative.CGEventOtherMouseDragged:
                if (_recording)
                {
                    ReportMove(point.X, point.Y);
                }
                break;
            case MacNative.CGEventKeyDown:
            {
                var keyCode = (ushort)MacNative.CGEventGetIntegerValueField(eventRef, KeyboardKeycodeField);
                return HandleKeyDown(keyCode, eventRef);
            }
            case MacNative.CGEventKeyUp:
            {
                var keyCode = (ushort)MacNative.CGEventGetIntegerValueField(eventRef, KeyboardKeycodeField);
                if (_recording)
                {
                    OnKeyUp(keyCode);
                }
                break;
            }
        }

        return eventRef;
    }

    private static bool IsMouseEvent(uint type) => type is
        MacNative.CGEventLeftMouseDown or MacNative.CGEventLeftMouseUp
        or MacNative.CGEventRightMouseDown or MacNative.CGEventRightMouseUp
        or MacNative.CGEventOtherMouseDown or MacNative.CGEventOtherMouseUp
        or MacNative.CGEventMouseMoved
        or MacNative.CGEventLeftMouseDragged or MacNative.CGEventRightMouseDragged or MacNative.CGEventOtherMouseDragged
        or MacNative.CGEventScrollWheel;

    private IntPtr HandleKeyDown(ushort keyCode, IntPtr eventRef)
    {
        if (keyCode == KeyCodeF9)
        {
            ToggleRecordingRequested?.Invoke();
            return eventRef;
        }
        if (keyCode == KeyCodeF10 && StepHotkeyEnabled)
        {
            // 吞掉按键，避免触发目标程序自己的功能键行为。
            StepRequested?.Invoke();
            return IntPtr.Zero;
        }
        if (keyCode == KeyCodeEscape)
        {
            if (_pickingClick)
            {
                _pickingClick = false;
                ClickPickCancelled?.Invoke();
                return IntPtr.Zero;
            }
            if (_recording)
            {
                StopRecordingRequested?.Invoke();
                return IntPtr.Zero;
            }
            if (ExecutionActive)
            {
                StopRequested?.Invoke();
                return IntPtr.Zero;
            }
        }

        if (_recording)
        {
            OnKeyDown(keyCode);
        }
        return eventRef;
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

    public void SetClickDelayMs(int delayMs) => _clickDelayMs = Math.Max(0, delayMs);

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

    public void SetMouseLock(bool enabled) => _mouseLocked = enabled;

    public void BeginClickPick() => _pickingClick = true;

    public void CancelClickPick() => _pickingClick = false;

    private void CaptureMouseDown(int x, int y, string button)
    {
        if (MacWindowLocator.IsOwnProcessAtPoint(x, y))
        {
            return;
        }
        _pendingClick = new PendingClick(
            x,
            y,
            button,
            Environment.TickCount64,
            _windows.GetAtPoint(x, y));
    }

    private void CaptureMouseUp(int x, int y, string button)
    {
        var pending = _pendingClick;
        _pendingClick = null;
        if (pending == null || pending.Button != button)
        {
            return;
        }

        var dx = x - pending.X;
        var dy = y - pending.Y;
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
            // 拖动起点也采集参考图（80×48），回放时可校正整条拖动路径的位置。
            const int tplW = 80;
            const int tplH = 48;
            var dragTemplate = MacScreenCapture.CaptureGray(pending.X - tplW / 2, pending.Y - tplH / 2, tplW, tplH);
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
        }

        const int clickTplW = 80;
        const int clickTplH = 48;
        var template = MacScreenCapture.CaptureGray(pending.X - clickTplW / 2, pending.Y - clickTplH / 2, clickTplW, clickTplH);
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
        ActionReported?.Invoke($"鼠标{ButtonLabel(button)}点击 ({pending.X}, {pending.Y})");
    }

    private bool TryMergeDoubleClick(PendingClick pending, string button, long now)
    {
        var last = _lastClickStep;
        if (last == null
            || !ReferenceEquals(last, _lastStep)
            || !string.Equals(_lastClickButton, button, StringComparison.Ordinal)
            || GetClicks(last) != 1
            || now - _lastClickTick > DoubleClickMs)
        {
            return false;
        }

        if (Math.Abs(pending.X - _lastClickX) > DoubleClickTolerancePx
            || Math.Abs(pending.Y - _lastClickY) > DoubleClickTolerancePx)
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

    private void OnKeyDown(ushort keyCode)
    {
        var name = KeyName(keyCode);
        if (string.IsNullOrEmpty(name))
        {
            return;
        }
        if (!_pressed.Add(name))
        {
            return;
        }
        if (IsModifier(name))
        {
            return;
        }

        var ctrl = _pressed.Contains("ctrl");
        var alt = _pressed.Contains("alt");
        var shift = _pressed.Contains("shift");
        var win = _pressed.Contains("win");

        if (!ctrl && !alt && !win && IsPrintable(name))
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
        keys.Add(name);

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

    private void OnKeyUp(ushort keyCode)
    {
        var name = KeyName(keyCode);
        if (!string.IsNullOrEmpty(name))
        {
            _pressed.Remove(name);
        }
    }

    private void ReportMove(int x, int y)
    {
        var now = Environment.TickCount64;
        if (now - _lastMoveReportTick < 250)
        {
            return;
        }
        if (Math.Abs(x - _lastMoveX) + Math.Abs(y - _lastMoveY) < 8)
        {
            return;
        }
        _lastMoveReportTick = now;
        _lastMoveX = x;
        _lastMoveY = y;
        ActionReported?.Invoke($"鼠标移动至 ({x}, {y})");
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

    private static bool IsModifier(string name) =>
        name is "ctrl" or "shift" or "alt" or "win";

    private static bool IsPrintable(string name) =>
        name.Length == 1 && name[0] is >= '!' and <= '~';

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

    /// <summary>把 macOS 虚拟键码翻译成与 Windows 版一致的可读键名。</summary>
    private static string KeyName(ushort keyCode)
    {
        if (KeyNames.TryGetValue(keyCode, out var name))
        {
            return name;
        }
        return "";
    }

    private static readonly Dictionary<ushort, string> KeyNames = new()
    {
        [0x00] = "a", [0x0B] = "b", [0x08] = "c", [0x02] = "d", [0x0E] = "e", [0x03] = "f",
        [0x05] = "g", [0x04] = "h", [0x22] = "i", [0x26] = "j", [0x28] = "k", [0x25] = "l",
        [0x2E] = "m", [0x2D] = "n", [0x1F] = "o", [0x23] = "p", [0x0C] = "q", [0x0F] = "r",
        [0x01] = "s", [0x11] = "t", [0x20] = "u", [0x09] = "v", [0x0D] = "w", [0x07] = "x",
        [0x10] = "y", [0x06] = "z",
        [0x12] = "1", [0x13] = "2", [0x14] = "3", [0x15] = "4", [0x17] = "5",
        [0x16] = "6", [0x1A] = "7", [0x1C] = "8", [0x19] = "9", [0x1D] = "0",
        [0x1B] = "-", [0x18] = "=", [0x21] = "[", [0x1E] = "]", [0x2A] = "\\",
        [0x29] = ";", [0x27] = "'", [0x2B] = ",", [0x2F] = ".", [0x2C] = "/", [0x32] = "`",
        [0x24] = "enter", [0x30] = "tab", [0x35] = "esc", [0x31] = "space",
        [0x33] = "backspace", [0x75] = "delete", [0x72] = "insert",
        [0x7B] = "left", [0x7C] = "right", [0x7D] = "down", [0x7E] = "up",
        [0x73] = "home", [0x77] = "end", [0x74] = "pageup", [0x79] = "pagedown",
        [0x7A] = "f1", [0x78] = "f2", [0x63] = "f3", [0x76] = "f4",
        [0x60] = "f5", [0x61] = "f6", [0x62] = "f7", [0x64] = "f8",
        [0x65] = "f9", [0x6D] = "f10", [0x67] = "f11", [0x6F] = "f12",
        [0x37] = "win", [0x38] = "shift", [0x3A] = "alt", [0x3B] = "ctrl"
    };

    public void Dispose()
    {
        _recording = false;
        _mouseLocked = false;
        var runLoop = _runLoop;
        if (runLoop != IntPtr.Zero)
        {
            MacNative.CFRunLoopStop(runLoop);
        }
        _thread?.Join(1000);
        _thread = null;
    }

    private sealed record PendingClick(int X, int Y, string Button, long Tick, WindowInfo? Window);
}
