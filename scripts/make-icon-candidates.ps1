param(
    [string]$OutDir = 'd:\弱机智能\LiteMind\design\icons'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$source = @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

public static class LiteMindIconCandidates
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

    private static void Tile(Graphics g, int size, float s)
    {
        using (var tile = RoundedRect(0, 0, size, size, 58 * s))
        using (var bg = new SolidBrush(Color.FromArgb(255, 11, 122, 75)))
        {
            g.FillPath(bg, tile);
        }
    }

    private static Pen Stroke(Color color, float width)
    {
        var pen = new Pen(color, width);
        pen.StartCap = LineCap.Round;
        pen.EndCap = LineCap.Round;
        pen.LineJoin = LineJoin.Round;
        return pen;
    }

    private static void Orbit(Graphics g, float s, float start, float sweep)
    {
        var state = g.Save();
        g.TranslateTransform(128 * s, 128 * s);
        g.RotateTransform(-18);
        using (var pen = Stroke(Color.FromArgb(235, 155, 242, 196), 9 * s))
        {
            g.DrawArc(pen, -100 * s, -66 * s, 200 * s, 132 * s, start, sweep);
        }
        g.Restore(state);
    }

    // A：轻量智能核心 + 智能体轨道
    public static void RenderCore(string file, int size)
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

                Orbit(g, s, 152, 250);

                // 轨道上的智能体节点
                using (var dot = new SolidBrush(Color.FromArgb(255, 155, 242, 196)))
                {
                    g.FillEllipse(dot, 190 * s, 92 * s, 22 * s, 22 * s);
                }

                // 白色核心
                using (var core = new SolidBrush(Color.White))
                {
                    g.FillEllipse(core, 76 * s, 76 * s, 104 * s, 104 * s);
                }

                // 核心内的三节点神经网络
                var a = new PointF(128 * s, 102 * s);
                var b = new PointF(104 * s, 148 * s);
                var c = new PointF(152 * s, 148 * s);
                using (var pen = Stroke(Color.FromArgb(255, 11, 122, 75), 7 * s))
                {
                    g.DrawLine(pen, a, b);
                    g.DrawLine(pen, b, c);
                    g.DrawLine(pen, c, a);
                }
                using (var node = new SolidBrush(Color.FromArgb(255, 11, 122, 75)))
                {
                    g.FillEllipse(node, a.X - 9 * s, a.Y - 9 * s, 18 * s, 18 * s);
                    g.FillEllipse(node, b.X - 8 * s, b.Y - 8 * s, 16 * s, 16 * s);
                    g.FillEllipse(node, c.X - 8 * s, c.Y - 8 * s, 16 * s, 16 * s);
                }
            }
            bmp.Save(file, ImageFormat.Png);
        }
    }

    // B：智能体本体（胶囊）+ 感知信号波形 + 轨道
    public static void RenderAgent(string file, int size)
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

                Orbit(g, s, 200, 300);

                using (var dot = new SolidBrush(Color.FromArgb(255, 155, 242, 196)))
                {
                    g.FillEllipse(dot, 196 * s, 66 * s, 20 * s, 20 * s);
                }

                // 白色智能体本体
                using (var body = RoundedRect(62 * s, 88 * s, 132 * s, 92 * s, 30 * s))
                using (var fill = new SolidBrush(Color.White))
                {
                    g.FillPath(fill, body);
                }

                // 内部感知波形
                var pts = new[]
                {
                    new PointF(80 * s, 134 * s),
                    new PointF(96 * s, 134 * s),
                    new PointF(106 * s, 118 * s),
                    new PointF(118 * s, 150 * s),
                    new PointF(130 * s, 124 * s),
                    new PointF(142 * s, 142 * s),
                    new PointF(152 * s, 134 * s),
                    new PointF(176 * s, 134 * s)
                };
                using (var pen = Stroke(Color.FromArgb(255, 11, 122, 75), 8 * s))
                {
                    g.DrawLines(pen, pts);
                }
            }
            bmp.Save(file, ImageFormat.Png);
        }
    }
}
'@

Add-Type -TypeDefinition $source -ReferencedAssemblies System.Drawing

if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Path $OutDir | Out-Null }

[LiteMindIconCandidates]::RenderCore((Join-Path $OutDir 'A-core-256.png'), 256)
[LiteMindIconCandidates]::RenderCore((Join-Path $OutDir 'A-core-64.png'), 64)
[LiteMindIconCandidates]::RenderAgent((Join-Path $OutDir 'B-agent-256.png'), 256)
[LiteMindIconCandidates]::RenderAgent((Join-Path $OutDir 'B-agent-64.png'), 64)

Write-Output 'candidates written'
