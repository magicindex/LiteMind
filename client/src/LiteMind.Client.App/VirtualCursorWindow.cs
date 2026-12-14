using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using LiteMind.Client.App.Platform;

namespace LiteMind.Client.App;

/// <summary>
/// 坐标修正浮层。单点模式：在采集点显示虚拟鼠标，拖动调整位置，Enter/双击确认、Esc 取消。
/// 拖动模式（drag 节点）：在起点按下左键 → 移动到终点松开，一次手势记录起点与终点，Esc 取消。
/// </summary>
public sealed class VirtualCursorWindow : Window
{
    private readonly int _originX;
    private readonly int _originY;
    private readonly double _scale;
    private readonly double _maxX;
    private readonly double _maxY;
    private readonly bool _dragMode;
    private readonly PickerSurface _surface;
    private readonly Point _initialPoint;
    private Point _point;
    private Point _start;
    private bool _hasStart;
    private bool _dragging;
    private bool _finished;

    public event Action<int, int>? Confirmed;
    public event Action<int, int, int, int>? DragConfirmed;
    public event Action? Cancelled;

    public VirtualCursorWindow(int pixelX, int pixelY, bool dragMode = false)
    {
        _dragMode = dragMode;
        var virtualScreen = PlatformFactory.GetVirtualScreen();
        _originX = virtualScreen.X;
        _originY = virtualScreen.Y;
        var width = virtualScreen.Width;
        var height = virtualScreen.Height;
        _scale = Math.Max(1, Screens.Primary?.Scaling ?? 1);
        if (width <= 0)
        {
            width = 1920;
        }
        if (height <= 0)
        {
            height = 1080;
        }

        _maxX = width / _scale;
        _maxY = height / _scale;
        _point = new Point(
            Math.Clamp((pixelX - _originX) / _scale, 0, _maxX),
            Math.Clamp((pixelY - _originY) / _scale, 0, _maxY));
        _initialPoint = _point;

        Width = _maxX;
        Height = _maxY;
        Position = new PixelPoint(_originX, _originY);
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        ShowInTaskbar = false;
        Topmost = true;
        SystemDecorations = SystemDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };

        _surface = new PickerSurface(this);
        Content = _surface;
        _surface.PointerPressed += OnPointerPressed;
        _surface.PointerMoved += OnPointerMoved;
        _surface.PointerReleased += OnPointerReleased;
        // 捕获丢失（Alt+Tab、系统弹窗抢焦点）时必须有明确结局：
        // 否则 Confirmed / Cancelled 都不会触发，调用方 await 的 Task 永远不完成，
        // 流程窗会一直停在最小化 + 全屏遮罩状态。
        _surface.PointerCaptureLost += (_, _) =>
        {
            if (_dragging)
            {
                _dragging = false;
                Finish(false);
            }
        };
        Deactivated += (_, _) =>
        {
            if (_dragging)
            {
                _dragging = false;
                Finish(false);
            }
        };
        _surface.KeyDown += OnKeyDown;
        KeyDown += OnKeyDown;
        Opened += OnOpened;
        Closed += OnClosed;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        PlatformFactory.ApplyPickerWindow(handle);
        Activate();
        _surface.Focus();
        InvalidateVisual();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_finished)
        {
            return;
        }
        _finished = true;
        Cancelled?.Invoke();
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        _surface.Focus();
        if (_dragMode)
        {
            // 拖动模式：按下即记录起点，随后移动预览、松开确认。
            _start = ClampPoint(e.GetPosition(_surface));
            _point = _start;
            _hasStart = true;
            _dragging = true;
            e.Pointer.Capture(_surface);
            _surface.InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (e.ClickCount >= 2)
        {
            Finish(true);
            return;
        }
        _dragging = true;
        e.Pointer.Capture(_surface);
        MoveTo(e.GetPosition(_surface));
        e.Handled = true;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragMode)
        {
            // 未按下时跟随鼠标显示准星；按下后作为终点预览。
            MoveTo(e.GetPosition(_surface));
            return;
        }
        if (_dragging)
        {
            MoveTo(e.GetPosition(_surface));
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }
        // 只认左键松开：左键按下后右键松开不应被当成确认，避免误提交坐标。
        if (e.InitialPressMouseButton != MouseButton.Left)
        {
            return;
        }
        _dragging = false;
        e.Pointer.Capture(null);
        if (_dragMode)
        {
            _point = ClampPoint(e.GetPosition(_surface));
            e.Handled = true;
            FinishDrag();
            return;
        }
        e.Handled = true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Finish(false);
            e.Handled = true;
            return;
        }
        if (!_dragMode && e.Key == Key.Enter)
        {
            Finish(true);
            e.Handled = true;
        }
    }

    private static Point Clamp(Point point, double maxX, double maxY) => new(
        Math.Clamp(point.X, 0, maxX),
        Math.Clamp(point.Y, 0, maxY));

    private Point ClampPoint(Point point) => Clamp(point, _maxX, _maxY);

    private void MoveTo(Point point)
    {
        _point = ClampPoint(point);
        _surface.InvalidateVisual();
    }

    private (int X, int Y) ToAbsolute(Point point) => (
        (int)Math.Round(_originX + point.X * _scale),
        (int)Math.Round(_originY + point.Y * _scale));

    private void Finish(bool confirm)
    {
        if (_finished)
        {
            return;
        }
        _finished = true;
        var (x, y) = ToAbsolute(_point);
        Close();
        if (confirm)
        {
            Confirmed?.Invoke(x, y);
        }
        else
        {
            Cancelled?.Invoke();
        }
    }

    private void FinishDrag()
    {
        if (_finished || !_hasStart)
        {
            return;
        }
        _finished = true;
        var (sx, sy) = ToAbsolute(_start);
        var (ex, ey) = ToAbsolute(_point);
        Close();
        DragConfirmed?.Invoke(sx, sy, ex, ey);
    }

    /// <summary>绘制半透明遮罩、虚拟鼠标、坐标气泡与操作提示。</summary>
    internal void DrawSurface(DrawingContext context)
    {
        var bounds = new Rect(0, 0, Width, Height);
        context.FillRectangle(new SolidColorBrush(Color.FromArgb(16, 0, 0, 0)), bounds);

        if (_dragMode)
        {
            DrawDragSurface(context);
            DrawHint(context);
            return;
        }

        var tip = _point;

        // 虚拟鼠标箭头（热点对准坐标点）
        var geometry = new StreamGeometry();
        using (var geo = geometry.Open())
        {
            geo.BeginFigure(tip, true);
            geo.LineTo(new Point(tip.X, tip.Y + 21));
            geo.LineTo(new Point(tip.X + 5.2, tip.Y + 16.2));
            geo.LineTo(new Point(tip.X + 8.8, tip.Y + 23.6));
            geo.LineTo(new Point(tip.X + 11.8, tip.Y + 22.3));
            geo.LineTo(new Point(tip.X + 8.3, tip.Y + 15.1));
            geo.LineTo(new Point(tip.X + 14.2, tip.Y + 14.9));
            geo.EndFigure(true);
        }
        var outline = new Pen(new SolidColorBrush(Color.Parse("#1F2937")), 1.4)
        {
            LineJoin = PenLineJoin.Round
        };
        context.DrawGeometry(Brushes.White, outline, geometry);

        // 热点圆环
        context.DrawEllipse(
            null,
            new Pen(new SolidColorBrush(Color.FromArgb(220, 234, 88, 12)), 1.6),
            tip,
            4.5,
            4.5);

        var (x, y) = ToAbsolute(tip);
        DrawBubble(context, $"{x}, {y}", tip);
        DrawHint(context);
    }

    /// <summary>拖动模式绘制：原起点参考、跟随准星、起点圆点、连线箭头与两端坐标气泡。</summary>
    private void DrawDragSurface(DrawingContext context)
    {
        var accent = new SolidColorBrush(Color.Parse("#EA580C"));
        var accentPen = new Pen(accent, 2);

        if (!_hasStart)
        {
            // 原起点参考圈，便于在旧位置附近重新按下。
            var oldPen = new Pen(new SolidColorBrush(Color.FromArgb(170, 100, 116, 139)), 1.6);
            context.DrawEllipse(null, oldPen, _initialPoint, 7, 7);

            // 跟随鼠标的十字准星。
            var cross = new Pen(new SolidColorBrush(Color.FromArgb(230, 234, 88, 12)), 1.6);
            context.DrawLine(cross, new Point(_point.X - 9, _point.Y), new Point(_point.X + 9, _point.Y));
            context.DrawLine(cross, new Point(_point.X, _point.Y - 9), new Point(_point.X, _point.Y + 9));
            var (cx, cy) = ToAbsolute(_point);
            DrawBubble(context, $"{cx}, {cy} · 在此按下作为起点", _point);
            return;
        }

        // 起点圆点。
        context.DrawEllipse(accent, new Pen(Brushes.White, 1.4), _start, 5, 5);

        // 起点 → 当前点连线与箭头。
        context.DrawLine(accentPen, _start, _point);
        var dx = _point.X - _start.X;
        var dy = _point.Y - _start.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len > 12)
        {
            var ux = dx / len;
            var uy = dy / len;
            const double arrow = 13;
            var left = new Point(_point.X - ux * arrow - uy * 5.5, _point.Y - uy * arrow + ux * 5.5);
            var right = new Point(_point.X - ux * arrow + uy * 5.5, _point.Y - uy * arrow - ux * 5.5);
            context.DrawLine(accentPen, left, _point);
            context.DrawLine(accentPen, right, _point);
        }

        // 终点圆环。
        context.DrawEllipse(null, accentPen, _point, 5.5, 5.5);

        var (sx, sy) = ToAbsolute(_start);
        var (ex, ey) = ToAbsolute(_point);
        DrawBubble(context, $"起点 {sx}, {sy}", _start);
        DrawBubble(context, $"终点 {ex}, {ey} · 位移 ({ex - sx}, {ey - sy})", _point);
    }

    private void DrawBubble(DrawingContext context, string text, Point tip)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI", FontStyle.Normal, FontWeight.SemiBold),
            12.5,
            Brushes.White);

        var width = formatted.Width + 16;
        var height = 24;
        var x = tip.X + 16;
        var y = tip.Y + 18;
        if (x + width > Width - 8)
        {
            x = tip.X - width - 8;
        }
        if (y + height > Height - 8)
        {
            y = tip.Y - height - 8;
        }
        x = Math.Max(8, x);
        y = Math.Max(8, y);

        var rect = new Rect(x, y, width, height);
        context.DrawRectangle(
            new SolidColorBrush(Color.FromArgb(235, 234, 88, 12)),
            null,
            rect,
            6,
            6);
        context.DrawText(formatted, new Point(x + 8, y + (height - formatted.Height) / 2));
    }

    private void DrawHint(DrawingContext context)
    {
        var text = new FormattedText(
            _dragMode
                ? "在起点按住左键 → 移动到终点后松开，自动记录起点与位移 · Esc 取消"
                : "拖动虚拟鼠标调整坐标 · Enter 或双击确认 · Esc 取消",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI", FontStyle.Normal, FontWeight.Normal),
            13,
            Brushes.White);

        var width = text.Width + 28;
        var height = 32;
        var rect = new Rect((Width - width) / 2, 26, width, height);
        context.DrawRectangle(
            new SolidColorBrush(Color.FromArgb(220, 17, 28, 22)),
            null,
            rect,
            16,
            16);
        context.DrawText(text, new Point(rect.X + 14, rect.Y + (height - text.Height) / 2));
    }

    private sealed class PickerSurface : Control
    {
        private readonly VirtualCursorWindow _owner;

        public PickerSurface(VirtualCursorWindow owner)
        {
            _owner = owner;
            Focusable = true;
            Cursor = new Cursor(StandardCursorType.Cross);
        }

        public override void Render(DrawingContext context) => _owner.DrawSurface(context);
    }
}
