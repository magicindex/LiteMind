using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform.Windows;

public sealed class WindowsInputBackend : IInputBackend
{
    private static readonly int InputSize = Marshal.SizeOf<Win32.INPUT>();

    private static readonly Dictionary<string, ushort> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11,
        ["control"] = 0x11,
        ["shift"] = 0x10,
        ["alt"] = 0x12,
        ["win"] = 0x5B,
        ["enter"] = 0x0D,
        ["return"] = 0x0D,
        ["tab"] = 0x09,
        ["esc"] = 0x1B,
        ["escape"] = 0x1B,
        ["space"] = 0x20,
        ["backspace"] = 0x08,
        ["delete"] = 0x2E,
        ["del"] = 0x2E,
        ["insert"] = 0x2D,
        ["left"] = 0x25,
        ["up"] = 0x26,
        ["right"] = 0x27,
        ["down"] = 0x28,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["pageup"] = 0x21,
        ["pagedown"] = 0x22,
        ["f1"] = 0x70,
        ["f2"] = 0x71,
        ["f3"] = 0x72,
        ["f4"] = 0x73,
        ["f5"] = 0x74,
        ["f6"] = 0x75,
        ["f7"] = 0x76,
        ["f8"] = 0x77,
        ["f9"] = 0x78,
        ["f10"] = 0x79,
        ["f11"] = 0x7A,
        ["f12"] = 0x7B,
        ["-"] = 0xBD,
        ["="] = 0xBB,
        [","] = 0xBC,
        ["."] = 0xBE,
        ["/"] = 0xBF,
        [";"] = 0xBA,
        ["'"] = 0xDE,
        ["["] = 0xDB,
        ["]"] = 0xDD,
        ["\\"] = 0xDC,
        ["`"] = 0xC0
    };

    public void MoveTo(int x, int y) => Win32.SetCursorPos(x, y);

    public (int X, int Y) GetCursorPosition()
        => Win32.GetCursorPos(out var point) ? (point.X, point.Y) : (0, 0);

    public void Click(string button, int clicks)
    {
        var (down, up) = button.ToLowerInvariant() switch
        {
            "right" => (Win32.MOUSEEVENTF_RIGHTDOWN, Win32.MOUSEEVENTF_RIGHTUP),
            "middle" => (Win32.MOUSEEVENTF_MIDDLEDOWN, Win32.MOUSEEVENTF_MIDDLEUP),
            _ => (Win32.MOUSEEVENTF_LEFTDOWN, Win32.MOUSEEVENTF_LEFTUP)
        };

        for (var i = 0; i < clicks; i++)
        {
            Send(MouseInput(down), MouseInput(up));
            if (i + 1 < clicks)
            {
                Thread.Sleep(45);
            }
        }
    }

    public void Drag(IReadOnlyList<(int X, int Y)> points, int durationMs, string button)
    {
        if (points.Count == 0)
        {
            return;
        }

        var (down, up) = button.ToLowerInvariant() switch
        {
            "right" => (Win32.MOUSEEVENTF_RIGHTDOWN, Win32.MOUSEEVENTF_RIGHTUP),
            "middle" => (Win32.MOUSEEVENTF_MIDDLEDOWN, Win32.MOUSEEVENTF_MIDDLEUP),
            _ => (Win32.MOUSEEVENTF_LEFTDOWN, Win32.MOUSEEVENTF_LEFTUP)
        };

        var total = Math.Max(150, durationMs);
        var start = points[0];
        Win32.SetCursorPos(start.X, start.Y);
        Thread.Sleep(60);
        Send(MouseInput(down));
        Thread.Sleep(60);

        var previous = start;
        var segmentMs = Math.Max(60, total / Math.Max(1, points.Count - 1));
        for (var i = 1; i < points.Count; i++)
        {
            var target = points[i];
            var distance = Math.Max(1, Math.Abs(target.X - previous.X) + Math.Abs(target.Y - previous.Y));
            var steps = Math.Clamp(distance / 6, 10, 240);
            var delay = Math.Max(2, segmentMs / steps);
            // 拖动（点击→移动→松开）走直线路径：不叠加贝塞尔弯曲与抖动，仅直线插值连接录制点，端点精确。
            var path = MouseTrajectory.Build(previous.X, previous.Y, target.X, target.Y, steps, curve: 0, jitterPx: 0);
            for (var s = 1; s < path.Count; s++)
            {
                Win32.SetCursorPos(path[s].X, path[s].Y);
                Thread.Sleep(delay);
            }
            Win32.SetCursorPos(target.X, target.Y);
            previous = target;
        }

        Thread.Sleep(60);
        Send(MouseInput(up));
    }

    public void KeyCombo(IReadOnlyList<string> keys)    {
        var virtualKeys = keys
            .Select(ToVirtualKey)
            .Where(vk => vk != 0)
            .ToList();
        if (virtualKeys.Count == 0)
        {
            return;
        }

        for (var i = 0; i < virtualKeys.Count - 1; i++)
        {
            Send(KeyInput(virtualKeys[i], false));
        }

        var last = virtualKeys[^1];
        Send(KeyInput(last, false), KeyInput(last, true));

        for (var i = virtualKeys.Count - 2; i >= 0; i--)
        {
            Send(KeyInput(virtualKeys[i], true));
        }
    }

    public void SendText(string text)
    {
        foreach (var ch in text)
        {
            Send(
                new Win32.INPUT
                {
                    type = Win32.INPUT_KEYBOARD,
                    u = new Win32.InputUnion
                    {
                        ki = new Win32.KEYBDINPUT
                        {
                            wScan = ch,
                            dwFlags = Win32.KEYEVENTF_UNICODE
                        }
                    }
                },
                new Win32.INPUT
                {
                    type = Win32.INPUT_KEYBOARD,
                    u = new Win32.InputUnion
                    {
                        ki = new Win32.KEYBDINPUT
                        {
                            wScan = ch,
                            dwFlags = Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP
                        }
                    }
                });
            Thread.Sleep(4);
        }
    }

    public void SetClipboardText(string text)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (!Win32.OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(40);
                continue;
            }

            try
            {
                Win32.EmptyClipboard();
                var bytes = Encoding.Unicode.GetBytes(text + "\0");
                var handle = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (UIntPtr)bytes.Length);
                if (handle == IntPtr.Zero)
                {
                    return;
                }
                var pointer = Win32.GlobalLock(handle);
                if (pointer == IntPtr.Zero)
                {
                    Win32.GlobalFree(handle);
                    return;
                }
                try
                {
                    Marshal.Copy(bytes, 0, pointer, bytes.Length);
                }
                finally
                {
                    Win32.GlobalUnlock(handle);
                }
                if (Win32.SetClipboardData(Win32.CF_UNICODETEXT, handle) == IntPtr.Zero)
                {
                    Win32.GlobalFree(handle);
                }
                return;
            }
            finally
            {
                Win32.CloseClipboard();
            }
        }
    }

    public string? GetClipboardText()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (!Win32.OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(40);
                continue;
            }

            try
            {
                var handle = Win32.GetClipboardData(Win32.CF_UNICODETEXT);
                if (handle == IntPtr.Zero)
                {
                    return null;
                }
                var pointer = Win32.GlobalLock(handle);
                if (pointer == IntPtr.Zero)
                {
                    return null;
                }
                try
                {
                    return Marshal.PtrToStringUni(pointer);
                }
                finally
                {
                    Win32.GlobalUnlock(handle);
                }
            }
            finally
            {
                Win32.CloseClipboard();
            }
        }
        return null;
    }

    public static ushort ToVirtualKey(string key)
    {
        var normalized = key.Trim();
        if (normalized.Length == 0)
        {
            return 0;
        }
        if (NamedKeys.TryGetValue(normalized, out var named))
        {
            return named;
        }
        if (normalized.StartsWith("vk_0x", StringComparison.OrdinalIgnoreCase)
            && ushort.TryParse(normalized[5..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var raw))
        {
            return raw;
        }
        if (normalized.Length == 1)
        {
            var ch = char.ToUpperInvariant(normalized[0]);
            if (ch is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                return ch;
            }
            var scan = Win32.VkKeyScan(normalized[0]);
            if (scan != -1)
            {
                return (ushort)(scan & 0xFF);
            }
        }
        return 0;
    }

    private static void Send(params Win32.INPUT[] inputs)
    {
        if (inputs.Length == 0)
        {
            return;
        }
        Win32.SendInput((uint)inputs.Length, inputs, InputSize);
    }

    private static Win32.INPUT MouseInput(uint flags) => new()
    {
        type = Win32.INPUT_MOUSE,
        u = new Win32.InputUnion
        {
            mi = new Win32.MOUSEINPUT
            {
                dwFlags = flags
            }
        }
    };

    private static Win32.INPUT KeyInput(ushort virtualKey, bool keyUp) => new()
    {
        type = Win32.INPUT_KEYBOARD,
        u = new Win32.InputUnion
        {
            ki = new Win32.KEYBDINPUT
            {
                wVk = virtualKey,
                dwFlags = keyUp ? Win32.KEYEVENTF_KEYUP : 0
            }
        }
    };
}
