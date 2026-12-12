using System;

namespace LiteMind.Client.App.Platform.Mac;

/// <summary>
/// macOS 坐标换算。
///
/// Windows 版全流程用「物理像素 + 主屏左上角为原点」的绝对坐标；
/// 而 CoreGraphics 的事件坐标是「点（point）」：Retina 屏 1 点 = 2 像素。
/// 这里统一以物理像素作为内部单位（与截屏、找图、录制数据一致），
/// 只在调用系统 API 的边界上换算。
/// </summary>
internal static class MacGeometry
{
    private static readonly Lazy<double> _scale = new(ComputeScale);

    /// <summary>主显示器缩放比（Retina 通常为 2，普通屏为 1）。多屏混合缩放时按主屏统一换算。</summary>
    public static double Scale => _scale.Value;

    public static CGPoint ToPoints(int x, int y) => new(x / Scale, y / Scale);

    public static (int X, int Y) ToPixels(CGPoint point) =>
        ((int)Math.Round(point.X * Scale), (int)Math.Round(point.Y * Scale));

    private static double ComputeScale()
    {
        try
        {
            var display = MacNative.CGMainDisplayID();
            var bounds = MacNative.CGDisplayBounds(display);
            var pixels = (double)MacNative.CGDisplayPixelsWide(display);
            if (bounds.Size.Width > 1 && pixels > 0)
            {
                return pixels / bounds.Size.Width;
            }
        }
        catch
        {
            // 取不到就按 1 处理：普通屏仍然准确，Retina 屏会退化为点坐标。
        }
        return 1.0;
    }
}
