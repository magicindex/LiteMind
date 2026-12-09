using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;

namespace LiteMind.Client.App;

/// <summary>客户端所有页面窗口统一使用的最新应用图标。</summary>
internal static class AppIcons
{
    private static WindowIcon? _window;

    public static WindowIcon Window =>
        _window ??= new WindowIcon(AssetLoader.Open(new Uri("avares://LiteMind.Client.App/Assets/litemind.png")));
}

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;

            // 开机自启时带 --tray，启动后直接留在托盘，不弹窗。
            if (desktop.Args?.Contains("--tray") == true)
            {
                window.Show();
                window.Hide();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}