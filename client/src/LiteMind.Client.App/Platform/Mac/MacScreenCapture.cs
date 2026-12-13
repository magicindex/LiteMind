using System;
using System.Buffers;
using System.Runtime.InteropServices;

namespace LiteMind.Client.App.Platform.Mac;

/// <summary>
/// macOS 截屏并转灰度，用于按钮找图。
/// 用 CGDisplayCreateImage 抓「点所在显示器」的整屏位图，再按全局像素矩形裁剪缩放到目标尺寸。
/// 未授予「屏幕录制」权限时系统只返回桌面壁纸（窗口内容为空白），找图会失败并回退原坐标。
/// </summary>
internal static class MacScreenCapture
{
    public static byte[]? CaptureGray(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return null;
        }
        var gray = new byte[width * height];
        return CaptureGray(x, y, width, height, gray) ? gray : null;
    }

    public static bool CaptureGray(int x, int y, int width, int height, byte[] gray)
    {
        if (width <= 0 || height <= 0 || gray.Length < width * height)
        {
            return false;
        }

        var scale = MacGeometry.Scale;
        var center = new CGPoint((x + width / 2.0) / scale, (y + height / 2.0) / scale);

        var displays = new uint[8];
        if (MacNative.CGGetDisplaysWithPoint(center, (uint)displays.Length, displays, out var count) != 0 || count == 0)
        {
            return false;
        }

        var image = MacNative.CGDisplayCreateImage(displays[0]);
        if (image == IntPtr.Zero)
        {
            return false;
        }

        IntPtr crop = IntPtr.Zero;
        IntPtr context = IntPtr.Zero;
        IntPtr colorSpace = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        var pixels = ArrayPool<byte>.Shared.Rent(width * height * 4);
        try
        {
            var imageWidth = (int)MacNative.CGImageGetWidth(image);
            var imageHeight = (int)MacNative.CGImageGetHeight(image);
            var bounds = MacNative.CGDisplayBounds(displays[0]);
            if (imageWidth <= 0 || imageHeight <= 0 || bounds.Size.Width <= 1)
            {
                return false;
            }

            // 显示器自身的像素/点比例，用于把全局点坐标落到该显示器的位图上。
            var displayScale = imageWidth / bounds.Size.Width;
            var left = (x / scale - bounds.Origin.X) * displayScale;
            var top = (y / scale - bounds.Origin.Y) * displayScale;
            var cropWidth = width / scale * displayScale;
            var cropHeight = height / scale * displayScale;

            var x0 = Math.Clamp((int)Math.Floor(left), 0, imageWidth - 1);
            var y0 = Math.Clamp((int)Math.Floor(top), 0, imageHeight - 1);
            var x1 = Math.Clamp((int)Math.Ceiling(left + cropWidth), x0 + 1, imageWidth);
            var y1 = Math.Clamp((int)Math.Ceiling(top + cropHeight), y0 + 1, imageHeight);

            crop = MacNative.CGImageCreateWithImageInRect(
                image,
                new CGRect
                {
                    Origin = new CGPoint(x0, y0),
                    Size = new CGSize(x1 - x0, y1 - y0)
                });
            if (crop == IntPtr.Zero)
            {
                return false;
            }

            // 请求区域可能越出屏幕（找图会带搜索半径），裁剪只能取屏内部分。
            // 必须把裁剪结果按它在原请求区域中的相对位置画回缓冲区：
            // 若像过去那样拉伸铺满整个缓冲区，缓冲区原点就不再对应 (x, y)，
            // 找图会按错误基址换算坐标，在屏幕边缘返回偏移甚至错误的命中点。
            var toOutput = scale / displayScale;
            var destX = (int)Math.Round((x0 - left) * toOutput);
            var destY = (int)Math.Round((y0 - top) * toOutput);
            var destWidth = (int)Math.Round((x1 - x0) * toOutput);
            var destHeight = (int)Math.Round((y1 - y0) * toOutput);
            if (destWidth <= 0 || destHeight <= 0)
            {
                return false;
            }

            colorSpace = MacNative.CGColorSpaceCreateDeviceRGB();
            buffer = Marshal.AllocHGlobal(width * height * 4);
            context = MacNative.CGBitmapContextCreate(
                buffer,
                (nuint)width,
                (nuint)height,
                8,
                (nuint)(width * 4),
                colorSpace,
                MacNative.CGImageAlphaPremultipliedFirst | MacNative.CGBitmapByteOrder32Little);
            if (context == IntPtr.Zero)
            {
                return false;
            }

            // 位图上下文以左下角为原点、按行从上到下存储：
            // 目的区域在内存中的顶行是 destY，换算到 CG 坐标为 height - destY - destHeight。
            var destCgY = height - destY - destHeight;
            MacNative.CGContextDrawImage(
                context,
                new CGRect { Origin = new CGPoint(destX, destCgY), Size = new CGSize(destWidth, destHeight) },
                crop);

            Marshal.Copy(buffer, pixels, 0, width * height * 4);

            // 缓冲区中越界的部分不被绘制，统一填 0（纯色无边缘，找图门控会剔除）。
            Array.Clear(gray, 0, width * height);

            // 位图格式为 BGRA（小端 + premultipliedFirst），按 BT.601 系数转灰度。
            var ox0 = Math.Max(0, destX);
            var oy0 = Math.Max(0, destY);
            var ox1 = Math.Min(width, destX + destWidth);
            var oy1 = Math.Min(height, destY + destHeight);
            for (var yy = oy0; yy < oy1; yy++)
            {
                var row = yy * width;
                for (var xx = ox0; xx < ox1; xx++)
                {
                    var i = row + xx;
                    var b = pixels[i * 4];
                    var g = pixels[i * 4 + 1];
                    var r = pixels[i * 4 + 2];
                    gray[i] = (byte)((r * 77 + g * 150 + b * 29) >> 8);
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels);
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
            if (context != IntPtr.Zero)
            {
                MacNative.CGContextRelease(context);
            }
            if (crop != IntPtr.Zero)
            {
                MacNative.CGImageRelease(crop);
            }
            if (colorSpace != IntPtr.Zero)
            {
                MacNative.CGColorSpaceRelease(colorSpace);
            }
            MacNative.CGImageRelease(image);
        }
    }
}
