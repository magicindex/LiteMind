param(
    [string]$OutDir = 'd:\弱机智能\LiteMind\design\icons\concepts'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$source = @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

public static class LiteMindConcepts
{
    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        float d = r * 2;
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static Pen Stroke(Color c, float w)
    {
        var p = new Pen(c, w);
        p.StartCap = LineCap.Round;
        p.EndCap = LineCap.Round;
        p.LineJoin = LineJoin.Round;
        return p;
    }

    private static void Tile(Graphics g, int size, float s)
    {
        using (var path = RoundedRect(0, 0, size, size, 58 * s))
        using (var bg = new SolidBrush(Color.FromArgb(255, 234, 88, 12)))
        {
            g.FillPath(bg, path);
        }
    }

    // 方案 1：会感知的小智能体（本体 + 单眼 + 天线 + 轨道）
    public static void RenderBody(string file, int size)
    {
        float s = size / 256f;
        using (var bmp = new Bitmap(size, size))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                Tile(g, size, s);

                var state = g.Save();
                g.TranslateTransform(128 * s, 128 * s);
                g.RotateTransform(-16);
                using (var pen = Stroke(Color.FromArgb(220, 253, 186, 116), 8 * s))
                {
                    g.DrawArc(pen, -104 * s, -70 * s, 208 * s, 140 * s, 160, 235);
                }
                g.Restore(state);

                using (var white = new SolidBrush(Color.White))
                {
                    // 双臂
                    using (var armL = RoundedRect(50 * s, 118 * s, 18 * s, 30 * s, 9 * s))
                    using (var armR = RoundedRect(188 * s, 118 * s, 18 * s, 30 * s, 9 * s))
                    {
                        g.FillPath(white, armL);
                        g.FillPath(white, armR);
                    }

                    // 天线
                    using (var pen = Stroke(Color.White, 6 * s))
                    {
                        g.DrawLine(pen, 128 * s, 94 * s, 128 * s, 72 * s);
                    }
                    using (var ant = new SolidBrush(Color.FromArgb(255, 253, 186, 116)))
                    {
                        g.FillEllipse(ant, 119 * s, 60 * s, 18 * s, 18 * s);
                    }

                    // 本体
                    using (var body = RoundedRect(68 * s, 92 * s, 120 * s, 84 * s, 26 * s))
                    {
                        g.FillPath(white, body);
                    }
                }

                // 单眼传感器
                using (var eye = new SolidBrush(Color.FromArgb(255, 234, 88, 12)))
                {
                    g.FillEllipse(eye, 110 * s, 116 * s, 36 * s, 36 * s);
                }
                using (var glint = new SolidBrush(Color.White))
                {
                    g.FillEllipse(glint, 120 * s, 122 * s, 9 * s, 9 * s);
                }
            }
            bmp.Save(file, ImageFormat.Png);
        }
    }

    // 方案 2：聚焦单一任务的弱 AI（感知环 + 聚焦光束 + 目标）
    public static void RenderBeam(string file, int size)
    {
        float s = size / 256f;
        using (var bmp = new Bitmap(size, size))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                Tile(g, size, s);

                // 感知环
                using (var ring = new SolidBrush(Color.White))
                {
                    g.FillEllipse(ring, 48 * s, 60 * s, 72 * s, 72 * s);
                }
                using (var hole = new SolidBrush(Color.FromArgb(255, 234, 88, 12)))
                {
                    g.FillEllipse(hole, 72 * s, 84 * s, 24 * s, 24 * s);
                }

                // 聚焦光束
                var beam = new[]
                {
                    new PointF(102 * s, 104 * s),
                    new PointF(196 * s, 138 * s),
                    new PointF(196 * s, 172 * s),
                    new PointF(102 * s, 136 * s)
                };
                using (var light = new SolidBrush(Color.FromArgb(105, 255, 255, 255)))
                {
                    g.FillPolygon(light, beam);
                }

                // 目标方块
                using (var target = RoundedRect(170 * s, 150 * s, 44 * s, 44 * s, 11 * s))
                using (var white = new SolidBrush(Color.White))
                {
                    g.FillPath(white, target);
                }
                using (var dot = new SolidBrush(Color.FromArgb(255, 234, 88, 12)))
                {
                    g.FillEllipse(dot, 186 * s, 166 * s, 12 * s, 12 * s);
                }
            }
            bmp.Save(file, ImageFormat.Png);
        }
    }

    // 方案 3：跑在芯片上的智能体（弱 AI 工具 + 神经电路 + 轨道）
    public static void RenderChip(string file, int size)
    {
        float s = size / 256f;
        using (var bmp = new Bitmap(size, size))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                Tile(g, size, s);

                using (var dot = new SolidBrush(Color.FromArgb(255, 253, 186, 116)))
                {
                    g.FillEllipse(dot, 196 * s, 56 * s, 18 * s, 18 * s);
                }

                // 引脚
                using (var pin = new SolidBrush(Color.White))
                {
                    for (int i = 0; i < 3; i++)
                    {
                        float y = (92 + i * 30) * s;
                        g.FillRectangle(pin, 50 * s, y, 20 * s, 9 * s);
                        g.FillRectangle(pin, 186 * s, y, 20 * s, 9 * s);
                    }
                }

                // 芯片本体
                using (var body = RoundedRect(66 * s, 66 * s, 124 * s, 124 * s, 22 * s))
                using (var white = new SolidBrush(Color.White))
                {
                    g.FillPath(white, body);
                }

                // 神经电路
                var c = new PointF(128 * s, 128 * s);
                var pads = new[]
                {
                    new PointF(100 * s, 100 * s),
                    new PointF(156 * s, 100 * s),
                    new PointF(100 * s, 156 * s),
                    new PointF(156 * s, 156 * s)
                };
                using (var pen = Stroke(Color.FromArgb(255, 234, 88, 12), 6 * s))
                {
                    foreach (var p in pads) g.DrawLine(pen, c, p);
                }
                using (var fill = new SolidBrush(Color.FromArgb(255, 234, 88, 12)))
                {
                    foreach (var p in pads) g.FillEllipse(fill, p.X - 6 * s, p.Y - 6 * s, 12 * s, 12 * s);
                    g.FillEllipse(fill, c.X - 11 * s, c.Y - 11 * s, 22 * s, 22 * s);
                }
            }
            bmp.Save(file, ImageFormat.Png);
        }
    }
}
'@

Add-Type -TypeDefinition $source -ReferencedAssemblies System.Drawing

if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Path $OutDir | Out-Null }

[LiteMindConcepts]::RenderBody((Join-Path $OutDir 'body-256.png'), 256)
[LiteMindConcepts]::RenderBody((Join-Path $OutDir 'body-64.png'), 64)
[LiteMindConcepts]::RenderBeam((Join-Path $OutDir 'beam-256.png'), 256)
[LiteMindConcepts]::RenderBeam((Join-Path $OutDir 'beam-64.png'), 64)
[LiteMindConcepts]::RenderChip((Join-Path $OutDir 'chip-256.png'), 256)
[LiteMindConcepts]::RenderChip((Join-Path $OutDir 'chip-64.png'), 64)

Write-Output 'concept icons written'
