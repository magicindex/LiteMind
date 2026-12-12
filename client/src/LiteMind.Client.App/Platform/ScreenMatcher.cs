using System;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform;

/// <summary>
/// 在录制坐标附近搜索按钮参考图，返回匹配中心。
/// 固定只用 scale=1.0（录制时的原始物理像素尺度），搜索半径由调用方决定。
///
/// 匹配算法（三道关）：
///   1) 边缘结构门控：用积分图 O(1) 计算候选区域梯度能量，纯色背景（蓝色长条）梯度≈0 → 直接剔除
///   2) MAE（灰度平均差）：结构与模板接近后再比灰度，作为最终相似度
///   3) 粗搜步长 2 + 精搜 ±2
///
/// 用梯度能量而不是方差，是因为"纯色"与"有内容"的差异在边缘上最明显：
/// X 关闭按钮有强对角边缘，蓝色标题栏任何位置都几乎没有边缘，二者不会混淆。
/// </summary>
public sealed class ScreenMatcher : IScreenMatcher
{
    /// <summary>MAE 接受阈值（灰度级差/像素）。</summary>
    private const double AcceptMAE = 45.0;

    /// <summary>平台截屏：把 (x,y,width,height) 区域抓成灰度写入 buffer（长度 ≥ w*h），失败返回 false。</summary>
    private readonly Func<int, int, int, int, byte[], bool> _captureGray;

    /// <summary>找图用的灰度区与积分图缓冲区，按高水位复用，避免每次找图分配数 MB 临时数组。</summary>
    private byte[] _grayBuffer = System.Array.Empty<byte>();
    private long[] _integralBuffer = System.Array.Empty<long>();

    /// <summary>
    /// 候选区域梯度能量 / 模板梯度能量 的最低比值。
    /// 纯色区域≈0；结构相近的按钮≈0.8~1.2。取 0.45 兼顾容错与剔除假阳性。
    /// </summary>
    private const float MinEdgeRatio = 0.45f;

    public ScreenMatcher(Func<int, int, int, int, byte[], bool> captureGray)
    {
        _captureGray = captureGray;
    }

    public MatchResult? Match(byte[] template, int templateWidth, int templateHeight, int centerX, int centerY, int radius)
    {
        if (templateWidth <= 0 || templateHeight <= 0 || template.Length < templateWidth * templateHeight)
        {
            return null;
        }

        var tw = templateWidth;
        var th = templateHeight;

        // 模板本身没有边缘（纯色块）→ 无法与任何背景区分，直接放弃，由调用方回退原坐标。
        var templateEdge = ComputeEdgeSum(template, tw, th);
        if (templateEdge < 1.0)
        {
            return null;
        }

        var areaLeft = centerX - tw / 2 - radius;
        var areaTop = centerY - th / 2 - radius;
        var areaWidth = tw + radius * 2;
        var areaHeight = th + radius * 2;

        var need = areaWidth * areaHeight;
        if (_grayBuffer.Length < need)
        {
            _grayBuffer = new byte[need];
        }
        if (!_captureGray(areaLeft, areaTop, areaWidth, areaHeight, _grayBuffer))
        {
            return null;
        }

        var integralLength = (areaWidth + 1) * (areaHeight + 1);
        if (_integralBuffer.Length < integralLength)
        {
            _integralBuffer = new long[integralLength];
        }

        return Search(_grayBuffer, areaWidth, areaHeight, areaLeft, areaTop, tw, th, template, templateEdge, _integralBuffer);
    }

    private static MatchResult? Search(byte[] area, int areaWidth, int areaHeight,
                                        int areaLeft, int areaTop,
                                        int tw, int th, byte[] tpl, double templateEdge, long[] integral)
    {
        var maxX = areaWidth - tw;
        var maxY = areaHeight - th;
        if (maxX < 0 || maxY < 0)
        {
            return null;
        }

        // 候选区域边缘能量下限；低于此值的候选视为纯色背景，直接跳过。
        var minEdge = templateEdge * MinEdgeRatio;

        // 一次性构建区域梯度能量积分图，之后任意候选矩形的边缘能量都是 O(1)。
        FillGradientIntegral(area, areaWidth, areaHeight, integral);
        var stride = areaWidth + 1;

        // 搜索窗口中心（= 录制坐标在区域内的位置），用于给远处候选加距离惩罚。
        var centerInAreaX = (areaWidth - tw) / 2;
        var centerInAreaY = (areaHeight - th) / 2;

        double bestMae = double.MaxValue;
        double bestRank = double.MaxValue;
        int bestX = 0;
        int bestY = 0;

        // ---- 粗搜步长 2：先过边缘门控（O(1)），再做 MAE（O(n)） ----
        for (var y = 0; y <= maxY; y += 2)
        {
            for (var x = 0; x <= maxX; x += 2)
            {
                var edge = RectEdgeSum(integral, stride, x, y, x + tw, y + th);
                if (edge < minEdge)
                {
                    continue;
                }
                var mae = ComputeMae(area, areaWidth, tpl, tw, th, x, y);
                var rank = mae + DistancePenalty(x, y, centerInAreaX, centerInAreaY);
                if (rank < bestRank)
                {
                    bestRank = rank;
                    bestMae = mae;
                    bestX = x;
                    bestY = y;
                }
            }
        }

        if (bestRank == double.MaxValue)
        {
            return null; // 全区域都是纯色，没有任何候选通过边缘门控
        }

        // ---- 精搜 ±2 ----
        for (var y = Math.Max(0, bestY - 2); y <= Math.Min(maxY, bestY + 2); y++)
        {
            for (var x = Math.Max(0, bestX - 2); x <= Math.Min(maxX, bestX + 2); x++)
            {
                var mae = ComputeMae(area, areaWidth, tpl, tw, th, x, y);
                var rank = mae + DistancePenalty(x, y, centerInAreaX, centerInAreaY);
                if (rank < bestRank)
                {
                    bestRank = rank;
                    bestMae = mae;
                    bestX = x;
                    bestY = y;
                }
            }
        }

        if (bestMae > AcceptMAE)
        {
            return null;
        }

        return new MatchResult(areaLeft + bestX + tw / 2, areaTop + bestY + th / 2, bestMae);
    }

    /// <summary>
    /// 距离惩罚：离录制坐标越远，排序代价越高，避免跳到远处"灰度更接近但结构不符"的区域。
    /// 系数 0.05：偏离 300px 相当于多 15 个灰度差，只在两者相差悬殊时生效。
    /// </summary>
    private static double DistancePenalty(int x, int y, int centerX, int centerY)
    {
        var dx = x - centerX;
        var dy = y - centerY;
        return 0.05 * Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>MAE（Mean Absolute Error），返回灰度级差 / 像素。</summary>
    private static double ComputeMae(byte[] area, int areaWidth, byte[] tpl, int tw, int th, int ox, int oy)
    {
        long sum = 0;
        for (var y = 0; y < th; y++)
        {
            var areaRow = (oy + y) * areaWidth + ox;
            var tplRow = y * tw;
            for (var x = 0; x < tw; x++)
            {
                var d = area[areaRow + x] - tpl[tplRow + x];
                sum += d < 0 ? -d : d;
            }
        }
        return (double)sum / (tw * th);
    }

    /// <summary>
    /// 区域梯度能量积分图：I[(y+1)*stride + (x+1)] = sum_{j<=y,i<=x} |dx|+|dy|。
    /// 之后任意矩形 [x0,x1)×[y0,y1) 的边缘能量 O(1) 求得。缓冲区由调用方复用，长度需 ≥ (w+1)*(h+1)。
    /// </summary>
    private static void FillGradientIntegral(byte[] px, int w, int h, long[] integral)
    {
        var stride = w + 1;
        // 复用缓冲区时第 0 行、第 0 列必须清零，否则会带上一次找图的历史值。
        System.Array.Clear(integral, 0, stride);
        for (var y = 1; y <= h; y++)
        {
            integral[y * stride] = 0;
        }
        for (var y = 0; y < h; y++)
        {
            long rowSum = 0;
            var rowBase = y * w;
            var upBase = (y > 0 ? y - 1 : y) * w;
            var downBase = (y < h - 1 ? y + 1 : y) * w;
            for (var x = 0; x < w; x++)
            {
                var l = px[rowBase + (x > 0 ? x - 1 : x)];
                var r = px[rowBase + (x < w - 1 ? x + 1 : x)];
                var u = px[upBase + x];
                var d = px[downBase + x];
                var gx = r - l;
                var gy = d - u;
                var g = (gx < 0 ? -gx : gx) + (gy < 0 ? -gy : gy);
                rowSum += g;
                integral[(y + 1) * stride + (x + 1)] = integral[y * stride + (x + 1)] + rowSum;
            }
        }
    }

    private static long RectEdgeSum(long[] integral, int stride, int x0, int y0, int x1, int y1)
    {
        return integral[y1 * stride + x1]
             - integral[y0 * stride + x1]
             - integral[y1 * stride + x0]
             + integral[y0 * stride + x0];
    }

    /// <summary>计算一块灰度图的梯度能量（|dx|+|dy| 之和）。</summary>
    private static long ComputeEdgeSum(byte[] px, int w, int h)
    {
        long sum = 0;
        for (var y = 0; y < h; y++)
        {
            var rowBase = y * w;
            var upBase = (y > 0 ? y - 1 : y) * w;
            var downBase = (y < h - 1 ? y + 1 : y) * w;
            for (var x = 0; x < w; x++)
            {
                var l = px[rowBase + (x > 0 ? x - 1 : x)];
                var r = px[rowBase + (x < w - 1 ? x + 1 : x)];
                var u = px[upBase + x];
                var d = px[downBase + x];
                var gx = r - l;
                var gy = d - u;
                sum += (gx < 0 ? -gx : gx) + (gy < 0 ? -gy : gy);
            }
        }
        return sum;
    }
}
