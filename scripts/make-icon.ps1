param(
    [string]$Root = 'd:\弱机智能\LiteMind\packaging\litemind'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$source = @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

public static class LiteMindIcon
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

    private static Pen Stroke(Color color, float width)
    {
        var pen = new Pen(color, width);
        pen.StartCap = LineCap.Round;
        pen.EndCap = LineCap.Round;
        pen.LineJoin = LineJoin.Round;
        return pen;
    }

    public static void Render(string file, int size)
    {
        float s = size / 256f;
        using (var bmp = new Bitmap(size, size))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                using (var tile = RoundedRect(0, 0, size, size, 58 * s))
                using (var bg = new SolidBrush(Color.FromArgb(255, 234, 88, 12)))
                {
                    g.FillPath(bg, tile);
                }

                // 智能体轨道
                var state = g.Save();
                g.TranslateTransform(128 * s, 128 * s);
                g.RotateTransform(-18);
                using (var pen = Stroke(Color.FromArgb(235, 253, 186, 116), 9 * s))
                {
                    g.DrawArc(pen, -100 * s, -66 * s, 200 * s, 132 * s, 152, 250);
                }
                g.Restore(state);

                // 轨道节点
                using (var dot = new SolidBrush(Color.FromArgb(255, 253, 186, 116)))
                {
                    g.FillEllipse(dot, 190 * s, 92 * s, 22 * s, 22 * s);
                }

                // 白色轻量核心
                using (var core = new SolidBrush(Color.White))
                {
                    g.FillEllipse(core, 76 * s, 76 * s, 104 * s, 104 * s);
                }

                // 三节点神经网络
                var a = new PointF(128 * s, 102 * s);
                var b = new PointF(104 * s, 148 * s);
                var c = new PointF(152 * s, 148 * s);
                using (var pen = Stroke(Color.FromArgb(255, 234, 88, 12), 7 * s))
                {
                    g.DrawLine(pen, a, b);
                    g.DrawLine(pen, b, c);
                    g.DrawLine(pen, c, a);
                }
                using (var node = new SolidBrush(Color.FromArgb(255, 234, 88, 12)))
                {
                    g.FillEllipse(node, a.X - 9 * s, a.Y - 9 * s, 18 * s, 18 * s);
                    g.FillEllipse(node, b.X - 8 * s, b.Y - 8 * s, 16 * s, 16 * s);
                    g.FillEllipse(node, c.X - 8 * s, c.Y - 8 * s, 16 * s, 16 * s);
                }
            }
            bmp.Save(file, ImageFormat.Png);
        }
    }
}
'@

Add-Type -TypeDefinition $source -ReferencedAssemblies System.Drawing

$dirs = @($Root, (Join-Path $Root 'app\ui\images'))
foreach ($dir in $dirs) {
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
}

[LiteMindIcon]::Render((Join-Path $Root 'ICON_256.PNG'), 256)
[LiteMindIcon]::Render((Join-Path $Root 'ICON.PNG'), 64)
[LiteMindIcon]::Render((Join-Path $Root 'app\ui\images\icon_256.png'), 256)
[LiteMindIcon]::Render((Join-Path $Root 'app\ui\images\icon_64.png'), 64)

Write-Output 'icons written'
