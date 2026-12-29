using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using LiteMind.Client.App.Platform.Mac;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform;

/// <summary>macOS 平台服务装配：单实例、虚拟桌面范围、覆盖层窗口属性、系统光标。</summary>
internal static class PlatformBackend
{
    private static readonly Lazy<IInputBackend> _input = new(() => new MacInputBackend());

    /// <summary>单实例锁文件：放在 ~/Library/Application Support/LiteMind 下。</summary>
    private static readonly string LockPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "Application Support", "LiteMind", "instance.lock");

    private static bool _cursorHidden;

    public static IInputBackend Input => _input.Value;

    public static IInputService CreateInputService() => new MacInputService();

    public static IWindowProbe CreateWindowLocator() => new MacWindowLocator();

    public static IScreenMatcher CreateScreenMatcher() => new ScreenMatcher(MacScreenCapture.CaptureGray);

    /// <summary>抓搜索区灰度图：供服务端兜底识别复用同一抓屏来源。</summary>
    public static bool CaptureRegionGray(int x, int y, int w, int h, byte[] buffer)
        => MacScreenCapture.CaptureGray(x, y, w, h, buffer);

    public static IOverlay CreateOverlay() => new AvaloniaCountdownOverlay();

    public static (int X, int Y) GetCursorPosition() => Input.GetCursorPosition();

    public static VirtualScreen GetVirtualScreen()
    {
        var displays = new uint[16];
        if (MacNative.CGGetActiveDisplayList((uint)displays.Length, displays, out var count) != 0 || count == 0)
        {
            return new VirtualScreen(0, 0, 0, 0);
        }

        var scale = MacGeometry.Scale;
        double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
        for (var i = 0; i < count; i++)
        {
            var bounds = MacNative.CGDisplayBounds(displays[i]);
            left = Math.Min(left, bounds.Origin.X);
            top = Math.Min(top, bounds.Origin.Y);
            right = Math.Max(right, bounds.Origin.X + bounds.Size.Width);
            bottom = Math.Max(bottom, bounds.Origin.Y + bounds.Size.Height);
        }
        if (right <= left || bottom <= top)
        {
            return new VirtualScreen(0, 0, 0, 0);
        }
        return new VirtualScreen(
            (int)Math.Round(left * scale),
            (int)Math.Round(top * scale),
            (int)Math.Round((right - left) * scale),
            (int)Math.Round((bottom - top) * scale));
    }

    /// <summary>
    /// 用独占文件锁做单实例：第二次启动拿不到锁即认为已有实例。
    /// 进程退出时系统自动释放，不会留下死锁。
    /// </summary>
    public static IDisposable? TryAcquireSingleInstance()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LockPath)!);
            return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // 目录不可写时退化为多实例，不阻断启动。
            return new MemoryStream(0);
        }
    }

    public static void ActivateExistingWindow()
    {
        try
        {
            var directory = AppContext.BaseDirectory;
            var index = directory.IndexOf(".app", StringComparison.OrdinalIgnoreCase);
            if (index > 0)
            {
                var bundle = directory[..(index + 4)];
                Process.Start("/usr/bin/open", $"-a \"{bundle}\"");
                return;
            }
            Process.Start("/usr/bin/open", "-a LiteMind");
        }
        catch
        {
            // 唤起失败不影响新进程退出。
        }
    }

    /// <summary>覆盖层：点击穿透（NSWindow ignoresMouseEvents）+ 悬浮层级，不抢焦点。</summary>
    public static void ApplyOverlayWindow(IntPtr handle)
    {
        if (!IsWindowObject(handle))
        {
            return;
        }
        try
        {
            var ignoresMouse = MacNative.sel_registerName("setIgnoresMouseEvents:");
            MacNative.objc_msgSend_byte(handle, ignoresMouse, 1);

            // NSFloatingWindowLevel = 3，保证浮在其他应用窗口之上。
            var setLevel = MacNative.sel_registerName("setLevel:");
            MacNative.objc_msgSend_long(handle, setLevel, 3);
        }
        catch
        {
            // 拿不到 NSWindow 时退化为普通置顶窗口，动效仍可显示。
        }
    }

    /// <summary>坐标拾取浮层：置顶但不点击穿透（需要接收拖动/确认操作）。</summary>
    public static void ApplyPickerWindow(IntPtr handle)
    {
        if (!IsWindowObject(handle))
        {
            return;
        }
        try
        {
            var setLevel = MacNative.sel_registerName("setLevel:");
            MacNative.objc_msgSend_long(handle, setLevel, 3);
        }
        catch
        {
        }
    }

    /// <summary>
    /// 确认句柄确实是 NSWindow（或其子类）再发消息：
    /// 向非 NSWindow 对象发 setIgnoresMouseEvents: 会抛 Objective-C 异常直接崩溃进程。
    /// </summary>
    private static bool IsWindowObject(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            var cls = MacNative.object_getClass(handle);
            for (var depth = 0; depth < 8 && cls != IntPtr.Zero; depth++)
            {
                var name = Marshal.PtrToStringUTF8(MacNative.class_getName(cls));
                if (name == "NSWindow")
                {
                    return true;
                }
                cls = MacNative.class_getSuperclass(cls);
            }
        }
        catch
        {
        }
        return false;
    }

    public static void SetNativeCursorVisible(bool visible)
    {
        try
        {
            var display = MacNative.CGMainDisplayID();
            if (visible)
            {
                // Show 与 Hide 按调用次数成对计数，只在确实由本程序隐藏过时回调一次。
                if (_cursorHidden && MacNative.CGDisplayShowCursor(display) == 0)
                {
                    _cursorHidden = false;
                }
                return;
            }

            if (_cursorHidden)
            {
                return;
            }

            // CGDisplayHideCursor 返回 CGError（成功为 0），不是「剩余隐藏计数」。
            // 旧实现沿用 Windows 的 while (>= 0) 写法，而 CGError 恒为非负，主线程会死循环。
            if (MacNative.CGDisplayHideCursor(display) == 0)
            {
                _cursorHidden = true;
            }
        }
        catch
        {
        }
    }

    public static bool HasInputPermission
    {
        get
        {
            try
            {
                return MacNative.AXIsProcessTrusted();
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>记录当前前台应用（NSRunningApplication，已 retain）；人工输入继续后把内容送回该应用。</summary>
    public static IntPtr GetForegroundWindow()
    {
        try
        {
            var workspace = MacNative.objc_msgSend(
                MacNative.objc_getClass("NSWorkspace"),
                MacNative.sel_registerName("sharedWorkspace"));
            if (workspace == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }
            var app = MacNative.objc_msgSend(workspace, MacNative.sel_registerName("frontmostApplication"));
            if (app == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }
            return MacNative.objc_msgSend(app, MacNative.sel_registerName("retain"));
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>重新激活记录下来的前台应用（NSApplicationActivateIgnoringOtherApps），并释放引用。</summary>
    public static bool ActivateWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            MacNative.objc_msgSend_ulong(handle, MacNative.sel_registerName("activateWithOptions:"), 2);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                MacNative.objc_msgSend(handle, MacNative.sel_registerName("release"));
            }
            catch
            {
            }
        }
    }
}
