using System;
using LiteMind.Client.App.Platform.Windows;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform;

/// <summary>Windows 平台服务装配：把 Win32 实现接到共享抽象上。</summary>
internal static class PlatformBackend
{
    private static readonly Lazy<IInputBackend> _input = new(() => new WindowsInputBackend());

    public static IInputBackend Input => _input.Value;

    public static IInputService CreateInputService() => new WindowsInputService();

    public static IWindowProbe CreateWindowLocator() => new WindowsWindowLocator();

    public static IScreenMatcher CreateScreenMatcher() => new ScreenMatcher(ScreenCapture.CaptureGray);

    /// <summary>抓搜索区灰度图：供服务端兜底识别复用同一抓屏来源。</summary>
    public static bool CaptureRegionGray(int x, int y, int w, int h, byte[] buffer)
        => ScreenCapture.CaptureGray(x, y, w, h, buffer);

    public static IOverlay CreateOverlay() => new AvaloniaCountdownOverlay();

    public static (int X, int Y) GetCursorPosition()
        => Win32.GetCursorPos(out var point) ? (point.X, point.Y) : (0, 0);

    public static VirtualScreen GetVirtualScreen() => new(
        Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN),
        Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN),
        Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN),
        Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

    public static IDisposable? TryAcquireSingleInstance() => SingleInstance.TryAcquire();

    public static void ActivateExistingWindow() => SingleInstance.ActivateExistingWindow();

    public static void ApplyOverlayWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return;
        }
        var style = Win32.GetWindowLongPtr(handle, Win32.GWL_EXSTYLE).ToInt64();
        style |= Win32.WS_EX_TRANSPARENT
                 | Win32.WS_EX_LAYERED
                 | Win32.WS_EX_TOOLWINDOW
                 | Win32.WS_EX_NOACTIVATE;
        Win32.SetWindowLongPtr(handle, Win32.GWL_EXSTYLE, new IntPtr(style));
        Win32.SetWindowPos(
            handle,
            Win32.HWND_TOPMOST,
            0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    public static void ApplyPickerWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return;
        }
        var style = Win32.GetWindowLongPtr(handle, Win32.GWL_EXSTYLE).ToInt64();
        style |= Win32.WS_EX_TOOLWINDOW;
        Win32.SetWindowLongPtr(handle, Win32.GWL_EXSTYLE, new IntPtr(style));
        // 只改窗口层级，不动位置和尺寸：拾取窗已按虚拟屏原点定位，
        // 漏掉 SWP_NOMOVE 会被强制挪到物理 (0,0)，副屏在主屏左侧/上方时整块坐标错位。
        Win32.SetWindowPos(
            handle,
            Win32.HWND_TOPMOST,
            0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    /// <summary>ShowCursor 是计数器语义：一直调到目标状态为止。</summary>
    public static void SetNativeCursorVisible(bool visible)
    {
        if (visible)
        {
            while (Win32.ShowCursor(true) < 0)
            {
            }
        }
        else
        {
            while (Win32.ShowCursor(false) >= 0)
            {
            }
        }
    }

    public static bool HasInputPermission => true;

    public static IntPtr GetForegroundWindow() => Win32.GetForegroundWindow();

    /// <summary>把目标窗口重新激活到前台（最小化时先还原）。</summary>
    public static bool ActivateWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return false;
        }
        if (Win32.IsIconic(handle))
        {
            Win32.ShowWindow(handle, Win32.SW_RESTORE);
        }
        return Win32.SetForegroundWindow(handle);
    }
}
