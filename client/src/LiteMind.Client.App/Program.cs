using Avalonia;
using LiteMind.Client.App.Platform.Windows;
using System;

namespace LiteMind.Client.App;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // 单实例：已有客户端在运行时，把它的窗口唤到前台并直接退出，不启动第二个实例。
        var mutex = SingleInstance.TryAcquire();
        if (mutex == null)
        {
            SingleInstance.ActivateExistingWindow();
            return;
        }
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
