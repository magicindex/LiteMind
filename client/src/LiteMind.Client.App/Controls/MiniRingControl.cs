using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LiteMind.Client.App;

/// <summary>
/// mini 模式下的小尺寸倒数动环：Progress 为 0..1（已过时间比例），
/// 圆环半径固定，缺口从 12 点方向顺时针扩大（顺时针消除），与光标处动环同步。
/// </summary>
public sealed class MiniRingControl : Control
{
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<MiniRingControl, double>(nameof(Progress));

    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    /// <summary>是否绘制中心小圆点；圈内要显示卡片序号时关闭，避免与数字重叠。</summary>
    public static readonly StyledProperty<bool> ShowCenterDotProperty =
        AvaloniaProperty.Register<MiniRingControl, bool>(nameof(ShowCenterDot), true);

    public bool ShowCenterDot
    {
        get => GetValue(ShowCenterDotProperty);
        set => SetValue(ShowCenterDotProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ProgressProperty || change.Property == ShowCenterDotProperty)
        {
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0)
        {
            return;
        }
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var outerR = size / 2 - 4;
        var progress = Math.Clamp(Progress, 0, 1);
        var remaining = 1 - progress;

        // 参考轨道：淡色完整圆环，标示固定范围
        var track = new Pen(new SolidColorBrush(Color.FromArgb(55, 180, 130, 40)), 2);
        context.DrawEllipse(null, track, center, outerR, outerR);

        // 剩余环：半径固定，缺口从 12 点方向顺时针扩大（顺时针消除）
        if (remaining > 0.001)
        {
            var alpha = (byte)(255 * Math.Min(1, remaining * 1.3));
            var glow = new Pen(new SolidColorBrush(Color.FromArgb((byte)(alpha * 0.28), 245, 158, 11)), 5);
            var main = new Pen(new SolidColorBrush(Color.FromArgb(alpha, 251, 191, 36)), 2.4);
            if (remaining > 0.999)
            {
                // 满环：直接画整圆，避免 2π 弧退化
                context.DrawEllipse(null, glow, center, outerR, outerR);
                context.DrawEllipse(null, main, center, outerR, outerR);
            }
            else
            {
                const double top = -Math.PI / 2;
                var geom = RingGeometry.Arc(center, outerR, top + progress * 2 * Math.PI, remaining * 2 * Math.PI);
                context.DrawGeometry(null, glow, geom);
                context.DrawGeometry(null, main, geom);
            }
        }

        // 中心点（圈内显示序号时省略）
        if (ShowCenterDot)
        {
            context.DrawEllipse(new SolidColorBrush(Color.FromArgb(255, 245, 158, 11)), null, center, 2.2, 2.2);
        }
    }
}

/// <summary>圆环几何工具：生成一段圆弧（屏幕坐标系，角度顺时针为正）。</summary>
internal static class RingGeometry
{
    /// <param name="startAngle">起始角（弧度），0 = 3 点钟方向，顺时针为正。</param>
    /// <param name="sweepAngle">扫过角度（弧度），正数顺时针。</param>
    public static Geometry Arc(Point center, double radius, double startAngle, double sweepAngle)
    {
        var start = new Point(center.X + Math.Cos(startAngle) * radius, center.Y + Math.Sin(startAngle) * radius);
        var end = new Point(
            center.X + Math.Cos(startAngle + sweepAngle) * radius,
            center.Y + Math.Sin(startAngle + sweepAngle) * radius);
        var geom = new StreamGeometry();
        using var ctx = geom.Open();
        ctx.BeginFigure(start, false);
        ctx.ArcTo(end, new Size(radius, radius), 0, Math.Abs(sweepAngle) > Math.PI, SweepDirection.Clockwise);
        ctx.EndFigure(false);
        return geom;
    }
}
