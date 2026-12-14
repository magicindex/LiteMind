using System;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform;

/// <summary>
/// 在录制坐标附近搜索按钮参考图，返回匹配中心。
///
/// 匹配算法（按顺序）：
///   1) 尺度：默认按录制尺度 1.0 搜索；置信度不足时才回退尝试 0.9 / 1.1 / 0.8 / 1.25，
///      应对录制与回放之间系统 DPI、界面缩放比例不同导致的整体尺寸变化。
///   2) 粗筛：梯度能量积分图 O(1) 剔除纯色背景，再用步长 2 的降采样 MAE 取前 16 个候选，
///      把精排成本限制在很小的范围内。
///   3) 精排：对候选逐个计算 ZNCC（零均值归一化互相关），分数 = 50 × (1 - NCC)：
///      0 = 完全一致，12 以内可靠，32 以上视为不可用。ZNCC 对亮度/对比度整体变化不敏感，
///      避免窗口非激活、主题变色时灰度整体偏移把落点带偏。
///   4) 距离先验：排序分 = ZNCC 分 + 横向 0.12 × dx + 纵向 0.05 × dy，
///      分数接近时优先同列就近匹配；表格逐行点击（行消失、下方整体上移）时列不变，
///      只会纵向偏移，所以纵向惩罚更轻、横向偏离重罚。
///   5) 唯一性：若远处还有得分接近的候选，标记 Ambiguous，交由高精度模式弹人工复核，
///      不再「谁分高点谁」。
/// </summary>
public sealed class ScreenMatcher : IScreenMatcher
{
    /// <summary>候选区域梯度能量 / 模板梯度能量 的最低比值：纯色区域≈0，结构相近≈0.8~1.2。</summary>
    private const float MinEdgeRatio = 0.45f;

    /// <summary>ZNCC 分数达到该值即认为可靠，不再尝试其它尺度。</summary>
    private const double ConfidentScore = 12.0;

    /// <summary>粗筛保留的候选数量。</summary>
    private const int CoarseCandidates = 16;

    /// <summary>距离先验系数：横向每 1px 加 0.12 分、纵向 0.05 分。表格逐行点击时列不变，
    /// 这样远处同列的候选仍可接受，而横向跳到别的列会被重罚。</summary>
    private const double DistanceWeightX = 0.12;
    private const double DistanceWeightY = 0.05;

    /// <summary>歧义判定：第二候选与最佳候选分差小于该值即视为「多个相似目标」。</summary>
    private const double AmbiguityScoreGap = 4.0;

    /// <summary>尺度 1.0 不够可信时依次尝试的备用尺度。</summary>
    private static readonly double[] FallbackScales = { 0.9, 1.1, 0.8, 1.25 };

    /// <summary>平台截屏：把 (x,y,width,height) 区域抓成灰度写入 buffer（长度 ≥ w*h），失败返回 false。</summary>
    private readonly Func<int, int, int, int, byte[], bool> _captureGray;

    /// <summary>找图用的灰度区与积分图缓冲区，按高水位复用，避免每次找图分配数 MB 临时数组。</summary>
    private readonly object _gate = new();
    private byte[] _grayBuffer = Array.Empty<byte>();
    private long[] _integralBuffer = Array.Empty<long>();

    /// <summary>模板模型缓存：同一个模板在大量循环里反复使用，均值和梯度只算一次。</summary>
    private byte[]? _cachedTemplate;
    private int _cachedWidth;
    private int _cachedHeight;
    private TemplateModel _cachedModel;

    /// <summary>模板统计量：梯度能量、灰度均值、灰度离差平方和。</summary>
    private readonly record struct TemplateModel(double EdgeSum, double Mean, double SqDev);

    public ScreenMatcher(Func<int, int, int, int, byte[], bool> captureGray)
    {
        _captureGray = captureGray;
    }

    public MatchResult? Match(byte[] template, int templateWidth, int templateHeight, int centerX, int centerY, int radius)
    {
        // 找图现在跑在线程池上：内部灰度/积分图缓冲区是复用的，
        // 同一实例可能被并发的调试与执行调用，这里串行化避免数据错乱。
        lock (_gate)
        {
            return MatchCore(template, templateWidth, templateHeight, centerX, centerY, radius);
        }
    }

    private MatchResult? MatchCore(byte[] template, int templateWidth, int templateHeight, int centerX, int centerY,
        int radius)
    {
        if (templateWidth <= 0 || templateHeight <= 0
            || templateWidth > 512 || templateHeight > 512
            || (long)templateWidth * templateHeight > 1 << 20
            || template.Length < templateWidth * templateHeight)
        {
            return null;
        }

        var model = BaseModel(template, templateWidth, templateHeight);
        // 模板本身没有边缘（纯色块）→ 无法与任何背景区分，直接放弃，由调用方回退原坐标。
        if (model.EdgeSum < 1.0 || model.SqDev < 1.0)
        {
            return null;
        }

        var best = Search(template, templateWidth, templateHeight, model, centerX, centerY, radius, 1.0);
        if (best != null && best.Score <= ConfidentScore)
        {
            return best;
        }

        // 录制尺度不够可信：可能是系统 DPI / 界面缩放变了，换几个尺度再找。
        foreach (var scale in FallbackScales)
        {
            var (scaled, width, height) = Resample(template, templateWidth, templateHeight, scale);
            if (width <= 4 || height <= 4)
            {
                continue;
            }
            var hit = Search(scaled, width, height, ComputeModel(scaled, width, height), centerX, centerY, radius, scale);
            if (hit == null)
            {
                continue;
            }
            // 只有明显更好才替换，避免备用尺度用更差的匹配顶掉录制尺度。
            if (best == null || hit.Score < best.Score - 0.5)
            {
                best = hit;
            }
            if (best.Score <= ConfidentScore)
            {
                break;
            }
        }
        return best;
    }

    /// <summary>在指定尺度下截屏搜索：粗筛出候选后再用 ZNCC 精排，并做歧义判定。</summary>
    private MatchResult? Search(byte[] tpl, int tw, int th, TemplateModel model,
        int centerX, int centerY, int radius, double scale)
    {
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

        var maxX = areaWidth - tw;
        var maxY = areaHeight - th;
        if (maxX < 0 || maxY < 0)
        {
            return null;
        }

        var integralLength = (areaWidth + 1) * (areaHeight + 1);
        if (_integralBuffer.Length < integralLength)
        {
            _integralBuffer = new long[integralLength];
        }
        FillGradientIntegral(_grayBuffer, areaWidth, areaHeight, _integralBuffer);

        var stride = areaWidth + 1;
        var minEdge = model.EdgeSum * MinEdgeRatio;
        // 搜索窗口中心（= 录制坐标在区域内的位置），用于给远处候选加距离惩罚。
        var centerInAreaX = (areaWidth - tw) / 2;
        var centerInAreaY = (areaHeight - th) / 2;

        // ---- 粗筛：步长 2 的降采样 MAE，只保留前 CoarseCandidates 个候选 ----
        var poolRank = new double[CoarseCandidates];
        var poolX = new int[CoarseCandidates];
        var poolY = new int[CoarseCandidates];
        var poolCount = 0;
        var worstRank = double.MaxValue;

        for (var y = 0; y <= maxY; y += 2)
        {
            for (var x = 0; x <= maxX; x += 2)
            {
                if (RectEdgeSum(_integralBuffer, stride, x, y, x + tw, y + th) < minEdge)
                {
                    continue;
                }
                var mae = SampledMae(_grayBuffer, areaWidth, tpl, tw, th, x, y, worstRank);
                if (mae == double.MaxValue)
                {
                    continue;
                }
                var rank = mae + DistancePenalty(x, y, centerInAreaX, centerInAreaY);
                if (poolCount < CoarseCandidates)
                {
                    poolRank[poolCount] = rank;
                    poolX[poolCount] = x;
                    poolY[poolCount] = y;
                    poolCount++;
                    if (poolCount == CoarseCandidates)
                    {
                        worstRank = MaxOf(poolRank, poolCount);
                    }
                }
                else if (rank < worstRank)
                {
                    var slot = IndexOfMax(poolRank, poolCount);
                    poolRank[slot] = rank;
                    poolX[slot] = x;
                    poolY[slot] = y;
                    worstRank = MaxOf(poolRank, poolCount);
                }
            }
        }
        if (poolCount == 0)
        {
            return null; // 全区域都是纯色，没有任何候选通过结构门控
        }

        // ---- 精排 1：在每个候选的 ±2 邻域内用 ZNCC 打分，取排序最优者 ----
        double bestRank = double.MaxValue;
        double bestScore = double.MaxValue;
        var bestX = 0;
        var bestY = 0;
        for (var i = 0; i < poolCount; i++)
        {
            var fromY = Math.Max(0, poolY[i] - 2);
            var toY = Math.Min(maxY, poolY[i] + 2);
            var fromX = Math.Max(0, poolX[i] - 2);
            var toX = Math.Min(maxX, poolX[i] + 2);
            for (var y = fromY; y <= toY; y++)
            {
                for (var x = fromX; x <= toX; x++)
                {
                    var score = ZnccScore(_grayBuffer, areaWidth, tpl, tw, th, x, y, model);
                    if (score == double.MaxValue)
                    {
                        continue;
                    }
                    var rank = score + DistancePenalty(x, y, centerInAreaX, centerInAreaY);
                    if (rank < bestRank)
                    {
                        bestRank = rank;
                        bestScore = score;
                        bestX = x;
                        bestY = y;
                    }
                }
            }
        }
        if (bestScore == double.MaxValue)
        {
            return null;
        }

        // ---- 精排 2：找第二个「明显分离」的候选，用于判断是否多个相似目标 ----
        var separation = Math.Max(12, Math.Min(tw, th) * 2 / 3);
        var secondScore = double.MaxValue;
        var secondX = 0;
        var secondY = 0;
        for (var i = 0; i < poolCount; i++)
        {
            var fromY = Math.Max(0, poolY[i] - 2);
            var toY = Math.Min(maxY, poolY[i] + 2);
            var fromX = Math.Max(0, poolX[i] - 2);
            var toX = Math.Min(maxX, poolX[i] + 2);
            for (var y = fromY; y <= toY; y++)
            {
                for (var x = fromX; x <= toX; x++)
                {
                    if (Math.Abs(x - bestX) < separation && Math.Abs(y - bestY) < separation)
                    {
                        continue;
                    }
                    var score = ZnccScore(_grayBuffer, areaWidth, tpl, tw, th, x, y, model);
                    if (score < secondScore)
                    {
                        secondScore = score;
                        secondX = x;
                        secondY = y;
                    }
                }
            }
        }

        var ambiguous = secondScore <= bestScore + AmbiguityScoreGap;
        return new MatchResult(
            areaLeft + bestX + tw / 2,
            areaTop + bestY + th / 2,
            bestScore,
            scale,
            ambiguous,
            secondScore == double.MaxValue ? 0 : areaLeft + secondX + tw / 2,
            secondScore == double.MaxValue ? 0 : areaTop + secondY + th / 2,
            secondScore == double.MaxValue ? 100.0 : secondScore);
    }

    /// <summary>
    /// ZNCC 分数：50 × (1 - 归一化互相关)，0 表示完全一致。
    /// 区域几乎纯色（方差过小）时相关性没有意义，返回 MaxValue 表示不可用。
    /// </summary>
    private static double ZnccScore(byte[] area, int areaWidth, byte[] tpl, int tw, int th, int ox, int oy,
        TemplateModel model)
    {
        var n = (double)tw * th;
        double sumA = 0;
        double sumA2 = 0;
        double sumAT = 0;
        for (var y = 0; y < th; y++)
        {
            var areaRow = (oy + y) * areaWidth + ox;
            var tplRow = y * tw;
            for (var x = 0; x < tw; x++)
            {
                double a = area[areaRow + x];
                sumA += a;
                sumA2 += a * a;
                sumAT += a * tpl[tplRow + x];
            }
        }
        var meanA = sumA / n;
        var varA = sumA2 - n * meanA * meanA;
        if (varA < 25.0)
        {
            return double.MaxValue;
        }
        var ncc = (sumAT - n * meanA * model.Mean) / Math.Sqrt(varA * model.SqDev);
        ncc = Math.Clamp(ncc, -1.0, 1.0);
        return 50.0 * (1.0 - ncc);
    }

    /// <summary>
    /// 距离惩罚：离搜索中心（录制坐标 / 运行期锚点）越远，排序代价越高。
    /// 横向权重比纵向大：表格、列表逐行点击时目标只会整体上移/下移，列基本不变；
    /// 横向偏离通常意味着匹配到了别的列/别的按钮，必须重罚。
    /// </summary>
    private static double DistancePenalty(int x, int y, int centerX, int centerY)
    {
        var dx = Math.Abs(x - centerX);
        var dy = Math.Abs(y - centerY);
        return DistanceWeightX * dx + DistanceWeightY * dy;
    }

    /// <summary>降采样 MAE（行列各取一半像素）：粗筛排序用，比全量 MAE 快约 4 倍。
    /// abortAbove 为「仍可能进候选池」的最大 MAE，超过即提前放弃。</summary>
    private static double SampledMae(byte[] area, int areaWidth, byte[] tpl, int tw, int th, int ox, int oy,
        double abortAbove)
    {
        var samples = ((tw + 1) / 2) * ((th + 1) / 2);
        var abortSum = abortAbove == double.MaxValue ? double.MaxValue : abortAbove * samples;
        long sum = 0;
        for (var y = 0; y < th; y += 2)
        {
            var areaRow = (oy + y) * areaWidth + ox;
            var tplRow = y * tw;
            for (var x = 0; x < tw; x += 2)
            {
                var d = area[areaRow + x] - tpl[tplRow + x];
                sum += d < 0 ? -d : d;
            }
            if (sum > abortSum)
            {
                return double.MaxValue;
            }
        }
        return (double)sum / samples;
    }

    /// <summary>
    /// 区域梯度能量积分图：I[(y+1)*stride + (x+1)] = sum_{j<=y,i<=x} |dx|+|dy|。
    /// 之后任意矩形 [x0,x1)×[y0,y1) 的边缘能量 O(1) 求得。缓冲区由调用方复用，长度需 ≥ (w+1)*(h+1)。
    /// </summary>
    private static void FillGradientIntegral(byte[] px, int w, int h, long[] integral)
    {
        var stride = w + 1;
        // 复用缓冲区时第 0 行、第 0 列必须清零，否则会带上一次找图的历史值。
        Array.Clear(integral, 0, stride);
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

    /// <summary>计算模板统计量：梯度能量、灰度均值、灰度离差平方和。</summary>
    private static TemplateModel ComputeModel(byte[] px, int w, int h)
    {
        long edgeSum = 0;
        double sum = 0;
        double sum2 = 0;
        for (var y = 0; y < h; y++)
        {
            var rowBase = y * w;
            var upBase = (y > 0 ? y - 1 : y) * w;
            var downBase = (y < h - 1 ? y + 1 : y) * w;
            for (var x = 0; x < w; x++)
            {
                var value = px[rowBase + x];
                sum += value;
                sum2 += value * value;
                var l = px[rowBase + (x > 0 ? x - 1 : x)];
                var r = px[rowBase + (x < w - 1 ? x + 1 : x)];
                var u = px[upBase + x];
                var d = px[downBase + x];
                var gx = r - l;
                var gy = d - u;
                edgeSum += (gx < 0 ? -gx : gx) + (gy < 0 ? -gy : gy);
            }
        }
        var n = (double)w * h;
        var mean = sum / n;
        return new TemplateModel(edgeSum, mean, Math.Max(0, sum2 - n * mean * mean));
    }

    /// <summary>取基础尺度模板的模型，同一模板数组只计算一次。</summary>
    private TemplateModel BaseModel(byte[] template, int w, int h)
    {
        if (!ReferenceEquals(_cachedTemplate, template) || _cachedWidth != w || _cachedHeight != h)
        {
            _cachedTemplate = template;
            _cachedWidth = w;
            _cachedHeight = h;
            _cachedModel = ComputeModel(template, w, h);
        }
        return _cachedModel;
    }

    /// <summary>按比例双线性缩放模板，用于 DPI / 界面缩放不一致时的备用尺度搜索。</summary>
    private static (byte[] Data, int Width, int Height) Resample(byte[] src, int w, int h, double scale)
    {
        var nw = Math.Max(3, (int)Math.Round(w * scale));
        var nh = Math.Max(3, (int)Math.Round(h * scale));
        var dst = new byte[nw * nh];
        for (var y = 0; y < nh; y++)
        {
            var sy = Math.Clamp((y + 0.5) / scale - 0.5, 0, h - 1);
            var y0 = (int)sy;
            var y1 = Math.Min(h - 1, y0 + 1);
            var fy = sy - y0;
            for (var x = 0; x < nw; x++)
            {
                var sx = Math.Clamp((x + 0.5) / scale - 0.5, 0, w - 1);
                var x0 = (int)sx;
                var x1 = Math.Min(w - 1, x0 + 1);
                var fx = sx - x0;
                var top = src[y0 * w + x0] * (1 - fx) + src[y0 * w + x1] * fx;
                var bottom = src[y1 * w + x0] * (1 - fx) + src[y1 * w + x1] * fx;
                dst[y * nw + x] = (byte)Math.Clamp((int)Math.Round(top * (1 - fy) + bottom * fy), 0, 255);
            }
        }
        return (dst, nw, nh);
    }

    private static double MaxOf(double[] values, int count)
    {
        var max = double.MinValue;
        for (var i = 0; i < count; i++)
        {
            if (values[i] > max)
            {
                max = values[i];
            }
        }
        return max;
    }

    private static int IndexOfMax(double[] values, int count)
    {
        var index = 0;
        for (var i = 1; i < count; i++)
        {
            if (values[i] > values[index])
            {
                index = i;
            }
        }
        return index;
    }
}
