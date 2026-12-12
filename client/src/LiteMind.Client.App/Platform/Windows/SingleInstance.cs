using System;
using System.Diagnostics;
using System.Threading;

namespace LiteMind.Client.App.Platform.Windows;

/// <summary>
/// 单实例控制：同一台机器只允许运行一个客户端。第二次启动时把已有窗口唤到前台后退出，
/// 避免多个实例同时抢键盘钩子、同时执行流程。
/// </summary>
internal static class SingleInstance
{
    private const string MutexName = @"Local\LiteMind.Client.SingleInstance";

    /// <summary>
    /// 尝试获取单实例锁。返回非 null 表示本进程是唯一实例，退出时需释放（程序结束会自动释放）。
    /// 返回 null 表示已有实例在运行，调用方应直接退出。
    /// </summary>
    public static Mutex? TryAcquire()
    {
        var mutex = new Mutex(true, MutexName, out var created);
        if (created)
        {
            return mutex;
        }
        mutex.Dispose();
        return null;
    }

    /// <summary>把已在运行的客户端窗口带到前台（最多等待约 3 秒，等它完成启动）。</summary>
    public static void ActivateExistingWindow()
    {
        var processName = Process.GetCurrentProcess().ProcessName;
        var self = Environment.ProcessId;
        for (var attempt = 0; attempt < 15; attempt++)
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                if (process.Id == self)
                {
                    continue;
                }
                var handle = FindMainWindow((uint)process.Id);
                if (handle != IntPtr.Zero)
                {
                    if (Win32.IsIconic(handle))
                    {
                        Win32.ShowWindow(handle, Win32.SW_RESTORE);
                    }
                    Win32.SetForegroundWindow(handle);
                    return;
                }
            }
            Thread.Sleep(200);
        }
    }

    private static IntPtr FindMainWindow(uint processId)
    {
        var result = IntPtr.Zero;
        Win32.EnumWindows((hWnd, _) =>
        {
            Win32.GetWindowThreadProcessId(hWnd, out var pid);
            if (pid != processId || !Win32.IsWindowVisible(hWnd) || Win32.GetWindow(hWnd, Win32.GW_OWNER) != IntPtr.Zero)
            {
                return true;
            }
            result = hWnd;
            return false;
        }, IntPtr.Zero);
        return result;
    }
}
