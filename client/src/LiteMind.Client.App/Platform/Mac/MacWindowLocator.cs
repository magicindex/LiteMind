using System;
using System.Text;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform.Mac;

/// <summary>
/// macOS 窗口定位：用 CGWindowListCopyWindowInfo 枚举屏幕上的窗口。
/// macOS 没有 Win32 的窗口类名概念，ClassName 留空；标题取 kCGWindowName（需要屏幕录制权限），
/// 进程字段用窗口所属 App 名称（kCGWindowOwnerName）。
/// </summary>
public sealed class MacWindowLocator : IWindowProbe
{
    private const uint OnScreenOnly = 1;
    private const uint NullWindow = 0;

    /// <summary>kCFNumberDoubleType。</summary>
    private const nint NumberDouble = 13;

    public WindowInfo? Find(WindowQuery query)
    {
        if (string.IsNullOrWhiteSpace(query.Title)
            && string.IsNullOrWhiteSpace(query.ClassName)
            && string.IsNullOrWhiteSpace(query.Process))
        {
            return null;
        }

        foreach (var window in Enumerate())
        {
            if (Matches(query, window) && window.Width > 0 && window.Height > 0)
            {
                return window;
            }
        }
        return null;
    }

    public WindowInfo? GetAtPoint(int x, int y)
    {
        // 列表本身是前到后排序，第一个命中的就是最上层窗口。
        foreach (var window in Enumerate())
        {
            if (window.Width <= 0 || window.Height <= 0)
            {
                continue;
            }
            if (x >= window.Left && x < window.Left + window.Width
                && y >= window.Top && y < window.Top + window.Height)
            {
                return window;
            }
        }
        return null;
    }

    /// <summary>该坐标处窗口是否属于本进程（录制时用于忽略点在自己界面上的操作）。</summary>
    internal static bool IsOwnProcessAtPoint(int x, int y)
    {
        var list = MacNative.CGWindowListCopyWindowInfo(OnScreenOnly, NullWindow);
        if (list == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            var count = (int)MacNative.CFArrayGetCount(list);
            for (var i = 0; i < count; i++)
            {
                var dict = MacNative.CFArrayGetValueAtIndex(list, i);
                if (dict == IntPtr.Zero)
                {
                    continue;
                }
                if (ReadNumber(dict, MacConstants.WindowLayer, 1) != 0)
                {
                    continue;
                }
                if (!MacNative.CGRectMakeWithDictionaryRepresentation(
                        MacNative.CFDictionaryGetValue(dict, MacConstants.WindowBounds), out var rect))
                {
                    continue;
                }
                var scale = MacGeometry.Scale;
                var left = rect.Origin.X * scale;
                var top = rect.Origin.Y * scale;
                var right = left + rect.Size.Width * scale;
                var bottom = top + rect.Size.Height * scale;
                if (x < left || x >= right || y < top || y >= bottom)
                {
                    continue;
                }
                var pid = (int)ReadNumber(dict, MacConstants.WindowOwnerPid, 0);
                return pid == Environment.ProcessId;
            }
        }
        finally
        {
            MacNative.CFRelease(list);
        }
        return false;
    }

    private static IEnumerable<WindowInfo> Enumerate()
    {
        var list = MacNative.CGWindowListCopyWindowInfo(OnScreenOnly, NullWindow);
        if (list == IntPtr.Zero)
        {
            yield break;
        }
        try
        {
            var count = (int)MacNative.CFArrayGetCount(list);
            for (var i = 0; i < count; i++)
            {
                var dict = MacNative.CFArrayGetValueAtIndex(list, i);
                if (dict == IntPtr.Zero)
                {
                    continue;
                }
                // 只取普通窗口层（layer 0）：跳过菜单栏、Dock、悬浮面板等。
                if (ReadNumber(dict, MacConstants.WindowLayer, 1) != 0)
                {
                    continue;
                }
                var boundsValue = MacNative.CFDictionaryGetValue(dict, MacConstants.WindowBounds);
                if (boundsValue == IntPtr.Zero
                    || !MacNative.CGRectMakeWithDictionaryRepresentation(boundsValue, out var rect))
                {
                    continue;
                }
                if (rect.Size.Width <= 0 || rect.Size.Height <= 0)
                {
                    continue;
                }

                var scale = MacGeometry.Scale;
                var owner = ReadString(dict, MacConstants.WindowOwnerName);
                var title = ReadString(dict, MacConstants.WindowName);
                var number = (int)ReadNumber(dict, MacConstants.WindowNumber, 0);

                yield return new WindowInfo(
                    (IntPtr)number,
                    (int)Math.Round(rect.Origin.X * scale),
                    (int)Math.Round(rect.Origin.Y * scale),
                    (int)Math.Round(rect.Size.Width * scale),
                    (int)Math.Round(rect.Size.Height * scale),
                    title,
                    "",
                    owner);
            }
        }
        finally
        {
            MacNative.CFRelease(list);
        }
    }

    private static bool Matches(WindowQuery query, WindowInfo info)
    {
        if (!string.IsNullOrWhiteSpace(query.Title)
            && !info.Title.Contains(query.Title, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(query.ClassName)
            && !string.Equals(query.ClassName, info.ClassName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(query.Process)
            && !string.Equals(query.Process, info.Process, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    private static string ReadString(IntPtr dict, IntPtr key)
    {
        if (key == IntPtr.Zero)
        {
            return "";
        }
        var value = MacNative.CFDictionaryGetValue(dict, key);
        if (value == IntPtr.Zero)
        {
            return "";
        }
        var buffer = new byte[1024];
        return MacNative.CFStringGetCString(value, buffer, buffer.Length, MacNative.CFStringEncodingUtf8)
            ? Encoding.UTF8.GetString(buffer).TrimEnd('\0')
            : "";
    }

    private static double ReadNumber(IntPtr dict, IntPtr key, double fallback)
    {
        if (key == IntPtr.Zero)
        {
            return fallback;
        }
        var value = MacNative.CFDictionaryGetValue(dict, key);
        if (value == IntPtr.Zero)
        {
            return fallback;
        }
        return MacNative.CFNumberGetValue(value, NumberDouble, out var number) ? number : fallback;
    }
}
