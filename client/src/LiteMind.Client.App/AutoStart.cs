using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace LiteMind.Client.App;

/// <summary>
/// 开机自启。Windows 写注册表 Run 项；macOS 写 ~/Library/LaunchAgents 下的 LaunchAgent plist。
/// </summary>
internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LiteMind";
    private const string LaunchAgentLabel = "com.cyberzero.litemind";

    private static string LaunchAgentPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "LaunchAgents", LaunchAgentLabel + ".plist");

    public static bool IsEnabled()
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        if (OperatingSystem.IsMacOS())
        {
            return File.Exists(LaunchAgentPath);
        }
        return false;
    }

    public static void SetEnabled(bool enabled)
    {
        if (OperatingSystem.IsWindows())
        {
            SetEnabledWindows(enabled);
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            SetEnabledMac(enabled);
        }
    }

    private static void SetEnabledWindows(bool enabled)
    {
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

    private static void SetEnabledMac(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                if (File.Exists(LaunchAgentPath))
                {
                    File.Delete(LaunchAgentPath);
                }
                return;
            }

            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(LaunchAgentPath)!);
            var plist = $"""
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key>
    <string>{LaunchAgentLabel}</string>
    <key>ProgramArguments</key>
    <array>
        <string>{exe}</string>
        <string>--tray</string>
    </array>
    <key>RunAtLoad</key>
    <true/>
    <key>KeepAlive</key>
    <false/>
</dict>
</plist>
""";
            File.WriteAllText(LaunchAgentPath, plist);
        }
        catch
        {
            // 自启写入失败不阻断使用，用户仍可手动添加到「登录项」。
        }
    }
}
