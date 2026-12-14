using System;
using System.Text;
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

    /// <summary>把已在运行的客户端窗口带到前台（最多等待约 3 秒，等它完成启动），并明确提示已有实例。</summary>
    public static void ActivateExistingWindow()
    {
        var self = Environment.ProcessId;
        for (var attempt = 0; attempt < 15; attempt++)
        {
            var handle = FindMainWindow(self);
            if (handle != IntPtr.Zero)
            {
                // 不只处理最小化：托盘隐藏窗口也要通过 ShowWindow 恢复。
                Win32.ShowWindow(handle, Win32.SW_RESTORE);
                Win32.SetForegroundWindow(handle);
                break;
            }
            Thread.Sleep(200);
        }
        Win32.MessageBox(
            IntPtr.Zero,
            "已有一个 LiteMind 实例正在运行，已尝试切换到该窗口。\n若仍未看到窗口，请检查系统托盘，或退出旧实例后重新启动。",
            "弱机智能 LiteMind",
            Win32.MB_OK | Win32.MB_ICONINFORMATION | Win32.MB_SETFOREGROUND);
    }

    /// <summary>按主窗口标题跨版本查找；不能按 EXE 文件名，否则每个版本号都会被当成不同程序。</summary>
    private static IntPtr FindMainWindow(int selfProcessId)
    {
        var result = IntPtr.Zero;
        Win32.EnumWindows((hWnd, _) =>
        {
            Win32.GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == selfProcessId || Win32.GetWindow(hWnd, Win32.GW_OWNER) != IntPtr.Zero)
            {
                return true;
            }
            var title = new StringBuilder(128);
            Win32.GetWindowText(hWnd, title, title.Capacity);
            if (!string.Equals(title.ToString(), "弱机智能 LiteMind", StringComparison.Ordinal))
            {
                return true;
            }
            result = hWnd;
            return false;
        }, IntPtr.Zero);
        return result;
    }
}
