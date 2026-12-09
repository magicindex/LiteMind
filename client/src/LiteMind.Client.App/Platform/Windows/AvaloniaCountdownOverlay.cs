using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform.Windows;

public sealed class AvaloniaCountdownOverlay : ICountdownOverlay
{
    /// <summary>某一节点的倒计时开始（在 UI 线程触发）。</summary>
    public event Action? CountdownStarted;

    /// <summary>某一节点的倒计时结束（正常完成或被取消，在 UI 线程触发）。</summary>
    public event Action? CountdownEnded;

    /// <summary>倒计时进度 0..1（已过时间比例），在 UI 线程每帧触发。</summary>
    public event Action<double>? CountdownProgress;

    public async Task ShowAsync(int x, int y, int delayMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            CountdownStarted?.Invoke();
            var window = new CountdownWindow(
                x, y, Math.Max(1, delayMs), ct, completion,
                p => CountdownProgress?.Invoke(p),
                () => CountdownEnded?.Invoke());
            window.Show();
        });
        await completion.Task;
    }

    public Task ShowClickAsync(int x, int y, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            if (ct.IsCancellationRequested)
            {
                completion.TrySetResult(false);
                return;
            }
            var window = new ClickEffectWindow(x, y, completion);
            window.Show();
        });
        // 不阻塞调用方：点击动效在后台播放，执行流程继续。
        return completion.Task;
    }

    private DragIndicatorWindow? _dragWindow;

    /// <summary>鼠标按下：出现常驻圆圈，随后自动跟随真实光标。</summary>
    public void BeginDragVisual(int x, int y)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _dragWindow?.Close();
            _dragWindow = new DragIndicatorWindow(x, y);
            _dragWindow.Show();
        });
    }

    /// <summary>鼠标松开：圆圈收缩消失。</summary>
    public void EndDragVisual()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_dragWindow is { } window)
            {
                window.BeginShrink();
                _dragWindow = null;
            }
        });
    }

    private CursorArrowWindow? _cursorArrow;

    /// <summary>开始旋转箭头：隐藏真实光标，自绘箭头跟随光标并按运动方向旋转。</summary>
    public void BeginCursorArrow()
    {
        Dispatcher.UIThread.Post(() =>
        {
            _cursorArrow?.Close();
            _cursorArrow = new CursorArrowWindow();
            _cursorArrow.Show();
        });
    }

    /// <summary>结束旋转箭头：关闭自绘箭头，恢复真实光标默认角度。</summary>
    public void EndCursorArrow()
    {
        Dispatcher.UIThread.Post(() =>
        {
            _cursorArrow?.Close();
            _cursorArrow = null;
        });
    }

    private readonly List<KeyHintWindow> _keyHints = new();

    /// <inheritdoc/>
    public void ShowKeyHint(string text, KeyHintStyle style = KeyHintStyle.Capsule,
        KeyHintPosition position = KeyHintPosition.CenterBottom, int durationMs = 900)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            var window = new KeyHintWindow(text.Trim(), style, position, Math.Max(200, durationMs));
            window.Closed += (_, _) => _keyHints.Remove(window);
            _keyHints.Add(window);
            window.Show();
        });
    }

    private sealed class CountdownWindow : Window
    {
        // 窗口边长（DIP）：环直径目标 <10mm（≈38 DIP），此处半径 15 → 直径 30 DIP≈7.9mm。
        private const int Size = 56;
        private readonly int _targetX;
        private readonly int _targetY;
        private readonly int _delayMs;
        private readonly CancellationToken _ct;
        private readonly TaskCompletionSource<bool> _completion;
        private readonly Action<double>? _onProgress;
        private readonly Action? _onEnd;
        private readonly RingControl _ring = new();
        private readonly DispatcherTimer _timer;
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

        public CountdownWindow(int x, int y, int delayMs, CancellationToken ct,
            TaskCompletionSource<bool> completion, Action<double>? onProgress, Action? onEnd)
        {
            _targetX = x;
            _targetY = y;
            _delayMs = delayMs;
            _ct = ct;
            _completion = completion;
            _onProgress = onProgress;
            _onEnd = onEnd;

            Width = Size;
            Height = Size;
            CanResize = false;
            CanMinimize = false;
            CanMaximize = false;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            SystemDecorations = SystemDecorations.None;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Content = _ring;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += OnTick;
            Opened += OnOpened;
            Closed += (_, _) =>
            {
                _onEnd?.Invoke();
                _completion.TrySetResult(true);
            };
        }

        private void OnOpened(object? sender, EventArgs e)
        {
            var screen = Screens.ScreenFromPoint(new PixelPoint(_targetX, _targetY));
            var scale = screen?.Scaling ?? 1.0;
            var pixelSize = (int)Math.Round(Size * scale);
            Position = new PixelPoint(_targetX - pixelSize / 2, _targetY - pixelSize / 2);

            var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle != IntPtr.Zero)
            {
                var style = Win32.GetWindowLongPtr(handle, Win32.GWL_EXSTYLE).ToInt64();
                style |= Win32.WS_EX_TRANSPARENT
                         | Win32.WS_EX_LAYERED
                         | Win32.WS_EX_TOOLWINDOW
                         | Win32.WS_EX_NOACTIVATE;
                Win32.SetWindowLongPtr(handle, Win32.GWL_EXSTYLE, new IntPtr(style));
                Win32.SetWindowPos(
                    handle,
                    Win32.HWND_TOPMOST,
                    0,
                    0,
                    0,
                    0,
                    Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
            }

            _timer.Start();
        }

        private void OnTick(object? sender, EventArgs e)
        {
            if (_ct.IsCancellationRequested)
            {
                Finish(false);
                return;
            }

            var progress = Math.Clamp(_stopwatch.Elapsed.TotalMilliseconds / _delayMs, 0, 1);
            _ring.Progress = progress;
            _ring.InvalidateVisual();
            _onProgress?.Invoke(progress);

            if (progress >= 1)
            {
                Finish(true);
            }
        }

        private void Finish(bool success)
        {
            _timer.Stop();
            if (success)
            {
                _completion.TrySetResult(true);
            }
            else
            {
                _completion.TrySetCanceled(_ct);
            }
            Close();
        }
    }

    private sealed class RingControl : Control
    {
        // 0..1：已过时间比例 = elapsed / delayMs。
        // 圆环半径固定，缺口从 12 点方向顺时针扩大（顺时针消除），与延时时间严格成正比。
        public double Progress { get; set; }

        public override void Render(DrawingContext context)
        {
            var size = Math.Min(Bounds.Width, Bounds.Height);
            if (size <= 0)
            {
                return;
            }

            var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
            var outerR = size / 2 - 13;                 // 固定半径 15（直径≈7.9mm，<10mm）
            var progress = Math.Clamp(Progress, 0, 1);
            var remaining = 1 - progress;               // 剩余：1 → 0

            // 1) 参考轨道：淡橘黄完整圆环，标示固定范围
            var trackPen = new Pen(new SolidColorBrush(Color.FromArgb(55, 255, 168, 0)), 2);
            context.DrawEllipse(null, trackPen, center, outerR, outerR);

            // 2) 消除动环：半径固定，缺口从 12 点方向顺时针扩大，同时淡出
            if (remaining > 0.002)
            {
                var alpha = (int)(255 * Math.Min(1, remaining * 1.25));

                // 外发光：两层更粗更淡的描边，保证在任意背景上都清晰
                var glow2 = new Pen(new SolidColorBrush(Color.FromArgb((byte)(alpha * 0.16), 255, 168, 0)), 6);
                var glow1 = new Pen(new SolidColorBrush(Color.FromArgb((byte)(alpha * 0.32), 255, 168, 0)), 3);
                var mainPen = new Pen(new SolidColorBrush(Color.FromArgb((byte)alpha, 255, 168, 0)), 2.5);

                if (remaining > 0.999)
                {
                    // 满环：直接画整圆，避免 2π 弧退化
                    context.DrawEllipse(null, glow2, center, outerR, outerR);
                    context.DrawEllipse(null, glow1, center, outerR, outerR);
                    context.DrawEllipse(null, mainPen, center, outerR, outerR);
                }
                else
                {
                    const double top = -Math.PI / 2;
                    var geom = RingGeometry.Arc(center, outerR, top + progress * 2 * Math.PI, remaining * 2 * Math.PI);
                    context.DrawGeometry(null, glow2, geom);
                    context.DrawGeometry(null, glow1, geom);
                    context.DrawGeometry(null, mainPen, geom);
                }
            }

            // 3) 鼠标中心光点
            context.DrawEllipse(new SolidColorBrush(Color.FromArgb(255, 255, 168, 0)), null, center, 3.5, 3.5);
            context.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), 1), center, 3.5, 3.5);
        }
    }

    /// <summary>鼠标点击动效窗：在点击位置播放一次收缩圆（半径从外圈缩到 0 并淡出）。</summary>
    private sealed class ClickEffectWindow : Window
    {
        // 窗口边长（DIP）：收缩圈最大半径 15 → 直径≈7.9mm（<10mm）。
        private const int Size = 56;
        private const int DurationMs = 420;
        private readonly int _x;
        private readonly int _y;
        private readonly ShrinkRing _ring = new();
        private readonly DispatcherTimer _timer;
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly TaskCompletionSource<bool> _completion;

        public ClickEffectWindow(int x, int y, TaskCompletionSource<bool> completion)
        {
            _x = x;
            _y = y;
            _completion = completion;

            Width = Size;
            Height = Size;
            CanResize = false;
            CanMinimize = false;
            CanMaximize = false;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            SystemDecorations = SystemDecorations.None;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Content = _ring;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += OnTick;
            Opened += OnOpened;
            Closed += (_, _) => _completion.TrySetResult(true);
        }

        private void OnOpened(object? sender, EventArgs e)
        {
            var screen = Screens.ScreenFromPoint(new PixelPoint(_x, _y));
            var scale = screen?.Scaling ?? 1.0;
            var pixelSize = (int)Math.Round(Size * scale);
            Position = new PixelPoint(_x - pixelSize / 2, _y - pixelSize / 2);

            var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle != IntPtr.Zero)
            {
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

            _timer.Start();
        }

        private void OnTick(object? sender, EventArgs e)
        {
            var progress = Math.Clamp(_stopwatch.Elapsed.TotalMilliseconds / DurationMs, 0, 1);
            _ring.Progress = progress;
            _ring.InvalidateVisual();
            if (progress >= 1)
            {
                _timer.Stop();
                Close();
            }
        }
    }

    /// <summary>拖动指示窗：鼠标按下时出现常驻圆圈，期间跟随真实光标，松开时收缩消失。</summary>
    private sealed class DragIndicatorWindow : Window
    {
        private const int Size = 56;
        private const int ShrinkMs = 360;
        private readonly ShrinkRing _ring = new();
        private readonly DispatcherTimer _followTimer;
        private readonly DispatcherTimer _shrinkTimer;
        private readonly Stopwatch _shrinkWatch = new();
        private int _pixelSize;
        private bool _opened;
        private bool _shrinkPending;

        public DragIndicatorWindow(int x, int y)
        {
            Width = Size;
            Height = Size;
            CanResize = false;
            CanMinimize = false;
            CanMaximize = false;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            SystemDecorations = SystemDecorations.None;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Content = _ring;
            _ring.Progress = 0; // 满圈显示

            _followTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _followTimer.Tick += OnFollowTick;
            _shrinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _shrinkTimer.Tick += OnShrinkTick;
            Opened += OnOpened;
        }

        private void OnOpened(object? sender, EventArgs e)
        {
            _opened = true;
            var (cx, cy) = GetCursorPos();
            var screen = Screens.ScreenFromPoint(new PixelPoint(cx, cy));
            var scale = screen?.Scaling ?? 1.0;
            _pixelSize = (int)Math.Round(Size * scale);
            CenterOn(cx, cy);
            ApplyClickThrough();

            if (_shrinkPending)
            {
                StartShrink();
            }
            else
            {
                _followTimer.Start();
            }
        }

        private void OnFollowTick(object? sender, EventArgs e)
        {
            var (x, y) = GetCursorPos();
            CenterOn(x, y);
        }

        public void BeginShrink()
        {
            if (!_opened)
            {
                _shrinkPending = true;
                return;
            }
            StartShrink();
        }

        private void StartShrink()
        {
            _followTimer.Stop();
            _shrinkWatch.Restart();
            _shrinkTimer.Start();
        }

        private void OnShrinkTick(object? sender, EventArgs e)
        {
            // 收缩过程中仍跟随光标，确保在光标处消失
            var (x, y) = GetCursorPos();
            CenterOn(x, y);
            var progress = Math.Clamp(_shrinkWatch.Elapsed.TotalMilliseconds / ShrinkMs, 0, 1);
            _ring.Progress = progress;
            _ring.InvalidateVisual();
            if (progress >= 1)
            {
                _shrinkTimer.Stop();
                Close();
            }
        }

        private static (int X, int Y) GetCursorPos()
            => Win32.GetCursorPos(out var p) ? (p.X, p.Y) : (0, 0);

        private void CenterOn(int x, int y)
            => Position = new PixelPoint(x - _pixelSize / 2, y - _pixelSize / 2);

        private void ApplyClickThrough()
        {
            var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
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
    }

    /// <summary>收缩圆：半径随进度从外圈缩到 0，同时淡出——鼠标点击效果。</summary>
    private sealed class ShrinkRing : Control
    {
        // 0..1：已过时间比例；剩余半径 = 外圈 × (1 - Progress)。
        public double Progress { get; set; }

        public override void Render(DrawingContext context)
        {
            var size = Math.Min(Bounds.Width, Bounds.Height);
            if (size <= 0)
            {
                return;
            }
            var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
            var outerR = size / 2 - 13;                 // 最大半径 15（直径≈7.9mm，<10mm）
            var remaining = 1 - Math.Clamp(Progress, 0, 1);
            if (remaining <= 0.002)
            {
                return;
            }
            var r = outerR * remaining;
            var alpha = (int)(255 * Math.Min(1, remaining * 1.5));

            var glow2 = new Pen(new SolidColorBrush(Color.FromArgb((byte)(alpha * 0.18), 255, 168, 0)), 6);
            var glow1 = new Pen(new SolidColorBrush(Color.FromArgb((byte)(alpha * 0.36), 255, 168, 0)), 3);
            var mainPen = new Pen(new SolidColorBrush(Color.FromArgb((byte)alpha, 255, 168, 0)), 2.5);
            context.DrawEllipse(null, glow2, center, r, r);
            context.DrawEllipse(null, glow1, center, r, r);
            context.DrawEllipse(null, mainPen, center, r, r);

            // 中心光点
            context.DrawEllipse(new SolidColorBrush(Color.FromArgb((byte)alpha, 255, 168, 0)), null, center, 3, 3);
        }
    }

    static AvaloniaCountdownOverlay()
    {
        // 兜底：进程退出时若真实光标仍被隐藏，强制恢复，避免异常退出后光标不可见。
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => RestoreRealCursor();
    }

    private static bool s_cursorHidden;

    /// <summary>隐藏真实系统光标（ShowCursor 计数 < 0 即隐藏）。幂等。</summary>
    private static void HideRealCursor()
    {
        if (s_cursorHidden)
        {
            return;
        }
        s_cursorHidden = true;
        while (Win32.ShowCursor(false) >= 0)
        {
        }
    }

    /// <summary>恢复真实系统光标到默认显示状态。幂等。</summary>
    private static void RestoreRealCursor()
    {
        if (!s_cursorHidden)
        {
            return;
        }
        s_cursorHidden = false;
        while (Win32.ShowCursor(true) < 0)
        {
        }
    }

    /// <summary>
    /// 旋转箭头窗：置顶、点击穿透、透明。以 16ms 轮询真实光标位置居中跟随，
    /// 并用相邻帧位移差分 + 方向低通滤波计算运动切线角度，驱动箭头旋转。
    /// 箭头尖端位于窗口中心，与真实光标热点对齐；鼠标中心轴因此走在曲线轴上。
    /// </summary>
    private sealed class CursorArrowWindow : Window
    {
        private const int Size = 32;
        private readonly ArrowControl _arrow = new();
        private readonly DispatcherTimer _timer;
        private int _lastX = -1;
        private int _lastY = -1;
        private double _smDx;
        private double _smDy;
        private int _pixelSize;

        public CursorArrowWindow()
        {
            Width = Size;
            Height = Size;
            CanResize = false;
            CanMinimize = false;
            CanMaximize = false;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            SystemDecorations = SystemDecorations.None;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Content = _arrow;
            _arrow.Opacity = 0; // 首帧尚无方向，先不可见，避免错误角度闪烁

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += OnTick;
            Opened += OnOpened;
            Closed += OnClosed;
        }

        private void OnOpened(object? sender, EventArgs e)
        {
            ApplyClickThrough();
            HideRealCursor();
            _timer.Start();
        }

        private void OnClosed(object? sender, EventArgs e)
        {
            _timer.Stop();
            RestoreRealCursor();
        }

        private void OnTick(object? sender, EventArgs e)
        {
            if (!Win32.GetCursorPos(out var p))
            {
                return;
            }

            // 按当前屏幕缩放居中，保证箭头尖端精确落在光标热点（物理像素）。
            var screen = Screens.ScreenFromPoint(new PixelPoint(p.X, p.Y));
            var scale = screen?.Scaling ?? 1.0;
            _pixelSize = (int)Math.Round(Size * scale);
            Position = new PixelPoint(p.X - _pixelSize / 2, p.Y - _pixelSize / 2);

            if (_lastX >= 0)
            {
                var dx = p.X - _lastX;
                var dy = p.Y - _lastY;
                var mag = Math.Sqrt(dx * dx + dy * dy);
                if (mag > 1.2)
                {
                    // 对方向向量做低通滤波，避免抖动时角度跳变；不直接对角度滤波以免 ±π 环绕问题。
                    _smDx = _smDx * 0.6 + dx * 0.4;
                    _smDy = _smDy * 0.6 + dy * 0.4;
                    var angle = Math.Atan2(_smDy, _smDx) * 180.0 / Math.PI;
                    _arrow.Angle = angle;
                    if (_arrow.Opacity < 1)
                    {
                        _arrow.Opacity = 1;
                    }
                    _arrow.InvalidateVisual();
                }
            }

            _lastX = p.X;
            _lastY = p.Y;
        }

        private void ApplyClickThrough()
        {
            var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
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
    }

    /// <summary>旋转箭头：尖端位于控件中心，默认指向 +x（右），按 Angle（度）绕中心旋转。</summary>
    private sealed class ArrowControl : Control
    {
        public double Angle { get; set; }

        public override void Render(DrawingContext context)
        {
            var cx = Bounds.Width / 2;
            var cy = Bounds.Height / 2;
            const double len = 13;  // 箭头长度（DIP）
            const double hw = 5;    // 箭头尾部半宽（DIP）

            using var _ = context.PushTransform(new RotateTransform(Angle, cx, cy).Value);

            var tip = new Point(cx, cy);
            var backTop = new Point(cx - len, cy - hw);
            var backBot = new Point(cx - len, cy + hw);

            var geom = new StreamGeometry();
            using (var g = geom.Open())
            {
                g.BeginFigure(tip, true);
                g.LineTo(backTop);
                g.LineTo(backBot);
                g.EndFigure(true);
            }

            var fill = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
            var stroke = new Pen(new SolidColorBrush(Color.FromArgb(230, 0, 0, 0)), 1.4);
            context.DrawGeometry(fill, stroke, geom);
        }
    }

    /// <summary>键盘操作悬浮提示窗口：透明、置顶、点击穿透，按样式自绘键符，停留后淡出关闭。</summary>
    private sealed class KeyHintWindow : Window
    {
        private readonly KeyHintStyle _style;
        private readonly KeyHintPosition _position;
        private readonly int _durationMs;
        private readonly KeyHintControl _control;
        private readonly DispatcherTimer _timer;
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly ScaleTransform _scale = new();
        private PixelPoint _lastCursor = new(int.MinValue, int.MinValue);
        private const int FadeInMs = 90;    // 闪入：快速出现
        private const int FadeOutMs = 150;  // 淡出：稍缓消失
        private const int CursorGapPx = 16; // 提示与光标之间的间距（像素），保证不遮挡光标

        public KeyHintWindow(string text, KeyHintStyle style, KeyHintPosition position, int durationMs)
        {
            _style = style;
            _position = position;
            _durationMs = durationMs;
            _control = new KeyHintControl(text, style);

            Width = _control.Width;
            Height = _control.Height;
            CanResize = false;
            CanMinimize = false;
            CanMaximize = false;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            SystemDecorations = SystemDecorations.None;
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Opacity = 0;
            Content = _control;
            _control.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
            _control.RenderTransform = _scale;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += OnTick;
            Opened += OnOpened;
        }

        private void OnOpened(object? sender, EventArgs e)
        {
            var screen = Screens.Primary ?? Screens.ScreenFromVisual(this);
            if (screen == null)
            {
                Close();
                return;
            }
            var scale = screen.Scaling;
            var bounds = screen.Bounds;
            var work = screen.WorkingArea;
            var pw = (int)Math.Round(Width * scale);
            var ph = (int)Math.Round(Height * scale);

            if (_position == KeyHintPosition.NearCursor)
            {
                Win32.GetCursorPos(out var pt);
                Position = ComputeNearCursorPosition(pt.X, pt.Y, pw, ph,
                    work.X, work.Y, work.X + work.Width, work.Y + work.Height);
            }
            else
            {
                int cx, cy;
                switch (_position)
                {
                    case KeyHintPosition.Center:
                        cx = bounds.X + bounds.Width / 2;
                        cy = bounds.Y + bounds.Height / 2;
                        break;
                    default:
                        cx = bounds.X + bounds.Width / 2;
                        cy = work.Y + (int)(work.Height * 0.72);
                        break;
                }
                Position = new PixelPoint(cx - pw / 2, cy - ph / 2);
            }

            var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle != IntPtr.Zero)
            {
                var ex = Win32.GetWindowLongPtr(handle, Win32.GWL_EXSTYLE).ToInt64();
                ex |= Win32.WS_EX_TRANSPARENT | Win32.WS_EX_LAYERED | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
                Win32.SetWindowLongPtr(handle, Win32.GWL_EXSTYLE, new IntPtr(ex));
                Win32.SetWindowPos(handle, Win32.HWND_TOPMOST, 0, 0, 0, 0,
                    Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
            }
            _timer.Start();
        }

        private void OnTick(object? sender, EventArgs e)
        {
            var elapsed = _stopwatch.Elapsed.TotalMilliseconds;

            // 跟随光标：每帧在光标周围选一个不遮挡光标、且尽量不越界的位置。
            if (_position == KeyHintPosition.NearCursor)
            {
                Win32.GetCursorPos(out var pt);
                if (pt.X != _lastCursor.X || pt.Y != _lastCursor.Y)
                {
                    _lastCursor = new PixelPoint(pt.X, pt.Y);
                    var screen = Screens.Primary;
                    if (screen != null)
                    {
                        var scale = screen.Scaling;
                        var pw = (int)Math.Round(Width * scale);
                        var ph = (int)Math.Round(Height * scale);
                        var work = screen.WorkingArea;
                        Position = ComputeNearCursorPosition(pt.X, pt.Y, pw, ph,
                            work.X, work.Y, work.X + work.Width, work.Y + work.Height);
                    }
                }
            }

            if (elapsed >= _durationMs)
            {
                _timer.Stop();
                Close();
                return;
            }

            double opacity, s;
            if (elapsed < FadeInMs)
            {
                var t = elapsed / FadeInMs;
                var ease = 1 - (1 - t) * (1 - t); // ease-out：闪入时从小放大到 1.0
                opacity = t;
                s = 0.72 + 0.28 * ease;
            }
            else if (elapsed > _durationMs - FadeOutMs)
            {
                var t = (elapsed - (_durationMs - FadeOutMs)) / FadeOutMs;
                opacity = 1 - t;
                s = 1 - 0.08 * t; // 淡出时轻微缩小
            }
            else
            {
                opacity = 1;
                s = 1;
            }
            Opacity = Math.Clamp(opacity, 0, 1);
            _scale.ScaleX = s;
            _scale.ScaleY = s;
        }

        /// <summary>在光标周围选一个尽量不越界、且不遮挡光标的位置（像素坐标）。</summary>
        private static PixelPoint ComputeNearCursorPosition(int cx, int cy, int pw, int ph,
            int minX, int minY, int maxX, int maxY)
        {
            // 候选方位：右 → 左 → 下 → 上 → 四个对角；每个都留出光标间距，从源头避免遮挡光标。
            var candidates = new (int X, int Y)[]
            {
                (cx + CursorGapPx,            cy - ph / 2),            // 右
                (cx - CursorGapPx - pw,       cy - ph / 2),            // 左
                (cx - pw / 2,                 cy + CursorGapPx),       // 下
                (cx - pw / 2,                 cy - CursorGapPx - ph),  // 上
                (cx + CursorGapPx,            cy - CursorGapPx - ph),  // 右上
                (cx - CursorGapPx - pw,       cy - CursorGapPx - ph),  // 左上
                (cx + CursorGapPx,            cy + CursorGapPx),       // 右下
                (cx - CursorGapPx - pw,       cy + CursorGapPx),       // 左下
            };

            int ClampX(int x) => Math.Max(minX, Math.Min(x, Math.Max(minX, maxX - pw)));
            int ClampY(int y) => Math.Max(minY, Math.Min(y, Math.Max(minY, maxY - ph)));

            bool Fits(int x, int y) => x >= minX && y >= minY && x + pw <= maxX && y + ph <= maxY;
            bool CoversCursor(int x, int y) => cx >= x && cx <= x + pw && cy >= y && cy <= y + ph;

            // 1) 优先返回：完全落在工作区内、且不遮挡光标的候选。
            foreach (var c in candidates)
            {
                var x = ClampX(c.X);
                var y = ClampY(c.Y);
                if (Fits(x, y) && !CoversCursor(x, y))
                {
                    return new PixelPoint(x, y);
                }
            }

            // 2) 降级：所有候选都越界时，选可见面积最大的；遮挡光标者大幅扣分。
            long bestScore = long.MinValue;
            (int X, int Y) best = (ClampX(candidates[0].X), ClampY(candidates[0].Y));
            foreach (var c in candidates)
            {
                var x = ClampX(c.X);
                var y = ClampY(c.Y);
                int vx = Math.Max(0, Math.Min(x + pw, maxX) - Math.Max(x, minX));
                int vy = Math.Max(0, Math.Min(y + ph, maxY) - Math.Max(y, minY));
                long visible = (long)vx * vy;
                if (CoversCursor(x, y))
                {
                    visible -= (long)pw * ph;
                }
                if (visible > bestScore)
                {
                    bestScore = visible;
                    best = (x, y);
                }
            }
            return new PixelPoint(best.X, best.Y);
        }
    }

    /// <summary>键盘提示自绘控件：胶囊样式，解析 "Ctrl+C" 为多段（+ 为分隔符）。</summary>
    private sealed class KeyHintControl : Control
    {
        private const double FontSize = 18;
        private const double PadX = 18;
        private const double PadY = 10;
        private const double Radius = 12;
        private const double Gap = 4;

        private readonly double _w;
        private readonly double _h;
        private readonly List<Segment> _segments = new();

        private sealed class Segment
        {
            public FormattedText Ft = null!;
            public double X;
        }

        public KeyHintControl(string text, KeyHintStyle _)
        {
            var keys = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
            var culture = CultureInfo.CurrentCulture;
            // 前景色在创建 FormattedText 时指定：Avalonia 11 的 DrawText 只取 FormattedText 自带颜色。
            var keyBrush = Brushes.White;
            var plusBrush = new SolidColorBrush(Color.FromArgb(255, 255, 168, 0));

            var keyFts = new List<FormattedText>();
            foreach (var k in keys)
            {
                keyFts.Add(new FormattedText(k, culture, FlowDirection.LeftToRight, typeface, FontSize, keyBrush));
            }
            var plusFt = new FormattedText("+", culture, FlowDirection.LeftToRight, typeface, FontSize, plusBrush);
            var plusW = plusFt.Width;

            var textH = keyFts.Count > 0 ? keyFts[0].Height : FontSize;
            double contentW = 0;
            for (int i = 0; i < keyFts.Count; i++)
            {
                contentW += keyFts[i].Width;
                if (i < keyFts.Count - 1)
                {
                    contentW += plusW + Gap * 2;
                }
            }
            _w = contentW + PadX * 2;
            _h = textH + PadY * 2;

            double x = PadX;
            for (int i = 0; i < keyFts.Count; i++)
            {
                _segments.Add(new Segment { Ft = keyFts[i], X = x });
                x += keyFts[i].Width;
                if (i < keyFts.Count - 1)
                {
                    _segments.Add(new Segment { Ft = plusFt, X = x + Gap });
                    x += plusW + Gap * 2;
                }
            }

            Width = _w;
            Height = _h;
        }

        protected override Size MeasureOverride(Size availableSize) => new Size(_w, _h);

        public override void Render(DrawingContext context)
        {
            var bg = new SolidColorBrush(Color.FromArgb(235, 30, 30, 30));
            var border = new Pen(new SolidColorBrush(Color.FromArgb(255, 255, 168, 0)), 1.5);
            context.DrawRectangle(bg, border, new RoundedRect(new Rect(0, 0, _w, _h), Radius));
            foreach (var seg in _segments)
            {
                var y = (_h - seg.Ft.Height) / 2;
                context.DrawText(seg.Ft, new Point(seg.X, y));
            }
        }
    }
}
