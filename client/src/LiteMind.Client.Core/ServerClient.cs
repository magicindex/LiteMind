using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiteMind.Client.Core;

/// <summary>HTTP 非 2xx 时抛出，携带状态码以便调用方区分（如 401 未认证）。</summary>
public sealed class ApiException : Exception
{
    public int StatusCode { get; }
    public ApiException(int statusCode, string message) : base(message) => StatusCode = statusCode;
}

/// <summary>服务端账号登录结果。</summary>
public sealed class LoginResult
{
    public bool Ok { get; set; }
    public string Username { get; set; } = "";
    public bool IsAdmin { get; set; }
    public string Token { get; set; } = "";
    public string Error { get; set; } = "";
    public bool NeedSetup { get; set; }
}

public sealed class ServerClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;

    public string BaseUrl { get; }
    public string Token { get; private set; }

    /// <summary>当前登录账号的会话令牌，注册等需鉴权接口通过 X-Session-Token 头携带。</summary>
    public string SessionToken { get; private set; } = "";

    public ServerClient(string baseUrl, string? token = null)
    {
        BaseUrl = baseUrl.TrimEnd('/');
        Token = token ?? "";
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LiteMindClient/0.1.0");
    }

    public void SetToken(string token) => Token = token;
    public void SetSessionToken(string token) => SessionToken = token ?? "";

    /// <summary>用服务端账号登录，成功后内部保存会话令牌。失败时返回 Ok=false 并带错误信息。</summary>
    public async Task<LoginResult> LoginAsync(string username, string password, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/login")
        {
            Content = JsonBody(new { username = username?.Trim() ?? "", password })
        };
        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            string msg = "";
            var needSetup = false;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var e))
                {
                    msg = e.GetString() ?? "";
                }
                if (doc.RootElement.TryGetProperty("setup", out var s) && s.ValueKind == JsonValueKind.True)
                {
                    needSetup = true;
                }
            }
            catch
            {
                // 响应不是 JSON，忽略
            }
            return new LoginResult
            {
                Ok = false,
                Error = string.IsNullOrEmpty(msg) ? $"认证失败（HTTP {(int)res.StatusCode}）" : msg,
                NeedSetup = needSetup
            };
        }
        var r = JsonSerializer.Deserialize<LoginResult>(body, JsonOptions) ?? new LoginResult();
        if (r.Ok && !string.IsNullOrEmpty(r.Token))
        {
            SetSessionToken(r.Token);
        }
        return r;
    }

    public async Task<RegisterResult> RegisterAsync(RegisterRequest request, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/client/register")
        {
            Content = JsonBody(request)
        };
        req.Headers.TryAddWithoutValidation("X-Session-Token", SessionToken);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
        return await res.Content.ReadFromJsonAsync<RegisterResult>(JsonOptions, ct)
               ?? throw new InvalidOperationException("服务器返回为空");
    }

    /// <summary>心跳；返回管理端要求停止的 assignment ID 列表（用于停止远程当前流程）。</summary>
    public async Task<IReadOnlyList<string>> HeartbeatAsync(CancellationToken ct, string? assignmentId = null, int currentLoop = 0, string? currentStep = null)
    {
        var activity = ClientActivity.State;
        var activityDetail = ClientActivity.Detail;
        // 每次心跳都带上终端活动状态（闲置 / 自动化任务中 / 人工任务中），终端页据此展示。
        // status 留空，不改变 Assignment 状态机（accepted → done/canceled 仍由 ack 完成）。
        object payload;
        if (string.IsNullOrEmpty(assignmentId))
        {
            payload = new { activity, activityDetail };
        }
        else
        {
            payload = new
            {
                progress = new[]
                {
                    new { assignmentId, currentLoop, status = "", currentStep = currentStep ?? "" }
                },
                activity,
                activityDetail
            };
        }
        var json = JsonSerializer.Serialize(payload);

        // 心跳是唯一的高频 POST：长时间运行后偶发连接被重置/复用失败时，
        // HttpClient 不会自动重试 POST，这里补一次重试，避免日志里持续刷「心跳失败」。
        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/client/heartbeat");
            req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
            if (attempt > 0)
            {
                // 重试时强制新建连接，绕开连接池里可能已经半开的旧连接。
                req.Headers.ConnectionClose = true;
            }
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            try
            {
                using var res = await _http.SendAsync(req, ct);
                await EnsureSuccessAsync(res, ct);
                var body = await res.Content.ReadFromJsonAsync<HeartbeatResponse>(JsonOptions, ct);
                return body?.Cancel ?? (IReadOnlyList<string>)Array.Empty<string>();
            }
            catch (HttpRequestException) when (attempt == 0)
            {
                // 连接层异常（连接被重置/半开）重试一次；HTTP 状态码异常仍按原样抛出。
                await Task.Delay(500, ct);
            }
        }
    }

    private sealed class HeartbeatResponse
    {
        [JsonPropertyName("cancel")] public List<string>? Cancel { get; set; }
    }

    public async Task<List<ProjectDoc>> GetProjectsAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/api/client/projects");
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
        var wrapper = await res.Content.ReadFromJsonAsync<ProjectsResponse>(JsonOptions, ct);
        return wrapper?.Projects ?? new List<ProjectDoc>();
    }

    public async Task<ProjectDoc> GetProjectAsync(string id, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/api/client/projects/" + Uri.EscapeDataString(id));
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
        return await res.Content.ReadFromJsonAsync<ProjectDoc>(JsonOptions, ct)
               ?? throw new InvalidOperationException("项目不存在");
    }

    public async Task<ProjectDoc> UploadProjectAsync(string name, List<StepDoc> steps, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/client/projects")
        {
            Content = JsonBody(new { name, steps })
        };
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
        return await res.Content.ReadFromJsonAsync<ProjectDoc>(JsonOptions, ct)
               ?? throw new InvalidOperationException("服务器返回为空");
    }

    public async Task<ProjectDoc> UpdateProjectAsync(string id, string name, List<StepDoc> steps, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, BaseUrl + "/api/client/projects/" + Uri.EscapeDataString(id))
        {
            Content = JsonBody(new { name, steps })
        };
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
        return await res.Content.ReadFromJsonAsync<ProjectDoc>(JsonOptions, ct)
               ?? throw new InvalidOperationException("服务器返回为空");
    }

    public async Task DeleteProjectAsync(string id, string password, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, BaseUrl + "/api/client/projects/" + Uri.EscapeDataString(id));
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        req.Content = JsonBody(new { password });
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
    }

    public async Task<List<AssignmentDoc>> GetAssignmentsAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/api/client/assignments");
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
        var wrapper = await res.Content.ReadFromJsonAsync<AssignmentsResponse>(JsonOptions, ct);
        return wrapper?.Assignments ?? new List<AssignmentDoc>();
    }

    public async Task AckAssignmentAsync(string id, string status, CancellationToken ct, string? mode = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/client/assignments/" + Uri.EscapeDataString(id) + "/ack")
        {
            Content = JsonBody(new { status, mode })
        };
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
    }

    public async Task StartExecutionAsync(string id, string projectId, string? assignmentId, string source, int loops, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, BaseUrl + "/api/client/executions/" + Uri.EscapeDataString(id))
        {
            Content = JsonBody(new { projectId, assignmentId, source, loops })
        };
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
    }

    public async Task AppendExecutionLogsAsync(string id, List<ExecutionLogEntry> logs, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/client/executions/" + Uri.EscapeDataString(id) + "/logs")
        {
            Content = JsonBody(new { logs })
        };
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
    }

    public async Task UpdateExecutionStatusAsync(string id, string status, string? error, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/client/executions/" + Uri.EscapeDataString(id) + "/status")
        {
            Content = JsonBody(new { status, error })
        };
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
    }

    public async Task FinishExecutionAsync(string id, string status, string? error, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/client/executions/" + Uri.EscapeDataString(id) + "/finish")
        {
            Content = JsonBody(new { status, error })
        };
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        using var res = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(res, ct);
    }

    private static StringContent JsonBody(object body)
    {
        var json = JsonSerializer.Serialize(body, JsonOptions);
        return new StringContent(json, Encoding.UTF8, "application/json");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode)
        {
            return;
        }
        var body = await res.Content.ReadAsStringAsync(ct);
        throw new ApiException((int)res.StatusCode, $"HTTP {(int)res.StatusCode}: {body}");
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// 服务端兜底识别：把客户端搜索区灰度图与参考图发给服务端重算 ZNCC 匹配。
    /// 仅在服务端开启 serverVision 时生效；服务端返回 found=false 或网络异常时返回 null，由调用方回退本地坐标。
    /// areaLeft/areaTop 是搜索区在屏幕上的全局左上角；centerX/centerY 是搜索中心（录制坐标/锚点）。
    /// </summary>
    public async Task<MatchResult?> VisionMatchAsync(
        byte[] area, int areaW, int areaH,
        byte[] template, int templateW, int templateH,
        int areaLeft, int areaTop, int centerX, int centerY, int radius,
        CancellationToken ct)
    {
        var payload = new
        {
            areaBase64 = Convert.ToBase64String(area),
            templateBase64 = Convert.ToBase64String(template),
            areaW,
            areaH,
            templateW,
            templateH,
            areaLeft,
            areaTop,
            centerX,
            centerY,
            radius
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/client/vision-match")
        {
            Content = JsonBody(payload)
        };
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        // 兜底调用允许稍长超时：服务端重算大搜索区可能数百毫秒到数秒。
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var res = await _http.SendAsync(req, cts.Token);
        await EnsureSuccessAsync(res, cts.Token);
        var body = await res.Content.ReadFromJsonAsync<VisionMatchResponse>(JsonOptions, cts.Token);
        if (body == null || !body.Found)
        {
            return null;
        }
        return new MatchResult(
            body.X, body.Y, body.Score, body.Scale,
            body.Ambiguous, body.SecondX, body.SecondY, body.SecondScore);
    }

    private sealed class VisionMatchResponse
    {
        [JsonPropertyName("found")] public bool Found { get; set; }
        [JsonPropertyName("x")] public int X { get; set; }
        [JsonPropertyName("y")] public int Y { get; set; }
        [JsonPropertyName("score")] public double Score { get; set; }
        [JsonPropertyName("scale")] public double Scale { get; set; }
        [JsonPropertyName("ambiguous")] public bool Ambiguous { get; set; }
        [JsonPropertyName("secondX")] public int SecondX { get; set; }
        [JsonPropertyName("secondY")] public int SecondY { get; set; }
        [JsonPropertyName("secondScore")] public double SecondScore { get; set; }
    }

    /// <summary>文字定位结果（来自服务端 OCR）。</summary>
    public sealed record OcrHit(int X, int Y, int W, int H, double Conf, string Text);

    /// <summary>
    /// 服务端文字识别：mode=locate 返回目标文字框中心坐标；mode=exists 返回目标词是否存在。
    /// 服务端返回 found=false（未开启/未安装引擎/未命中）时返回 null，由调用方跳过。
    /// </summary>
    public async Task<OcrHit?> OcrLocateAsync(
        byte[] area, int areaW, int areaH,
        string target, string mode,
        int areaLeft, int areaTop,
        CancellationToken ct)
    {
        var payload = new
        {
            areaBase64 = Convert.ToBase64String(area),
            target,
            mode,
            areaW,
            areaH,
            areaLeft,
            areaTop
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/client/ocr-locate")
        {
            Content = JsonBody(payload)
        };
        req.Headers.TryAddWithoutValidation("X-Client-Token", Token);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var res = await _http.SendAsync(req, cts.Token);
        await EnsureSuccessAsync(res, cts.Token);
        var body = await res.Content.ReadFromJsonAsync<OcrResponse>(JsonOptions, cts.Token);
        if (body == null || !body.Found)
        {
            return null;
        }
        return new OcrHit(body.X, body.Y, body.W, body.H, body.Conf, body.Text ?? "");
    }

    private sealed class OcrResponse
    {
        [JsonPropertyName("found")] public bool Found { get; set; }
        [JsonPropertyName("x")] public int X { get; set; }
        [JsonPropertyName("y")] public int Y { get; set; }
        [JsonPropertyName("w")] public int W { get; set; }
        [JsonPropertyName("h")] public int H { get; set; }
        [JsonPropertyName("conf")] public double Conf { get; set; }
        [JsonPropertyName("text")] public string? Text { get; set; }
    }

    private sealed class ProjectsResponse
    {
        public List<ProjectDoc> Projects { get; set; } = new();
    }

    private sealed class AssignmentsResponse
    {
        public List<AssignmentDoc> Assignments { get; set; } = new();
    }
}
