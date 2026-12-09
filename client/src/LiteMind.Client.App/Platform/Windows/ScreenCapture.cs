using System;

namespace LiteMind.Client.App.Platform.Windows;

/// <summary>用 GDI 截取屏幕区域并转成灰度像素，用于按钮找图。</summary>
internal static class ScreenCapture
{
    public static byte[]? CaptureGray(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var screenDc = Win32.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }
        var memDc = Win32.CreateCompatibleDC(screenDc);
        var bitmap = Win32.CreateCompatibleBitmap(screenDc, width, height);
        var old = Win32.SelectObject(memDc, bitmap);
        try
        {
            if (!Win32.BitBlt(memDc, 0, 0, width, height, screenDc, x, y, Win32.SRCCOPY))
            {
                return null;
            }

            var info = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            var buffer = new byte[width * height * 4];
            if (Win32.GetDIBits(memDc, bitmap, 0, (uint)height, buffer, ref info, 0) == 0)
            {
                return null;
            }

            var gray = new byte[width * height];
            for (var i = 0; i < gray.Length; i++)
            {
                var b = buffer[i * 4];
                var g = buffer[i * 4 + 1];
                var r = buffer[i * 4 + 2];
                gray[i] = (byte)((r * 77 + g * 150 + b * 29) >> 8);
            }
            return gray;
        }
        finally
        {
            Win32.SelectObject(memDc, old);
            Win32.DeleteObject(bitmap);
            Win32.DeleteDC(memDc);
            Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
