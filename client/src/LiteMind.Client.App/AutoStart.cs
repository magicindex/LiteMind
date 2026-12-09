using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace LiteMind.Client.App;

/// <summary>Windows 开机自启（注册表 Run 项），以后台方式启动。</summary>
internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LiteMind";

    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string value && value.Length > 0;
    }

    public static void SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (key == null)
        {
            return;
        }
        if (!enabled)
        {
            key.DeleteValue(ValueName, false);
            return;
        }
        var exe = Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrEmpty(exe))
        {
            return;
        }
        key.SetValue(ValueName, $"\"{exe}\" --tray");
    }
}
