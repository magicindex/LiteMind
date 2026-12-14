using System.Text.Json;
using LiteMind.Client.Core;
using Xunit;

namespace LiteMind.Client.Tests;

public sealed class StepExecutorHighPrecisionTests
{
    [Fact]
    public async Task HighPrecision_WhenMatchLooksWrong_PausesWithoutClickingOrUsingOriginalPoint()
    {
        var input = new FakeInputBackend();
        var confirmations = 0;
        var executor = CreateExecutor(input, new MatchResult(1033, 581, 20.0), (_, _, _) =>
        {
            confirmations++;
            return Task.FromResult(false);
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.RunAsync(CreateProject(), default));

        Assert.Equal(1, confirmations);
        Assert.Empty(input.Clicks);
        Assert.Contains("高精度阈值", error.Message);
    }

    [Fact]
    public async Task HighPrecision_WhenNoCandidate_PausesWithoutOriginalPointFallback()
    {
        var input = new FakeInputBackend();
        var confirmations = 0;
        var executor = CreateExecutor(input, null, (_, _, _) =>
        {
            confirmations++;
            return Task.FromResult(false);
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.RunAsync(CreateProject(), default));

        Assert.Equal(1, confirmations);
        Assert.Empty(input.Clicks);
        Assert.Contains("禁止原坐标兜底", error.Message);
    }

    [Fact]
    public async Task HighPrecision_WhenMatchIsConfident_UsesCorrectedPointWithoutConfirmation()
    {
        var input = new FakeInputBackend();
        var confirmations = 0;
        var executor = CreateExecutor(input, new MatchResult(1030, 548, 2.6), (_, _, _) =>
        {
            confirmations++;
            return Task.FromResult(false);
        });

        await executor.RunAsync(CreateProject(), default);

        Assert.Equal(0, confirmations);
        Assert.Equal([(1030, 548)], input.Clicks);
    }

    [Fact]
    public async Task HighPrecision_WhenUserConfirmsFindImageIssue_UsesOriginalPointAndContinues()
    {
        var input = new FakeInputBackend();
        var confirmations = 0;
        var logs = new List<string>();
        var executor = new StepExecutor(input, new FakeWindowLocator(), new FakeOverlay(), _ => null, logs.Add,
            matcher: new StubScreenMatcher(new MatchResult(1033, 581, 36.0)), findImagePositioning: true,
            onException: (_, _, _) =>
            {
                confirmations++;
                return Task.FromResult(true); // 用户点「继续任务」
            });

        await executor.RunAsync(CreateProject(), default);

        // 只暂停一次；继续后按录制坐标执行，不再使用低置信候选 (1033,581)。
        Assert.Equal(1, confirmations);
        Assert.Equal([(1030, 566)], input.Clicks);
        Assert.Contains(logs, line => line.Contains("不再找图校正", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NormalMode_WhenScoreWithinAcceptThreshold_UsesCorrectedPointWithoutConfirmation()
    {
        var input = new FakeInputBackend();
        var logs = new List<string>();
        var executor = new StepExecutor(input, new FakeWindowLocator(), new FakeOverlay(), _ => null, logs.Add,
            matcher: new StubScreenMatcher(new MatchResult(1033, 581, 28.0)), findImagePositioning: true);

        await executor.RunAsync(CreateProject(), default);

        Assert.Equal([(1033, 581)], input.Clicks);
        Assert.DoesNotContain(logs, line => line.Contains("等待人工判断", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HighPrecision_WhenTwoTargetsLookAlike_PausesForConfirmation()
    {
        var input = new FakeInputBackend();
        var confirmations = 0;
        var ambiguous = new MatchResult(1035, 570, 3.0, 1.0, true, 1100, 780, 4.5);
        var executor = CreateExecutor(input, ambiguous, (_, _, _) =>
        {
            confirmations++;
            return Task.FromResult(false);
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.RunAsync(CreateProject(), default));

        Assert.Equal(1, confirmations);
        Assert.Empty(input.Clicks);
        Assert.Contains("多个相似目标", error.Message);
    }

    [Fact]
    public async Task NormalMode_WhenMatchExceedsLegacyThreshold_UsesOriginalPointFallback()
    {
        var input = new FakeInputBackend();
        var logs = new List<string>();
        var executor = new StepExecutor(input, new FakeWindowLocator(), new FakeOverlay(), _ => null, logs.Add,
            matcher: new StubScreenMatcher(new MatchResult(1033, 581, 50.0)), findImagePositioning: true);

        await executor.RunAsync(CreateProject(), default);

        Assert.Equal([(1030, 566)], input.Clicks);
        Assert.Contains(logs, line => line.Contains("使用原坐标", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FindImage_RepeatedStep_SearchesFromPreviousHitPoint()
    {
        var input = new FakeInputBackend();
        var matcher = new TrackingScreenMatcher();
        var step = CreateClickStep();
        // 同一张卡连续执行两次：模拟表格逐行点击（第一行处理完消失，第二行上移）。
        var project = new ProjectDoc { Name = "表格逐行", Steps = [step, step] };
        var executor = new StepExecutor(input, new FakeWindowLocator(), new FakeOverlay(), _ => null, _ => { },
            matcher: matcher, findImagePositioning: true);

        await executor.RunAsync(project, default);

        Assert.Equal(2, matcher.Centers.Count);
        Assert.Equal((1030, 566), matcher.Centers[0]);
        // 第二次搜索中心应是上一次的命中点，而不是已经失效的录制坐标。
        Assert.Equal((1032, 568), matcher.Centers[1]);
        Assert.Equal([(1032, 568), (1034, 570)], input.Clicks);
    }

    [Fact]
    public async Task FindImage_WhenAnchorMisses_FallsBackToRecordedPoint()
    {
        var input = new FakeInputBackend();
        var matcher = new AnchorMissingMatcher();
        var step = CreateClickStep();
        var project = new ProjectDoc { Name = "表格逐行", Steps = [step, step] };
        var executor = new StepExecutor(input, new FakeWindowLocator(), new FakeOverlay(), _ => null, _ => { },
            matcher: matcher, findImagePositioning: true);

        await executor.RunAsync(project, default);

        // 锚点 (1032,568) 处返回 null → 回退录制坐标 (1030,566) 再搜，仍然命中 (1032,568)。
        Assert.Equal(3, matcher.Centers.Count);
        Assert.Equal((1032, 568), matcher.Centers[1]);
        Assert.Equal((1030, 566), matcher.Centers[2]);
        Assert.Equal([(1032, 568), (1032, 568)], input.Clicks);
    }

    private static StepDoc CreateClickStep()
    {
        return new StepDoc
        {
            Id = "step-1",
            Type = "click",
            Name = "点击左键",
            Locator = new LocatorDoc { Absolute = new AbsoluteDoc { X = 1030, Y = 566 } },
            Params = new Dictionary<string, JsonElement>
            {
                ["button"] = JsonSerializer.SerializeToElement("left"),
                ["clicks"] = JsonSerializer.SerializeToElement(1),
                ["findImage"] = JsonSerializer.SerializeToElement(true),
                ["template"] = JsonSerializer.SerializeToElement(Convert.ToBase64String(new byte[] { 0, 255, 20, 30 })),
                ["templateW"] = JsonSerializer.SerializeToElement(2),
                ["templateH"] = JsonSerializer.SerializeToElement(2)
            },
            Timing = new TimingDoc { AfterMs = 0 }
        };
    }

    private static StepExecutor CreateExecutor(FakeInputBackend input, MatchResult? match, StepExceptionHandler onException)
    {
        return new StepExecutor(input, new FakeWindowLocator(), new FakeOverlay(), _ => null, _ => { },
            matcher: new StubScreenMatcher(match), findImagePositioning: true, onException: onException);
    }

    private static ProjectDoc CreateProject()
    {
        return new ProjectDoc { Name = "高精度找图测试", Steps = [CreateClickStep()] };
    }

    private sealed class StubScreenMatcher(MatchResult? result) : IScreenMatcher
    {
        public MatchResult? Match(byte[] template, int templateWidth, int templateHeight, int centerX, int centerY, int radius)
            => result;
    }

    /// <summary>记录每次搜索中心，并总在中心右下方 2px 处返回命中。</summary>
    private sealed class TrackingScreenMatcher : IScreenMatcher
    {
        public List<(int X, int Y)> Centers { get; } = new();

        public MatchResult? Match(byte[] template, int templateWidth, int templateHeight, int centerX, int centerY, int radius)
        {
            Centers.Add((centerX, centerY));
            return new MatchResult(centerX + 2, centerY + 2, 1.0);
        }
    }

    /// <summary>锚点位置（1032,568）故意找不到目标，用于验证会回退到录制坐标。</summary>
    private sealed class AnchorMissingMatcher : IScreenMatcher
    {
        public List<(int X, int Y)> Centers { get; } = new();

        public MatchResult? Match(byte[] template, int templateWidth, int templateHeight, int centerX, int centerY, int radius)
        {
            Centers.Add((centerX, centerY));
            return centerX == 1032 ? null : new MatchResult(centerX + 2, centerY + 2, 1.0);
        }
    }

    private sealed class FakeWindowLocator : IWindowLocator
    {
        public WindowInfo? Find(WindowQuery query) => null;
    }

    private sealed class FakeOverlay : ICountdownOverlay
    {
        public Task ShowAsync(int x, int y, int delayMs, CancellationToken ct) => Task.CompletedTask;
        public Task ShowClickAsync(int x, int y, CancellationToken ct) => Task.CompletedTask;
        public void BeginDragVisual(int x, int y) { }
        public void EndDragVisual() { }
        public void BeginCursorArrow() { }
        public void EndCursorArrow() { }
        public void ShowKeyHint(string text, KeyHintStyle style = KeyHintStyle.Capsule,
            KeyHintPosition position = KeyHintPosition.CenterBottom, int durationMs = 900) { }
    }

    private sealed class FakeInputBackend : IInputBackend
    {
        private int _x;
        private int _y;

        public List<(int X, int Y)> Clicks { get; } = new();

        public void MoveTo(int x, int y) => (_x, _y) = (x, y);

        public (int X, int Y) GetCursorPosition() => (_x, _y);

        public void Click(string button, int clicks) => Clicks.Add((_x, _y));

        public void Drag(IReadOnlyList<(int X, int Y)> points, int durationMs, string button) { }

        public void KeyCombo(IReadOnlyList<string> keys) { }

        public void SendText(string text) { }

        public void SetClipboardText(string text) { }

        public string? GetClipboardText() => null;
    }
}
