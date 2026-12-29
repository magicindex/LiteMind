using System;
using System.Collections.Generic;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform;

/// <summary>
/// 键鼠录制/全局热键服务。Windows 用低级钩子实现，macOS 用 CGEventTap 实现，
/// 对外暴露同一组能力，界面层只依赖本接口。
/// </summary>
public interface IInputService : IDisposable
{
    /// <summary>全局录制开关热键（Windows: F9）。</summary>
    event Action? ToggleRecordingRequested;

    /// <summary>Esc 请求停止录制。</summary>
    event Action? StopRecordingRequested;

    /// <summary>Esc 请求停止执行。</summary>
    event Action? StopRequested;

    event Action<string>? Log;
    event Action<string>? ActionReported;
    event Action<int>? StepCountChanged;

    /// <summary>全局步进热键（Windows: F10），订阅方需自行切回 UI 线程。</summary>
    event Action? StepRequested;

    event Action<int, int>? ClickPicked;
    event Action? ClickPickCancelled;

    /// <summary>是否有流程正在执行，供 Esc 快捷键判断是否拦截。</summary>
    bool ExecutionActive { get; set; }

    /// <summary>积木流程页打开期间置为 true：此时步进热键全局生效。</summary>
    bool StepHotkeyEnabled { get; set; }

    void Start();
    void StartRecording(bool insertHomeStep = false);
    void ClearRecording();
    List<StepDoc> StopRecording();
    void SetClickDelayMs(int delayMs);
    void AddTextStep(string text);

    /// <summary>执行自动化时锁定物理键鼠（仅放行程序注入的事件）。</summary>
    void SetMouseLock(bool enabled);

    /// <summary>锁定物理键盘（仅放行程序注入的按键），用于人工节点继续后接管键鼠。</summary>
    void SetKeyboardLock(bool enabled);

    /// <summary>当前是否处于物理键盘锁定状态。</summary>
    bool KeyboardLocked { get; }

    /// <summary>应用全局快捷键配置（录制启停、停止、步进、录制中插入人工卡片）。</summary>
    void SetShortcuts(ShortcutSettings shortcuts);

    /// <summary>录制中按下插入人工卡片的快捷键后触发：录制已暂停，界面弹窗等人工完成后恢复。</summary>
    event Action<HumanStepRequest>? HumanStepRecorded;

    /// <summary>录制中按下「插入文本」快捷键后触发：文本卡片已插入，界面弹窗录入后写回卡片内容。</summary>
    event Action<TextStepRequest>? TextStepRecorded;

    /// <summary>人工操作完成，恢复录制（人工操作的耗时不计入下一张卡片的延时）。</summary>
    void ResumeRecordingAfterHuman();

    /// <summary>移除一张刚插入的录制卡片（例如文本卡片在弹窗里被取消）。</summary>
    void RemoveRecordedStep(StepDoc step);

    void BeginClickPick();
    void CancelClickPick();
}

/// <summary>在窗口定位之外，额外支持按屏幕坐标反查窗口（录制点击时记录窗口相对位置用）。</summary>
public interface IWindowProbe : IWindowLocator
{
    WindowInfo? GetAtPoint(int x, int y);
}

/// <summary>执行期动效覆盖层：在 <see cref="ICountdownOverlay"/> 之外补充倒计时进度事件。</summary>
public interface IOverlay : ICountdownOverlay
{
    event Action? CountdownStarted;
    event Action? CountdownEnded;
    event Action<double>? CountdownProgress;
}

/// <summary>虚拟桌面范围（物理像素，原点为副屏可能为负的左上角）。</summary>
public readonly record struct VirtualScreen(int X, int Y, int Width, int Height);

/// <summary>
/// 平台服务入口。真正的实现在 Platform\Windows 或 Platform\Mac 下的 PlatformBackend，
/// 由 csproj 按目标平台只编译其中一份。
/// </summary>
public static class PlatformFactory
{
    private static readonly Lazy<IInputService> _inputService = new(PlatformBackend.CreateInputService);
    private static readonly Lazy<IWindowProbe> _windowProbe = new(PlatformBackend.CreateWindowLocator);

    public static IInputService InputService => _inputService.Value;

    public static IInputBackend Input => PlatformBackend.Input;

    public static IWindowProbe WindowLocator => _windowProbe.Value;

    public static IScreenMatcher CreateScreenMatcher() => PlatformBackend.CreateScreenMatcher();

    /// <summary>抓搜索区灰度图（供服务端兜底识别复用）。</summary>
    public static bool CaptureRegionGray(int x, int y, int w, int h, byte[] buffer)
        => PlatformBackend.CaptureRegionGray(x, y, w, h, buffer);

    public static IOverlay CreateOverlay() => PlatformBackend.CreateOverlay();

    public static (int X, int Y) GetCursorPosition() => PlatformBackend.GetCursorPosition();

    public static VirtualScreen GetVirtualScreen() => PlatformBackend.GetVirtualScreen();

    /// <summary>尝试获取单实例锁；返回 null 表示已有实例在运行。</summary>
    public static IDisposable? TryAcquireSingleInstance() => PlatformBackend.TryAcquireSingleInstance();

    /// <summary>把已在运行的客户端唤到前台。</summary>
    public static void ActivateExistingWindow() => PlatformBackend.ActivateExistingWindow();

    /// <summary>
    /// 把动效覆盖层窗口设为「置顶 + 点击穿透 + 不抢焦点」。
    /// handle 为 0 时忽略（平台句柄还没创建好）。
    /// </summary>
    public static void ApplyOverlayWindow(IntPtr handle) => PlatformBackend.ApplyOverlayWindow(handle);

    /// <summary>把坐标拾取浮层设为「置顶 + 工具窗口」，但仍需响应鼠标。</summary>
    public static void ApplyPickerWindow(IntPtr handle) => PlatformBackend.ApplyPickerWindow(handle);

    /// <summary>显示/隐藏系统真实光标（自绘箭头替代时用）。</summary>
    public static void SetNativeCursorVisible(bool visible) => PlatformBackend.SetNativeCursorVisible(visible);

    /// <summary>是否已获得辅助功能/屏幕录制权限（Windows 恒为 true）。</summary>
    public static bool HasInputPermission => PlatformBackend.HasInputPermission;

    /// <summary>记录当前前台窗口句柄：人工输入/人工选择继续后要把内容送回该窗口。</summary>
    public static IntPtr GetForegroundWindow() => PlatformBackend.GetForegroundWindow();

    /// <summary>把指定窗口重新激活到前台；返回是否成功。</summary>
    public static bool ActivateWindow(IntPtr handle) => PlatformBackend.ActivateWindow(handle);
}
