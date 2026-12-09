using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace LiteMind.Client.App;

/// <summary>
/// 自动化执行时 mini 胶囊的“鎏金”边界：沿胶囊轮廓持续旋转流动的金色光带。
/// 仅在 <see cref="IsActive"/> 为 true 时驱动动画并绘制；非激活时不绘制、不占用渲染时间。
/// </summary>
public sealed class RotatingGoldBorder : Control
{
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<RotatingGoldBorder, bool>(nameof(IsActive));

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private double _phase;           // 0..1：光带沿周长的位置
    private double _perimeter = 700; // 最近一次绘制的周长，用于换算速度

    public RotatingGoldBorder()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) =>
        {
            if (!IsActive)
            {
                return;
            }
            var seconds = _sw.Elapsed.TotalSeconds;
            _sw.Restart();
            // 时间驱动，与帧率无关：170 px/s 沿边界流动
            _phase = (_phase + seconds * 170.0 / Math.Max(1.0, _perimeter)) % 1.0;
            InvalidateVisual();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsActiveProperty)
        {
            if (IsActive)
            {
                _sw.Restart();
                _timer.Start();
            }
            else
            {
                _timer.Stop();
            }
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        if (!IsActive)
        {
            return;
        }
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 2 || h <= 2)
        {
            return;
        }

        // 与胶囊一致：短边的一半作为圆角半径，两端呈半圆（capsule）。
        var r = Math.Min(w, h) / 2.0;
        var rect = new Rect(1, 1, w - 2, h - 2);
        var geometry = new RectangleGeometry { Rect = rect, RadiusX = r, RadiusY = r };

        // 圆角矩形周长近似：2(w+h) - 8r + 2πr
        _perimeter = 2 * (w + h) - 8 * r + 2 * Math.PI * r;

        // 1) 基底金环：整条柔和金色描边，构成稳定的“鎏金”底色
        var basePen = new Pen(new SolidColorBrush(Color.FromArgb(210, 201, 162, 39)), 2.0);
        context.DrawGeometry(null, basePen, geometry);

        // 2) 流动光带：一段明亮金色“彗星”沿边界旋转，外层柔光 + 内层亮芯
        const double cometLen = 72.0;
        var gap = Math.Max(24.0, _perimeter - cometLen);
        var dash = new DashStyle(new double[] { cometLen, gap }, -_phase * _perimeter);

        var glow = new Pen(new SolidColorBrush(Color.FromArgb(75, 255, 215, 0)), 7.0, dash);
        var core = new Pen(new SolidColorBrush(Color.FromArgb(255, 255, 244, 178)), 2.6, dash);
        context.DrawGeometry(null, glow, geometry);
        context.DrawGeometry(null, core, geometry);
    }
}
