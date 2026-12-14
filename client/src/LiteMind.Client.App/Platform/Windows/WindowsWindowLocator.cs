using System.Diagnostics;
using System.Text;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform.Windows;

public sealed class WindowsWindowLocator : IWindowProbe
{
    private static readonly Dictionary<uint, (string Name, long Tick)> ProcessNameCache = new();
    public WindowInfo? Find(WindowQuery query)
    {
        if (string.IsNullOrWhiteSpace(query.Title)
            && string.IsNullOrWhiteSpace(query.ClassName)
            && string.IsNullOrWhiteSpace(query.Process))
        {
            return null;
        }

        WindowInfo? best = null;
        var ownPid = (uint)Environment.ProcessId;
        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd))
            {
                return true;
            }
            var info = GetInfo(hwnd);
            if (info == null || info.Width <= 0 || info.Height <= 0)
            {
                return true;
            }
            Win32.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == ownPid)
            {
                return true;
            }
            if (!Matches(query, info))
            {
                return true;
            }
            best = info;
            return false;
        }, IntPtr.Zero);

        return best;
    }

    public WindowInfo? GetAtPoint(int x, int y) => GetWindowAtPoint(x, y);

    public static WindowInfo? GetWindowAtPoint(int x, int y)
    {
        var hwnd = Win32.WindowFromPoint(new Win32.POINT(x, y));
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }
        var root = Win32.GetAncestor(hwnd, Win32.GA_ROOT);
        return GetInfo(root != IntPtr.Zero ? root : hwnd);
    }

    public static WindowInfo? GetInfo(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Win32.GetWindowRect(hwnd, out var rect))
        {
            return null;
        }
        var title = new StringBuilder(512);
        Win32.GetWindowText(hwnd, title, title.Capacity);
        var className = new StringBuilder(256);
        Win32.GetClassName(hwnd, className, className.Capacity);
        Win32.GetWindowThreadProcessId(hwnd, out var pid);

        var process = ProcessNameOf(pid);

        return new WindowInfo(
            hwnd,
            rect.Left,
            rect.Top,
            rect.Right - rect.Left,
            rect.Bottom - rect.Top,
            title.ToString(),
            className.ToString(),
            process);
    }

    /// <summary>
    /// pid → 进程名缓存（60 秒过期）：GetProcessById 每次要几毫秒，而窗口枚举 / 录制时的鼠标钩子
    /// 会反复查询同一个 pid；缓存后钩子回调与执行期窗口探测都明显更快。
    /// </summary>
    private static string ProcessNameOf(uint pid)
    {
        if (pid == 0)
        {
            return "";
        }
        var now = Environment.TickCount64;
        lock (ProcessNameCache)
        {
            if (ProcessNameCache.TryGetValue(pid, out var cached) && now - cached.Tick < 60_000)
            {
                return cached.Name;
            }
        }
        var name = "";
        try
        {
            name = Process.GetProcessById((int)pid).ProcessName;
        }
        catch
        {
            // 进程可能已退出，忽略。
        }
        lock (ProcessNameCache)
        {
            if (ProcessNameCache.Count > 512)
            {
                // 长跑客户端防止缓存无限增长。
                ProcessNameCache.Clear();
            }
            ProcessNameCache[pid] = (name, now);
        }
        return name;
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
}
