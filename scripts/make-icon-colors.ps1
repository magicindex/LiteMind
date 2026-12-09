param(
    [string]$OutDir = 'd:\弱机智能\LiteMind\design\icons\colors'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$source = @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

public static class LiteMindIconColors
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

    public static void Render(string file, int size, string tileHex, string orbitHex)
    {
        float s = size / 256f;
        Color tileColor = ColorTranslator.FromHtml(tileHex);
        Color orbitColor = ColorTranslator.FromHtml(orbitHex);
        using (var bmp = new Bitmap(size, size))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                using (var tile = RoundedRect(0, 0, size, size, 58 * s))
                using (var bg = new SolidBrush(tileColor))
                {
                    g.FillPath(bg, tile);
                }

                var state = g.Save();
                g.TranslateTransform(128 * s, 128 * s);
                g.RotateTransform(-18);
                using (var pen = Stroke(orbitColor, 9 * s))
                {
                    g.DrawArc(pen, -100 * s, -66 * s, 200 * s, 132 * s, 152, 250);
                }
                g.Restore(state);

                using (var dot = new SolidBrush(orbitColor))
                {
                    g.FillEllipse(dot, 190 * s, 92 * s, 22 * s, 22 * s);
                }

                using (var core = new SolidBrush(Color.White))
                {
                    g.FillEllipse(core, 76 * s, 76 * s, 104 * s, 104 * s);
                }

                var a = new PointF(128 * s, 102 * s);
                var b = new PointF(104 * s, 148 * s);
                var c = new PointF(152 * s, 148 * s);
                using (var pen = Stroke(tileColor, 7 * s))
                {
                    g.DrawLine(pen, a, b);
                    g.DrawLine(pen, b, c);
                    g.DrawLine(pen, c, a);
                }
                using (var node = new SolidBrush(tileColor))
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

if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Path $OutDir | Out-Null }

$variants = @(
    @{ Name = 'blue';    Tile = '#1D4ED8'; Orbit = '#93C5FD' },
    @{ Name = 'violet';  Tile = '#6D28D9'; Orbit = '#C4B5FD' },
    @{ Name = 'graphite'; Tile = '#111827'; Orbit = '#5EEAD4' },
    @{ Name = 'amber';   Tile = '#EA580C'; Orbit = '#FDBA74' }
)

foreach ($v in $variants) {
    [LiteMindIconColors]::Render((Join-Path $OutDir ($v.Name + '-256.png')), 256, $v.Tile, $v.Orbit)
    [LiteMindIconColors]::Render((Join-Path $OutDir ($v.Name + '-64.png')), 64, $v.Tile, $v.Orbit)
}

Write-Output 'color variants written'
