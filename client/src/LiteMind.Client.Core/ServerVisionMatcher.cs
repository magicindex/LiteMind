using System;
using System.Threading;
using System.Threading.Tasks;

namespace LiteMind.Client.Core;

/// <summary>
/// 服务端兜底找图装饰器：包装本地 IScreenMatcher，先本地 ZNCC 算一次；
/// 本地返回 null 或 Score 超过可接受阈值时，把「搜索区灰度图 + 参考图」发到服务端重算兜底。
/// 服务端不可达或返回 found=false 时静默返回本地结果（或 null），不阻断执行。
///
/// 为什么用同步签名：StepExecutor 通过 IScreenMatcher.Match 调用，且已经在 Task.Run 里执行；
/// 装饰器内部用 .GetAwaiter().GetResult() 同步等待服务端响应，避免改动执行器签名。
/// </summary>
public sealed class ServerVisionMatcher : IScreenMatcher
{
    /// <summary>本地 Score 超过该值即认为不可信，触发服务端兜底（与 StepExecutor 的 32 阈值一致）。</summary>
    private const double LocalRetryThreshold = 32.0;

    private readonly IScreenMatcher _local;
    private readonly ServerClient _server;
    /// <summary>抓搜索区灰度图的回调（复用平台 CaptureGray）：把 (x,y,w,h) 区域抓成灰度写入 buffer。</summary>
    private readonly Func<int, int, int, int, byte[], bool> _captureGray;
    private readonly Action<string> _log;

    public ServerVisionMatcher(IScreenMatcher local, ServerClient server,
        Func<int, int, int, int, byte[], bool> captureGray, Action<string> log)
    {
        _local = local;
        _server = server;
        _captureGray = captureGray;
        _log = log;
    }

    public MatchResult? Match(byte[] template, int templateWidth, int templateHeight, int centerX, int centerY, int radius)
    {
        // 1) 本地先算一次。
        var localHit = _local.Match(template, templateWidth, templateHeight, centerX, centerY, radius);
        var localReliable = localHit != null && localHit.Score <= LocalRetryThreshold;
        if (localReliable)
        {
            return localHit;
        }

        // 2) 本地不可信（null 或 Score>32）：抓搜索区灰度图发服务端兜底。
        var areaLeft = centerX - templateWidth / 2 - radius;
        var areaTop = centerY - templateHeight / 2 - radius;
        var areaWidth = templateWidth + radius * 2;
        var areaHeight = templateHeight + radius * 2;
        if (areaWidth <= 0 || areaHeight <= 0)
        {
            return localHit;
        }
        var area = new byte[areaWidth * areaHeight];
        if (!_captureGray(areaLeft, areaTop, areaWidth, areaHeight, area))
        {
            // 抓屏失败：无法兜底，返回本地结果（可能是 null，由调用方回退原坐标）。
            return localHit;
        }

        try
        {
            var serverHit = _server.VisionMatchAsync(
                area, areaWidth, areaHeight,
                template, templateWidth, templateHeight,
                areaLeft, areaTop, centerX, centerY, radius,
                CancellationToken.None).GetAwaiter().GetResult();
            if (serverHit != null)
            {
                _log($"[找图] 本地{(localHit == null ? "无候选" : $"分数 {localHit.Score:0.0}")}，已由服务端识别校正到 ({serverHit.X},{serverHit.Y})，分数 {serverHit.Score:0.0}，尺度 {serverHit.Scale:0.00}");
                return serverHit;
            }
        }
        catch (Exception ex)
        {
            // 服务端不可达/超时/非 2xx：静默回退本地结果，不阻断无人值守执行。
            _log($"[找图] 服务端兜底不可用（{ex.Message}），回退本地结果");
        }
        return localHit;
    }
}
