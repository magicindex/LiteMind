using System.Text.Json;

namespace LiteMind.Client.Core;

public sealed class ProjectDoc
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<StepDoc> Steps { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>仅本地项目库使用：是否已同步到服务器（服务器下发的项目恒为 true）。</summary>
    public bool Uploaded { get; set; }

    /// <summary>仅本地项目库使用：对应的服务器项目 Id。</summary>
    public string? ServerId { get; set; }

    /// <summary>录制时的客户端环境基线（分辨率/DPI），执行前用于校验当前环境是否与录制时一致。</summary>
    public ScreenInfo? RecordedScreen { get; set; }
}

/// <summary>服务器下发的远程任务，需要客户端确认后执行。</summary>
public sealed class AssignmentDoc
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public int Loops { get; set; } = 1;
    public string Status { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class StepDoc
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public LocatorDoc? Locator { get; set; }
    public Dictionary<string, JsonElement>? Params { get; set; }
    public TimingDoc? Timing { get; set; }
    public OnErrorDoc? OnError { get; set; }
}

public sealed class LocatorDoc
{
    public string Mode { get; set; } = "absolute";
    public AbsoluteDoc? Absolute { get; set; }
    public WindowDoc? Window { get; set; }
    public OffsetDoc? Offset { get; set; }
}

public sealed class AbsoluteDoc
{
    public int X { get; set; }
    public int Y { get; set; }
}

public sealed class WindowDoc
{
    public string TitleRegex { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string Process { get; set; } = "";
}

public sealed class OffsetDoc
{
    public int Dx { get; set; }
    public int Dy { get; set; }
}

public sealed class TimingDoc
{
    public int DelayMs { get; set; }
    public int AfterMs { get; set; }
}

public sealed class OnErrorDoc
{
    public string Action { get; set; } = "stop";
    public int Count { get; set; }
    public int IntervalMs { get; set; } = 500;
}

public sealed class RegisterRequest
{
    public string Name { get; set; } = "";
    public string Owner { get; set; } = "";
    public string Hostname { get; set; } = "";
    public string Os { get; set; } = "";
    public string Version { get; set; } = "0.1.0";
    public ScreenInfo Screen { get; set; } = new();
}

public sealed class ScreenInfo
{
    public int Width { get; set; }
    public int Height { get; set; }
    public double DpiScale { get; set; } = 1.0;
}

public sealed class RegisterResult
{
    public string ClientId { get; set; } = "";
    public string Token { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>服务端是否开启了视觉识别兜底（来自 /api/settings serverVision）。</summary>
    public bool ServerVision { get; set; }
    /// <summary>服务端是否开启了文字识别 OCR（来自 /api/settings serverOcr）。</summary>
    public bool ServerOcr { get; set; }
}
