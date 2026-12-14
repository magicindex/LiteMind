namespace LiteMind.Client.Core;

/// <summary>键盘操作悬浮提示的视觉样式。</summary>
public enum KeyHintStyle
{
    /// <summary>LiteMind 主题胶囊：深色半透明底 + 橘黄描边，键符合并显示。</summary>
    Capsule,
}

/// <summary>键盘提示在屏幕上的位置。</summary>
public enum KeyHintPosition
{
    /// <summary>屏幕水平居中、垂直偏下（约 70% 高度处）。</summary>
    CenterBottom,

    /// <summary>屏幕正中。</summary>
    Center,

    /// <summary>跟随真实光标（显示在光标下方）。</summary>
    NearCursor,
}

public interface IInputBackend
{
    void MoveTo(int x, int y);
    (int X, int Y) GetCursorPosition();
    void Click(string button, int clicks);
    void Drag(IReadOnlyList<(int X, int Y)> points, int durationMs, string button);
    void KeyCombo(IReadOnlyList<string> keys);
    void SendText(string text);
    void SetClipboardText(string text);
    string? GetClipboardText();
}

public sealed record WindowInfo(
    IntPtr Handle,
    int Left,
    int Top,
    int Width,
    int Height,
    string Title,
    string ClassName,
    string Process);

/// <summary>
/// 屏幕找图结果。Score 为相似度分数（0 表示完全一致，越大越不像）；Scale 为命中的模板尺度；
/// Ambiguous 为 true 表示附近存在另一个几乎同样相似的目标（第二候选见 SecondX/Y/Score）。
/// </summary>
public sealed record MatchResult(
    int X,
    int Y,
    double Score,
    double Scale = 1.0,
    bool Ambiguous = false,
    int SecondX = 0,
    int SecondY = 0,
    double SecondScore = 0);

public interface IScreenMatcher
{
    MatchResult? Match(byte[] template, int templateWidth, int templateHeight, int centerX, int centerY, int radius);
}

public sealed record WindowQuery(string Title, string ClassName, string Process);

public interface IWindowLocator
{
    WindowInfo? Find(WindowQuery query);
}

public interface ICountdownOverlay
{
    /// <summary>在 (x,y) 处显示延时等待动效：固定半径圆环顺时针消除，delayMs 后完成。</summary>
    Task ShowAsync(int x, int y, int delayMs, CancellationToken ct);

    /// <summary>在 (x,y) 处播放一次鼠标点击动效（收缩圆），立即返回不阻塞调用方。</summary>
    Task ShowClickAsync(int x, int y, CancellationToken ct);

    /// <summary>开始拖动指示：在 (x,y) 显示常驻圆圈（鼠标按下出现），随后自动跟随真实光标。</summary>
    void BeginDragVisual(int x, int y);

    /// <summary>结束拖动指示：圆圈收缩消失（鼠标松开）。</summary>
    void EndDragVisual();

    /// <summary>
    /// 开始显示跟随光标的旋转箭头：隐藏真实系统光标，用自绘箭头按运动切线方向旋转。
    /// 鼠标中心点沿曲线运动（由调用方逐点 SetCursorPos 驱动），箭头始终指向当前运动方向。
    /// </summary>
    void BeginCursorArrow();

    /// <summary>结束旋转箭头：关闭自绘箭头并恢复真实系统光标（箭头恢复默认角度）。</summary>
    void EndCursorArrow();

    /// <summary>显示一次键盘操作悬浮提示文字（如 "Ctrl+C"），停留后自动消失，不阻塞调用方。</summary>
    void ShowKeyHint(string text, KeyHintStyle style = KeyHintStyle.Capsule, KeyHintPosition position = KeyHintPosition.CenterBottom, int durationMs = 900);
}
