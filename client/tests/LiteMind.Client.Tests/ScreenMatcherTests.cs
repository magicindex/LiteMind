using LiteMind.Client.App.Platform;
using LiteMind.Client.Core;
using Xunit;

namespace LiteMind.Client.Tests;

public sealed class ScreenMatcherTests
{
    [Fact]
    public void Match_FindsTemplateAtRecordedPosition()
    {
        const int tw = 24;
        const int th = 16;
        var screen = new FakeScreen(400, 300);
        var pattern = Texture(240, 200);
        screen.Draw(60, 50, pattern, 240, 200);
        var template = Cut(pattern, 240, tw, th, 40, 30);

        var hit = screen.Matcher().Match(template, tw, th, 60 + 40 + tw / 2, 50 + 30 + th / 2, 40);

        Assert.NotNull(hit);
        Assert.Equal(60 + 40 + tw / 2, hit.X);
        Assert.Equal(50 + 30 + th / 2, hit.Y);
        Assert.True(hit.Score < 1.0, $"完全相同的模板分数应接近 0，实际 {hit.Score:0.0}");
        Assert.Equal(1.0, hit.Scale);
        Assert.False(hit.Ambiguous);
    }

    [Fact]
    public void Match_IsRobustToBrightnessAndContrastShift()
    {
        // 录制时是原样灰度；回放时窗口非激活 / 主题变化导致整块变暗、对比度降低。
        const int tw = 24;
        const int th = 16;
        var screen = new FakeScreen(400, 300);
        var raw = Texture(240, 200);
        var template = Cut(raw, 240, tw, th, 40, 30);
        var shifted = new byte[raw.Length];
        for (var i = 0; i < raw.Length; i++)
        {
            // 对比度 0.7 + 亮度 +50：MAE 会明显变大，ZNCC 几乎不变。
            shifted[i] = (byte)Math.Clamp((int)Math.Round(raw[i] * 0.7 + 50), 0, 255);
        }
        screen.Draw(60, 50, shifted, 240, 200);

        var hit = screen.Matcher().Match(template, tw, th, 60 + 40 + tw / 2, 50 + 30 + th / 2, 40);

        Assert.NotNull(hit);
        Assert.Equal(60 + 40 + tw / 2, hit.X);
        Assert.Equal(50 + 30 + th / 2, hit.Y);
        Assert.True(hit.Score < 6.0, $"亮度/对比度变化不应影响匹配，实际分数 {hit.Score:0.0}");
    }

    [Fact]
    public void Match_FlagsAmbiguousWhenTwoIdenticalTargetsExist()
    {
        const int tw = 24;
        const int th = 16;
        var screen = new FakeScreen(400, 400);
        var pattern = Texture(240, 260);
        screen.Draw(60, 50, pattern, 240, 260);
        var template = Cut(pattern, 240, tw, th, 40, 30);
        // 把同样的按钮内容贴到相距 90px 的另一个位置，模拟列表里一列相同按钮。
        screen.Draw(60 + 40, 50 + 30 + 90, template, tw, th);

        var hit = screen.Matcher().Match(template, tw, th, 60 + 40 + tw / 2, 50 + 30 + th / 2, 120);

        Assert.NotNull(hit);
        Assert.True(hit.Ambiguous, $"两个完全相同的候选应标记为歧义，实际分数 {hit.Score:0.0}");
        Assert.True(hit.SecondScore <= hit.Score + 4.0, $"第二候选分数 {hit.SecondScore:0.0}");
    }

    [Fact]
    public void Match_PrefersNearbyCandidateOverDistantIdenticalOne()
    {
        const int tw = 24;
        const int th = 16;
        var screen = new FakeScreen(400, 300);
        var pattern = Texture(240, 200);
        screen.Draw(60, 50, pattern, 240, 200);
        var template = Cut(pattern, 240, tw, th, 100, 100);
        // 远处放一份完全一样的：两个候选分数都接近 0，靠距离先验必须选近的那个。
        screen.Draw(60, 20, template, tw, th);

        var hit = screen.Matcher().Match(template, tw, th, 60 + 100 + tw / 2, 50 + 100 + th / 2, 90);

        Assert.NotNull(hit);
        Assert.True(
            Math.Abs(hit.X - (60 + 100 + tw / 2)) <= 2 && Math.Abs(hit.Y - (50 + 100 + th / 2)) <= 2,
            $"应命中录制点附近的候选，实际 ({hit.X},{hit.Y})，分数 {hit.Score:0.0}");
    }

    [Fact]
    public void Match_FindsTargetWhenUiIsSlightlyScaled()
    {
        const int tw = 40;
        const int th = 24;
        var screen = new FakeScreen(400, 300);
        var pattern = Texture(240, 200);
        screen.Draw(60, 50, pattern, 240, 200);
        var template = Cut(pattern, 240, tw, th, 80, 90);
        // 目标区域换成 1.1 倍放大的同一图案，模拟系统缩放比例变化。
        var scaledWidth = (int)Math.Round(tw * 1.1);
        var scaledHeight = (int)Math.Round(th * 1.1);
        var scaled = new byte[scaledWidth * scaledHeight];
        for (var y = 0; y < scaledHeight; y++)
        {
            for (var x = 0; x < scaledWidth; x++)
            {
                var sx = Math.Min(tw - 1, (int)(x / 1.1));
                var sy = Math.Min(th - 1, (int)(y / 1.1));
                scaled[y * scaledWidth + x] = template[sy * tw + sx];
            }
        }
        screen.Draw(60 + 80, 50 + 90, scaled, scaledWidth, scaledHeight);

        var hit = screen.Matcher().Match(template, tw, th, 60 + 80 + tw / 2, 50 + 90 + th / 2, 40);

        Assert.NotNull(hit);
        Assert.True(
            Math.Abs(hit.X - (60 + 80 + tw / 2)) <= 10 && Math.Abs(hit.Y - (50 + 90 + th / 2)) <= 10,
            $"缩放 1.1 时应在录制点附近命中，实际 ({hit.X},{hit.Y})，分数 {hit.Score:0.0}，尺度 {hit.Scale:0.00}");
    }

    [Fact]
    public void Match_PrefersSameColumnCandidateOverSameRowCandidate()
    {
        const int tw = 24;
        const int th = 16;
        const int centerX = 200;
        const int centerY = 200;
        var screen = new FakeScreen(500, 500);
        var template = Texture(tw, th);
        // 同列下移 80px（表格行上移的场景）与同行右移 100px（别的列）各放一份完全相同的。
        screen.Draw(centerX - tw / 2, centerY - th / 2 + 80, template, tw, th);
        screen.Draw(centerX - tw / 2 + 100, centerY - th / 2, template, tw, th);

        var hit = screen.Matcher().Match(template, tw, th, centerX, centerY, 120);

        Assert.NotNull(hit);
        Assert.True(hit.Y > centerY, $"同列（纵向偏移）的候选应优先于别的列，实际 ({hit.X},{hit.Y})");
        Assert.Equal(centerX, hit.X);
    }

    [Fact]
    public void Match_FlatTemplate_ReturnsNullBeforeCapturingScreen()
    {
        var captured = false;
        var matcher = new ScreenMatcher((x, y, width, height, gray) =>
        {
            captured = true;
            return true;
        });

        var result = matcher.Match(new byte[8 * 8], 8, 8, 100, 100, 10);

        Assert.Null(result);
        Assert.False(captured);
    }

    [Fact]
    public void Match_ReusesGrayBufferAcrossSmallerSearchesWithoutStaleResults()
    {
        var receivedBuffers = new List<byte[]>();
        var matcher = new ScreenMatcher((x, y, width, height, gray) =>
        {
            receivedBuffers.Add(gray);
            var area = Texture(width, height);
            Array.Copy(area, gray, area.Length);
            return true;
        });
        var template = Texture(24, 16);

        matcher.Match(template, 24, 16, 100, 100, 40);
        matcher.Match(template, 24, 16, 100, 100, 20);

        Assert.Equal(2, receivedBuffers.Count);
        Assert.Same(receivedBuffers[0], receivedBuffers[1]);
    }

    /// <summary>生成确定性的非重复灰度纹理：重复图案会制造大量等价候选，掩盖真实排名。</summary>
    private static byte[] Texture(int width, int height)
    {
        var data = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var h = (uint)(x * 374761393 + y * 668265263);
                h = (h ^ (h >> 13)) * 1274126177;
                var noise = (h >> 24) & 0xFF;
                // 叠一个从左到右的缓变梯度，避免整幅图纯噪声不真实。
                var gradient = width > 1 ? x * 120 / (width - 1) : 0;
                data[y * width + x] = (byte)Math.Clamp((noise * 3 + gradient) / 4, 0, 255);
            }
        }
        return data;
    }

    private static byte[] Cut(byte[] area, int areaWidth, int tw, int th, int ox, int oy)
    {
        var template = new byte[tw * th];
        for (var row = 0; row < th; row++)
        {
            Array.Copy(area, (oy + row) * areaWidth + ox, template, row * tw, tw);
        }
        return template;
    }

    /// <summary>虚拟屏幕：截屏从整幅灰度图上裁剪，越界补 0，行为与真实平台一致。</summary>
    private sealed class FakeScreen
    {
        private readonly byte[] _pixels;
        private readonly int _width;
        private readonly int _height;

        public FakeScreen(int width, int height)
        {
            _width = width;
            _height = height;
            _pixels = new byte[width * height];
        }

        public void Draw(int x, int y, byte[] data, int width, int height)
        {
            for (var row = 0; row < height; row++)
            {
                for (var col = 0; col < width; col++)
                {
                    var px = x + col;
                    var py = y + row;
                    if (px < 0 || px >= _width || py < 0 || py >= _height)
                    {
                        continue;
                    }
                    _pixels[py * _width + px] = data[row * width + col];
                }
            }
        }

        public ScreenMatcher Matcher() => new((x, y, width, height, gray) =>
        {
            for (var row = 0; row < height; row++)
            {
                for (var col = 0; col < width; col++)
                {
                    var px = x + col;
                    var py = y + row;
                    gray[row * width + col] = px >= 0 && px < _width && py >= 0 && py < _height
                        ? _pixels[py * _width + px]
                        : (byte)0;
                }
            }
            return true;
        });
    }
}
