using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using LiteMind.Client.App.Platform.Windows;

namespace LiteMind.Client.App;

/// <summary>坐标修正浮层：在采集点显示虚拟鼠标，拖动调整位置，Enter/双击确认、Esc 取消。</summary>
public sealed class VirtualCursorWindow : Window
{
    private readonly int _originX;
    private readonly int _originY;
    private readonly double _scale;
    private readonly double _maxX;
    private readonly double _maxY;
    private readonly PickerSurface _surface;
    private Point _point;
    private bool _dragging;
    private bool _finished;

    public event Action<int, int>? Confirmed;
    public event Action? Cancelled;

    public VirtualCursorWindow(int pixelX, int pixelY)
    {
        _originX = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        _originY = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        var width = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
        var height = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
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
        _surface.KeyDown += OnKeyDown;
        KeyDown += OnKeyDown;
        Opened += OnOpened;
        Closed += OnClosed;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle != IntPtr.Zero)
        {
            var style = Win32.GetWindowLongPtr(handle, Win32.GWL_EXSTYLE).ToInt64();
            style |= Win32.WS_EX_TOOLWINDOW;
            Win32.SetWindowLongPtr(handle, Win32.GWL_EXSTYLE, new IntPtr(style));
            Win32.SetWindowPos(handle, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }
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
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Finish(true);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Finish(false);
            e.Handled = true;
        }
    }

    private void MoveTo(Point point)
    {
        _point = new Point(
            Math.Clamp(point.X, 0, _maxX),
            Math.Clamp(point.Y, 0, _maxY));
        _surface.InvalidateVisual();
    }

    private void Finish(bool confirm)
    {
        if (_finished)
        {
            return;
        }
        _finished = true;
        var x = (int)Math.Round(_originX + _point.X * _scale);
        var y = (int)Math.Round(_originY + _point.Y * _scale);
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

    private int AbsoluteX() => (int)Math.Round(_originX + _point.X * _scale);

    private int AbsoluteY() => (int)Math.Round(_originY + _point.Y * _scale);

    /// <summary>绘制半透明遮罩、虚拟鼠标、坐标气泡与操作提示。</summary>
    internal void DrawSurface(DrawingContext context)
    {
        var bounds = new Rect(0, 0, Width, Height);
        context.FillRectangle(new SolidColorBrush(Color.FromArgb(16, 0, 0, 0)), bounds);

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

        DrawCoordinateBubble(context, tip);
        DrawHint(context);
    }

    private void DrawCoordinateBubble(DrawingContext context, Point tip)
    {
        var text = new FormattedText(
            $"{AbsoluteX()}, {AbsoluteY()}",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI", FontStyle.Normal, FontWeight.SemiBold),
            12.5,
            Brushes.White);

        var width = text.Width + 16;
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
        context.DrawText(text, new Point(x + 8, y + (height - text.Height) / 2));
    }

    private void DrawHint(DrawingContext context)
    {
        var text = new FormattedText(
            "拖动虚拟鼠标调整坐标 · Enter 或双击确认 · Esc 取消",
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
