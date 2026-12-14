namespace LiteMind.Client.Core;

/// <summary>
/// 终端当前活动状态：随心跳上报给服务端，终端页据此显示“闲置 / 自动化任务中 / 人工任务中”。
/// 只记录状态本身，不参与执行流程控制。
/// </summary>
public static class ClientActivity
{
    /// <summary>没有任何任务在执行。</summary>
    public const string Idle = "idle";

    /// <summary>正在执行服务器下发的自动化任务。</summary>
    public const string Automation = "automation";

    /// <summary>人工触发：手动执行、调试、步进等。</summary>
    public const string Manual = "manual";

    private static volatile string _state = Idle;
    private static volatile string _detail = "";

    public static string State => _state;

    /// <summary>附带说明（通常是项目名），供服务端在状态后展示。</summary>
    public static string Detail => _detail;

    public static void Set(string state, string? detail = null)
    {
        _detail = detail ?? "";
        _state = state;
    }

    public static void Reset() => Set(Idle);
}
