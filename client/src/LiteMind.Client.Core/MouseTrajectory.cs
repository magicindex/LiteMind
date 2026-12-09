using System;
using System.Collections.Generic;

namespace LiteMind.Client.Core;

/// <summary>
/// 生成更接近真人的鼠标移动轨迹：三次贝塞尔曲线 + ease-in-out 缓动 + 中段轻微抖动。
/// 端点（起点/终点）严格精确、端点处抖动为 0，因此不会改变点击与拖动的落点精度，
/// 只让“移动过程”不再是僵硬的直线。
/// </summary>
public static class MouseTrajectory
{
    /// <summary>
    /// 生成从 (x0,y0) 到 (x1,y1) 的轨迹点列表，包含起点与终点（共 steps+1 个点）。
    /// </summary>
    /// <param name="steps">采样步数（不含起点）。</param>
    /// <param name="curve">弯曲幅度，为位移长度的比例（0 表示直线）。</param>
    /// <param name="jitterPx">中段垂直方向抖动的最大像素幅度，两端自动收敛到 0。</param>
    public static List<(int X, int Y)> Build(int x0, int y0, int x1, int y1, int steps, double curve = 0.18, double jitterPx = 2.0)
    {
        if (steps < 1)
        {
            return new List<(int X, int Y)> { (x0, y0), (x1, y1) };
        }

        var result = new List<(int X, int Y)>(steps + 1);
        var dx = x1 - x0;
        var dy = y1 - y0;
        var dist = Math.Sqrt(dx * dx + dy * dy);

        double ux = 0, uy = 0;
        if (dist > 0.0001)
        {
            ux = dx / dist;
            uy = dy / dist;
        }
        // 垂直（法向）单位向量
        var nx = -uy;
        var ny = ux;

        var rand = Random.Shared;

        // 两个控制点：在起终点连线的 1/3、2/3 处沿法向偏移，形成弧线或 S 形。
        var bend = dist * curve;
        var off1 = (rand.NextDouble() * 2 - 1) * bend;
        var off2 = (rand.NextDouble() * 2 - 1) * bend;
        var c1x = x0 + dx * (1.0 / 3) + nx * off1;
        var c1y = y0 + dy * (1.0 / 3) + ny * off1;
        var c2x = x0 + dx * (2.0 / 3) + nx * off2;
        var c2y = y0 + dy * (2.0 / 3) + ny * off2;

        // 抖动用独立随机相位，避免每次轨迹模式化。
        var jPhase = rand.NextDouble() * Math.PI * 2;

        for (var i = 0; i <= steps; i++)
        {
            var t = (double)i / steps;
            var eased = EaseInOutCubic(t);

            // 三次贝塞尔曲线
            var mt = 1 - eased;
            var bx = mt * mt * mt * x0
                   + 3 * mt * mt * eased * c1x
                   + 3 * mt * eased * eased * c2x
                   + eased * eased * eased * x1;
            var by = mt * mt * mt * y0
                   + 3 * mt * mt * eased * c1y
                   + 3 * mt * eased * eased * c2y
                   + eased * eased * eased * y1;

            // 抖动包络 sin(πt)：t=0 与 t=1 时为 0，保证起终点不漂移。
            var envelope = Math.Sin(Math.PI * t);
            var jitter = jitterPx * envelope * Math.Sin(t * Math.PI * 3 + jPhase);
            bx += nx * jitter;
            by += ny * jitter;

            result.Add(((int)Math.Round(bx), (int)Math.Round(by)));
        }

        // 强制端点精确（四舍五入可能引入 ±1 偏差）。
        result[0] = (x0, y0);
        result[^1] = (x1, y1);
        return result;
    }

    private static double EaseInOutCubic(double t)
        => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
}
