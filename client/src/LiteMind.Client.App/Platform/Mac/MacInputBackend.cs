using System;
using System.Diagnostics;
using System.Text;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform.Mac;

/// <summary>
/// macOS 输入注入：鼠标移动/点击/拖动走 CGEvent，文本走 Unicode 键盘事件，剪贴板用 pbcopy/pbpaste。
/// 所有注入事件都打上 <see cref="MacNative.InjectMark"/> 标记，录制钩子据此忽略自身回放动作。
/// </summary>
public sealed class MacInputBackend : IInputBackend
{
    private static readonly IntPtr EventSource = MacNative.CGEventSourceCreate(MacNative.CGEventSourceStateHIDSystemState);

    private static readonly Dictionary<string, ushort> NamedKeys = BuildNamedKeys();

    private static readonly Dictionary<string, ulong> ModifierFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = MacNative.FlagControl,
        ["control"] = MacNative.FlagControl,
        ["shift"] = MacNative.FlagShift,
        ["alt"] = MacNative.FlagAlternate,
        ["option"] = MacNative.FlagAlternate,
        ["win"] = MacNative.FlagCommand,
        ["cmd"] = MacNative.FlagCommand,
        ["command"] = MacNative.FlagCommand
    };

    public void MoveTo(int x, int y) => Warp(MacGeometry.ToPoints(x, y));

    public (int X, int Y) GetCursorPosition()
    {
        var evt = MacNative.CGEventCreate(IntPtr.Zero);
        if (evt == IntPtr.Zero)
        {
            return (0, 0);
        }
        try
        {
            return MacGeometry.ToPixels(MacNative.CGEventGetLocation(evt));
        }
        finally
        {
            MacNative.CFRelease(evt);
        }
    }

    public void Click(string button, int clicks)
    {
        var (down, up, mouseButton) = button.ToLowerInvariant() switch
        {
            "right" => (MacNative.CGEventRightMouseDown, MacNative.CGEventRightMouseUp, 1u),
            "middle" => (MacNative.CGEventOtherMouseDown, MacNative.CGEventOtherMouseUp, 2u),
            _ => (MacNative.CGEventLeftMouseDown, MacNative.CGEventLeftMouseUp, 0u)
        };

        for (var i = 0; i < Math.Max(1, clicks); i++)
        {
            var point = CurrentPoint();
            PostMouse(down, point, mouseButton);
            PostMouse(up, point, mouseButton);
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

        var (down, up, drag, mouseButton) = button.ToLowerInvariant() switch
        {
            "right" => (MacNative.CGEventRightMouseDown, MacNative.CGEventRightMouseUp, MacNative.CGEventRightMouseDragged, 1u),
            "middle" => (MacNative.CGEventOtherMouseDown, MacNative.CGEventOtherMouseUp, MacNative.CGEventOtherMouseDragged, 2u),
            _ => (MacNative.CGEventLeftMouseDown, MacNative.CGEventLeftMouseUp, MacNative.CGEventLeftMouseDragged, 0u)
        };

        var total = Math.Max(150, durationMs);
        var start = MacGeometry.ToPoints(points[0].X, points[0].Y);
        Warp(start);
        Thread.Sleep(60);
        PostMouse(down, start, mouseButton);
        Thread.Sleep(60);

        var previous = points[0];
        var segmentMs = Math.Max(60, total / Math.Max(1, points.Count - 1));
        for (var i = 1; i < points.Count; i++)
        {
            var target = points[i];
            var distance = Math.Max(1, Math.Abs(target.X - previous.X) + Math.Abs(target.Y - previous.Y));
            var steps = Math.Clamp(distance / 6, 10, 240);
            var delay = Math.Max(2, segmentMs / steps);
            var path = MouseTrajectory.Build(previous.X, previous.Y, target.X, target.Y, steps, curve: 0, jitterPx: 0);
            for (var s = 1; s < path.Count; s++)
            {
                PostMouse(drag, MacGeometry.ToPoints(path[s].X, path[s].Y), mouseButton);
                Thread.Sleep(delay);
            }
            PostMouse(drag, MacGeometry.ToPoints(target.X, target.Y), mouseButton);
            previous = target;
        }

        Thread.Sleep(60);
        PostMouse(up, MacGeometry.ToPoints(previous.X, previous.Y), mouseButton);
    }

    public void KeyCombo(IReadOnlyList<string> keys)
    {
        var sequence = new List<(ushort Code, ulong Flag)>();
        foreach (var key in keys)
        {
            if (TryResolve(key, out var code, out var flag))
            {
                sequence.Add((code, flag));
            }
        }
        if (sequence.Count == 0)
        {
            return;
        }

        var held = 0UL;
        for (var i = 0; i < sequence.Count - 1; i++)
        {
            held |= sequence[i].Flag;
            PostKey(sequence[i].Code, true, held);
        }

        var last = sequence[^1];
        PostKey(last.Code, true, held | last.Flag);
        PostKey(last.Code, false, held | last.Flag);

        for (var i = sequence.Count - 2; i >= 0; i--)
        {
            held &= ~sequence[i].Flag;
            PostKey(sequence[i].Code, false, held);
        }
    }

    public void SendText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        // 按 UTF-16 单元分段注入：单次事件带整段文本效率高，但不能把代理对切开。
        var start = 0;
        while (start < text.Length)
        {
            var length = Math.Min(16, text.Length - start);
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1]))
            {
                length--;
            }
            if (length <= 0)
            {
                length = 1;
            }

            var units = new ushort[length];
            for (var i = 0; i < length; i++)
            {
                units[i] = text[start + i];
            }

            PostUnicode(units);
            start += length;
            Thread.Sleep(8);
        }
    }

    public void SetClipboardText(string text)
    {
        try
        {
            var psi = new ProcessStartInfo("/usr/bin/pbcopy")
            {
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null)
            {
                return;
            }
            process.StandardInput.Write(text);
            process.StandardInput.Close();
            process.WaitForExit(2000);
        }
        catch
        {
            // 剪贴板失败不阻断流程：调用方会回退到逐字符输入。
        }
    }

    public string? GetClipboardText()
    {
        try
        {
            var psi = new ProcessStartInfo("/usr/bin/pbpaste")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null)
            {
                return null;
            }
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit(2000);
            return text;
        }
        catch
        {
            return null;
        }
    }

    private static void Warp(CGPoint point)
    {
        MacNative.CGAssociateMouseAndMouseCursorPosition(1);
        MacNative.CGWarpMouseCursorPosition(point);
    }

    private static CGPoint CurrentPoint()
    {
        var evt = MacNative.CGEventCreate(IntPtr.Zero);
        if (evt == IntPtr.Zero)
        {
            return new CGPoint(0, 0);
        }
        try
        {
            return MacNative.CGEventGetLocation(evt);
        }
        finally
        {
            MacNative.CFRelease(evt);
        }
    }

    private static void PostMouse(uint type, CGPoint point, uint button)
    {
        var evt = MacNative.CGEventCreateMouseEvent(EventSource, type, point, button);
        if (evt == IntPtr.Zero)
        {
            return;
        }
        try
        {
            MacNative.CGEventSetIntegerValueField(evt, MacNative.CGEventSourceUserData,
                MacNative.InjectMark);
            MacNative.CGEventPost(MacNative.CGHIDEventTap, evt);
        }
        finally
        {
            MacNative.CFRelease(evt);
        }
    }

    private static void PostKey(ushort keyCode, bool keyDown, ulong flags)
    {
        var evt = MacNative.CGEventCreateKeyboardEvent(EventSource, keyCode, keyDown);
        if (evt == IntPtr.Zero)
        {
            return;
        }
        try
        {
            if (flags != 0)
            {
                MacNative.CGEventSetFlags(evt, flags);
            }
            MacNative.CGEventSetIntegerValueField(evt, MacNative.CGEventSourceUserData, MacNative.InjectMark);
            MacNative.CGEventPost(MacNative.CGHIDEventTap, evt);
        }
        finally
        {
            MacNative.CFRelease(evt);
        }
    }

    private static void PostUnicode(ushort[] units)
    {
        foreach (var keyDown in new[] { true, false })
        {
            var evt = MacNative.CGEventCreateKeyboardEvent(EventSource, 0, keyDown);
            if (evt == IntPtr.Zero)
            {
                continue;
            }
            try
            {
                MacNative.CGEventKeyboardSetUnicodeString(evt, (nuint)units.Length, units);
                MacNative.CGEventSetIntegerValueField(evt, MacNative.CGEventSourceUserData, MacNative.InjectMark);
                MacNative.CGEventPost(MacNative.CGHIDEventTap, evt);
            }
            finally
            {
                MacNative.CFRelease(evt);
            }
        }
    }

    private static bool TryResolve(string key, out ushort keyCode, out ulong flag)
    {
        keyCode = 0;
        flag = 0;
        var normalized = key.Trim();
        if (normalized.Length == 0)
        {
            return false;
        }
        if (ModifierFlags.TryGetValue(normalized, out flag))
        {
            return NamedKeys.TryGetValue(normalized, out keyCode);
        }
        if (NamedKeys.TryGetValue(normalized, out keyCode))
        {
            return true;
        }
        if (normalized.Length == 1 && NamedKeys.TryGetValue(normalized.ToLowerInvariant(), out keyCode))
        {
            return true;
        }
        return false;
    }

    private static Dictionary<string, ushort> BuildNamedKeys()
    {
        var map = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            // 修饰键
            ["ctrl"] = 0x3B,
            ["control"] = 0x3B,
            ["shift"] = 0x38,
            ["alt"] = 0x3A,
            ["option"] = 0x3A,
            ["win"] = 0x37,
            ["cmd"] = 0x37,
            ["command"] = 0x37,
            // 功能键
            ["enter"] = 0x24,
            ["return"] = 0x24,
            ["tab"] = 0x30,
            ["esc"] = 0x35,
            ["escape"] = 0x35,
            ["space"] = 0x31,
            ["backspace"] = 0x33,
            ["delete"] = 0x75,
            ["del"] = 0x75,
            ["insert"] = 0x72,
            ["left"] = 0x7B,
            ["right"] = 0x7C,
            ["down"] = 0x7D,
            ["up"] = 0x7E,
            ["home"] = 0x73,
            ["end"] = 0x77,
            ["pageup"] = 0x74,
            ["pagedown"] = 0x79,
            ["f1"] = 0x7A,
            ["f2"] = 0x78,
            ["f3"] = 0x63,
            ["f4"] = 0x76,
            ["f5"] = 0x60,
            ["f6"] = 0x61,
            ["f7"] = 0x62,
            ["f8"] = 0x64,
            ["f9"] = 0x65,
            ["f10"] = 0x6D,
            ["f11"] = 0x67,
            ["f12"] = 0x6F,
            // 符号
            ["-"] = 0x1B,
            ["="] = 0x18,
            ["["] = 0x21,
            ["]"] = 0x1E,
            ["\\"] = 0x2A,
            [";"] = 0x29,
            ["'"] = 0x27,
            [","] = 0x2B,
            ["."] = 0x2F,
            ["/"] = 0x2C,
            ["`"] = 0x32
        };

        var letters = new (char Ch, ushort Code)[]
        {
            ('a', 0x00), ('b', 0x0B), ('c', 0x08), ('d', 0x02), ('e', 0x0E), ('f', 0x03), ('g', 0x05),
            ('h', 0x04), ('i', 0x22), ('j', 0x26), ('k', 0x28), ('l', 0x25), ('m', 0x2E), ('n', 0x2D),
            ('o', 0x1F), ('p', 0x23), ('q', 0x0C), ('r', 0x0F), ('s', 0x01), ('t', 0x11), ('u', 0x20),
            ('v', 0x09), ('w', 0x0D), ('x', 0x07), ('y', 0x10), ('z', 0x06)
        };
        foreach (var (ch, code) in letters)
        {
            map[ch.ToString()] = code;
        }

        var digits = new (char Ch, ushort Code)[]
        {
            ('1', 0x12), ('2', 0x13), ('3', 0x14), ('4', 0x15), ('5', 0x17),
            ('6', 0x16), ('7', 0x1A), ('8', 0x1C), ('9', 0x19), ('0', 0x1D)
        };
        foreach (var (ch, code) in digits)
        {
            map[ch.ToString()] = code;
        }

        return map;
    }
}
