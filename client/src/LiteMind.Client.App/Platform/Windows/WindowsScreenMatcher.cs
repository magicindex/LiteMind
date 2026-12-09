using System;
using System.Collections.Generic;
using LiteMind.Client.Core;

namespace LiteMind.Client.App.Platform.Windows;

/// <summary>
/// 在录制坐标附近搜索按钮参考图，返回匹配中心。
/// 支持多个尺度（0.8 / 1.0 / 1.25 / 1.5）匹配，以应对录制与回放时显示器缩放比不一致；
/// 只截图一次，所有尺度在同一张灰度图上搜索，控制耗时。
/// </summary>
public sealed class WindowsScreenMatcher : IScreenMatcher
{
    /// <summary>尝试的模板尺度。1.0 为录制时的原始物理像素尺度。</summary>
    private static readonly double[] Scales = { 1.0, 0.8, 1.25, 1.5 };

    /// <summary>尺度 1.0 命中且误差不高于该值时直接返回，不再尝试其他尺度（快速路径）。</summary>
    private const double FastPathScore = 24.0;

    public MatchResult? Match(byte[] template, int templateWidth, int templateHeight, int centerX, int centerY, int radius)
    {
        if (templateWidth <= 0 || templateHeight <= 0 || template.Length < templateWidth * templateHeight)
        {
            return null;
        }

        // 预先算出各尺度模板尺寸，取最大值决定一次截图的范围，确保所有尺度都搜得到。
        var maxStw = 0;
        var maxSth = 0;
        var scaledTemplates = new List<(double Scale, int W, int H, byte[] Data)>(Scales.Length);
        foreach (var s in Scales)
        {
            var stw = Math.Max(1, (int)Math.Round(templateWidth * s));
            var sth = Math.Max(1, (int)Math.Round(templateHeight * s));
            var data = ScaleTemplate(template, templateWidth, templateHeight, stw, sth);
            if (data == null)
            {
                continue;
            }
            scaledTemplates.Add((s, stw, sth, data));
            if (stw > maxStw) maxStw = stw;
            if (sth > maxSth) maxSth = sth;
        }
        if (scaledTemplates.Count == 0)
        {
            return null;
        }

        var areaLeft = centerX - maxStw / 2 - radius;
        var areaTop = centerY - maxSth / 2 - radius;
        var areaWidth = maxStw + radius * 2;
        var areaHeight = maxSth + radius * 2;

        var area = ScreenCapture.CaptureGray(areaLeft, areaTop, areaWidth, areaHeight);
        if (area == null || area.Length < areaWidth * areaHeight)
        {
            return null;
        }

        MatchResult? best = null;

        // 先搜原始尺度：最常见，命中则快速返回。
        foreach (var item in scaledTemplates)
        {
            if (Math.Abs(item.Scale - 1.0) > 0.001)
            {
                continue;
            }
            best = SearchScale(area, areaWidth, areaLeft, areaTop, item.W, item.H, item.Data);
            if (best != null && best.Score <= FastPathScore)
            {
                return best;
            }
            break;
        }

        // 原始尺度不理想，再用其余尺度找更优解（应对缩放比不一致）。
        foreach (var item in scaledTemplates)
        {
            if (Math.Abs(item.Scale - 1.0) <= 0.001)
            {
                continue;
            }
            var hit = SearchScale(area, areaWidth, areaLeft, areaTop, item.W, item.H, item.Data);
            if (hit != null && (best == null || hit.Score < best.Score))
            {
                best = hit;
            }
        }

        return best;
    }

    private static MatchResult? SearchScale(byte[] area, int areaWidth, int areaLeft, int areaTop, int tw, int th, byte[] tpl)
    {
        var areaHeight = area.Length / areaWidth;
        var maxX = areaWidth - tw;
        var maxY = areaHeight - th;
        if (maxX < 0 || maxY < 0)
        {
            return null;
        }

        var best = double.MaxValue;
        var bestX = 0;
        var bestY = 0;

        // 粗搜步长 2，再在最优点 ±2 内精搜，兼顾速度与精度。
        for (var y = 0; y <= maxY; y += 2)
        {
            for (var x = 0; x <= maxX; x += 2)
            {
                var score = Score(area, areaWidth, tpl, tw, th, x, y);
                if (score < best)
                {
                    best = score;
                    bestX = x;
                    bestY = y;
                }
            }
        }
        for (var y = Math.Max(0, bestY - 2); y <= Math.Min(maxY, bestY + 2); y++)
        {
            for (var x = Math.Max(0, bestX - 2); x <= Math.Min(maxX, bestX + 2); x++)
            {
                var score = Score(area, areaWidth, tpl, tw, th, x, y);
                if (score < best)
                {
                    best = score;
                    bestX = x;
                    bestY = y;
                }
            }
        }

        return new MatchResult(areaLeft + bestX + tw / 2, areaTop + bestY + th / 2, best);
    }

    /// <summary>最近邻缩放灰度模板。上采样/下采样均适用，尺度差异不大时误差可控。</summary>
    private static byte[]? ScaleTemplate(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        if (dstW <= 0 || dstH <= 0 || srcW <= 0 || srcH <= 0 || src.Length < srcW * srcH)
        {
            return null;
        }
        if (dstW == srcW && dstH == srcH)
        {
            return src;
        }
        var dst = new byte[dstW * dstH];
        for (var y = 0; y < dstH; y++)
        {
            var sy = Math.Min(srcH - 1, (int)((long)y * srcH / dstH));
            var srcRow = sy * srcW;
            var dstRow = y * dstW;
            for (var x = 0; x < dstW; x++)
            {
                var sx = Math.Min(srcW - 1, (int)((long)x * srcW / dstW));
                dst[dstRow + x] = src[srcRow + sx];
            }
        }
        return dst;
    }

    private static double Score(byte[] area, int areaWidth, byte[] template, int tw, int th, int offsetX, int offsetY)
    {
        long sum = 0;
        for (var y = 0; y < th; y++)
        {
            var areaRow = (offsetY + y) * areaWidth + offsetX;
            var templateRow = y * tw;
            for (var x = 0; x < tw; x++)
            {
                var diff = area[areaRow + x] - template[templateRow + x];
                sum += diff < 0 ? -diff : diff;
            }
        }
        return (double)sum / (tw * th);
    }
}
