using System.Text.Json;

namespace LiteMind.Client.Core;

public sealed class StepExecutor
{
    private readonly IInputBackend _input;
    private readonly IWindowLocator _windows;
    private readonly ICountdownOverlay _overlay;
    private readonly Func<string, string?> _snippet;
    private readonly Action<string> _log;
    private readonly Action<StepDoc>? _onStep;
    private readonly IScreenMatcher? _matcher;
    private readonly bool _findImagePositioning;
    /// <summary>参考图解码缓存：循环执行时同一步骤的 base64 只解码一次。
    /// 以步骤对象本身为键（引用相等），避免步骤 Id 为空时不同步骤互相串用参考图；
    /// 同时记录 base64 长度，参数被替换时自动重新解码。</summary>
    private readonly Dictionary<StepDoc, (byte[] Template, int Base64Length)> _templateCache = new();

    public StepExecutor(
        IInputBackend input,
        IWindowLocator windows,
        ICountdownOverlay overlay,
        Func<string, string?> snippet,
        Action<string> log,
        Action<StepDoc>? onStep = null,
        IScreenMatcher? matcher = null,
        bool findImagePositioning = false)
    {
        _input = input;
        _windows = windows;
        _overlay = overlay;
        _snippet = snippet;
        _log = log;
        _onStep = onStep;
        _matcher = matcher;
        _findImagePositioning = findImagePositioning;
    }

    public async Task RunAsync(ProjectDoc project, CancellationToken ct)
    {
        _log($"开始执行「{project.Name}」，共 {project.Steps.Count} 个节点");
        foreach (var step in project.Steps)
        {
            ct.ThrowIfCancellationRequested();
            if (!step.Enabled)
            {
                _log($"[跳过] {step.Name}（已禁用）");
                continue;
            }
            _onStep?.Invoke(step);
            await ExecuteWithRetryAsync(step, ct);
        }
        _log("执行完成");
    }

    private async Task ExecuteWithRetryAsync(StepDoc step, CancellationToken ct)
    {
        var maxRetry = Math.Max(0, step.OnError?.Count ?? 0);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await ExecuteOnceAsync(step, ct);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (attempt >= maxRetry)
                {
                    if (string.Equals(step.OnError?.Action, "continue", StringComparison.OrdinalIgnoreCase))
                    {
                        _log($"[失败] {step.Name}：{ex.Message}，按配置继续");
                        return;
                    }
                    throw new InvalidOperationException($"节点「{step.Name}」执行失败：{ex.Message}", ex);
                }
                var interval = Math.Max(0, step.OnError?.IntervalMs ?? 500);
                _log($"[重试] {step.Name}：{ex.Message}，{interval}ms 后重试");
                await Task.Delay(interval, ct);
            }
        }
    }

    private async Task ExecuteOnceAsync(StepDoc step, CancellationToken ct)
    {
        // 所有节点执行前统一延时等待：延时大于 1 秒时以鼠标为中心显示固定半径的顺时针消除黄圈，
        // 延时 1 秒及以内静默等待、不显示黄圈。鼠标类节点（click/drag）在移动到目标坐标后再等待；
        // 点击播放一次收缩圆；拖动按下出现常驻圆圈、跟随光标、松开收缩消失。
        var preDelayMs = Math.Max(0, step.Timing?.DelayMs ?? 0);
        if (step.Type is not ("click" or "drag"))
        {
            var (cx, cy) = _input.GetCursorPosition();
            await WaitDelayAsync(cx, cy, preDelayMs, ct);
        }

        switch (step.Type)
        {
            case "click":
            {
                var (x, y) = ResolvePoint(step);
                var (corrected, cx, cy) = CorrectByTemplate(step, x, y);
                if (corrected)
                {
                    x = cx;
                    y = cy;
                }
                // 先把鼠标平滑移动到目标位置，再按延时等待（>1 秒才显示黄圈），最后执行点击。
                await MoveMouseAsync(x, y, ct);
                await WaitDelayAsync(x, y, preDelayMs, ct);
                ct.ThrowIfCancellationRequested();
                _input.Click(GetString(step.Params, "button", "left"), Math.Max(1, GetInt(step.Params, "clicks", 1)));
                _ = _overlay.ShowClickAsync(x, y, ct);
                _log($"[点击] {step.Name} ({x}, {y})");
                break;
            }
            case "text":
            {
                var via = GetString(step.Params, "via", "type");
                var text = GetString(step.Params, "content", "");
                var slot = GetString(step.Params, "slot", "");
                if (!string.IsNullOrEmpty(slot))
                {
                    text = _snippet(slot) ?? text;
                }
                if (string.IsNullOrEmpty(text))
                {
                    _log($"[跳过] {step.Name}：文本为空");
                    break;
                }
                if (string.Equals(via, "paste", StringComparison.OrdinalIgnoreCase))
                {
                    var old = _input.GetClipboardText();
                    _input.SetClipboardText(text);
                    await Task.Delay(120, ct);
                    _overlay.ShowKeyHint("Ctrl+V", position: KeyHintPosition.NearCursor);
                    _input.KeyCombo(new[] { "ctrl", "v" });
                    await Task.Delay(180, ct);
                    if (old != null)
                    {
                        _input.SetClipboardText(old);
                    }
                }
                else
                {
                    _input.SendText(text);
                }
                _log($"[文本] {step.Name}");
                break;
            }
            case "hotkey":
            {
                var keys = GetKeys(step.Params);
                if (keys.Count == 0)
                {
                    _log($"[跳过] {step.Name}：未配置按键");
                    break;
                }
                if (keys.All(IsModifierKey))
                {
                    _log($"[跳过] {step.Name}：仅包含修饰键");
                    break;
                }
                _overlay.ShowKeyHint(FormatKeyHint(keys), position: KeyHintPosition.NearCursor);
                _input.KeyCombo(keys);
                _log($"[快捷键] {string.Join("+", keys)}");
                break;
            }
            case "wait":
            {
                var ms = Math.Max(0, GetInt(step.Params, "ms", 500));
                await Task.Delay(ms, ct);
                _log($"[等待] {ms}ms");
                break;
            }
            case "drag":
            {
                var (x, y) = ResolvePoint(step);
                var dx = GetInt(step.Params, "dx", 0);
                var dy = GetInt(step.Params, "dy", 0);
                var duration = Math.Max(120, GetInt(step.Params, "durationMs", 600));
                var button = GetString(step.Params, "button", "left");
                var points = new List<(int X, int Y)> { (x, y) };
                var path = GetString(step.Params, "path", "");
                if (!string.IsNullOrWhiteSpace(path))
                {
                    foreach (var segment in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var pair = segment.Split(',', StringSplitOptions.TrimEntries);
                        if (pair.Length == 2 && int.TryParse(pair[0], out var ox) && int.TryParse(pair[1], out var oy))
                        {
                            points.Add((x + ox, y + oy));
                        }
                    }
                }
                if (points.Count == 1)
                {
                    points.Add((x + dx, y + dy));
                }
                // 用起点参考图校正整条拖动路径：起点对位后，所有路径点整体平移相同偏移量。
                var (corrected, cx, cy) = CorrectByTemplate(step, x, y);
                if (corrected)
                {
                    var ddx = cx - x;
                    var ddy = cy - y;
                    for (var i = 0; i < points.Count; i++)
                    {
                        points[i] = (points[i].X + ddx, points[i].Y + ddy);
                    }
                    x = cx;
                    y = cy;
                }
                await MoveMouseAsync(x, y, ct);
                await WaitDelayAsync(x, y, preDelayMs, ct);
                ct.ThrowIfCancellationRequested();
                _overlay.BeginDragVisual(x, y); // 鼠标按下：圆圈出现并跟随光标
                _overlay.BeginCursorArrow();    // 拖动沿曲线运动时，箭头跟随旋转指向运动方向
                try
                {
                    // Drag 内部用 Thread.Sleep 移动光标，放到后台线程避免阻塞 UI 线程导致跟随动效停转。
                    await Task.Run(() => _input.Drag(points, duration, button), ct);
                }
                finally
                {
                    _overlay.EndCursorArrow();  // 到点恢复默认角度
                    _overlay.EndDragVisual();   // 鼠标松开：圆圈收缩消失
                }
                _log($"[拖动] {step.Name} ({x}, {y}) → ({points[^1].X}, {points[^1].Y})，{duration}ms");
                break;
            }
            case "mouse_home":
            {
                var x = GetInt(step.Params, "x", 0);
                var y = GetInt(step.Params, "y", 0);
                await MoveMouseAsync(x, y, ct);
                _log($"[归零] 鼠标移动到 ({x}, {y})");
                break;
            }
            default:
                _log($"[跳过] {step.Name}：暂不支持节点类型 {step.Type}");
                break;
        }

        var afterMs = Math.Max(0, step.Timing?.AfterMs ?? 0);
        if (afterMs > 0)
        {
            await Task.Delay(afterMs, ct);
        }
    }

    /// <summary>
    /// 找图校正是否生效：先看全局总开关（关闭=高精度定位，直接 false）；
    /// 总开关开启时，再看每节点的 findImage 标记——手动校准过坐标的节点会被置为 false，
    /// 保证其按精确坐标执行，其余节点默认允许按模板微调落点。
    /// </summary>
    private bool FindImageEnabled(StepDoc step)
    {
        if (!_findImagePositioning)
        {
            return false;
        }
        if (step.Params == null || !step.Params.TryGetValue("findImage", out var value))
        {
            return true;
        }
        return value.ValueKind != JsonValueKind.False;
    }

    /// <summary>执行前延时等待：延时大于 1 秒显示倒计时黄圈；1 秒及以内静默等待，不画圈。</summary>
    private async Task WaitDelayAsync(int x, int y, int delayMs, CancellationToken ct)
    {
        if (delayMs <= 0)
        {
            return;
        }
        if (delayMs > 1000)
        {
            await _overlay.ShowAsync(x, y, delayMs, ct);
        }
        else
        {
            await Task.Delay(delayMs, ct);
        }
    }

    /// <summary>让系统鼠标从当前位置平滑移动到目标坐标（真实移动过程，不绘制轨迹）。</summary>
    private async Task MoveMouseAsync(int x, int y, CancellationToken ct)
    {
        var (fromX, fromY) = _input.GetCursorPosition();
        var dx = x - fromX;
        var dy = y - fromY;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        if (distance < 1)
        {
            _input.MoveTo(x, y);
            return;
        }

        // 弧形移动期间隐藏真实光标，自绘箭头按运动切线方向旋转；到点后恢复默认角度。
        _overlay.BeginCursorArrow();
        try
        {
            var duration = (int)Math.Clamp(distance * 0.45, 160, 520);
            const int frameMs = 12;
            var steps = Math.Max(1, duration / frameMs);
            // 卡片到卡片的移动：远距离走 S 弧形路径；近距离（≤150px）走直线，避免小幅移动出现多余弧度。
            const double nearDistancePx = 150;
            var curve = distance > nearDistancePx ? 0.18 : 0.0;
            var jitter = distance > nearDistancePx ? 2.0 : 0.0;
            var path = MouseTrajectory.Build(fromX, fromY, x, y, steps, curve, jitter);
            for (var i = 1; i < path.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                _input.MoveTo(path[i].X, path[i].Y);
                await Task.Delay(frameMs, ct);
            }
            _input.MoveTo(x, y);
        }
        finally
        {
            _overlay.EndCursorArrow();
        }
    }

    /// <summary>
    /// 用录制时的参考图在目标坐标附近搜索真实按钮位置，校正落点。
    /// 搜索半径 150px 覆盖弹窗位置小幅移动；固定尺度匹配（见 WindowsScreenMatcher），
    /// 阈值 40 以内均视为有效命中（灰度平均差 ≤ 40/像素）。
    /// </summary>
    private (bool Corrected, int X, int Y) CorrectByTemplate(StepDoc step, int x, int y)
    {
        var templateBase64 = GetString(step.Params, "template", "");
        var templateWidth = GetInt(step.Params, "templateW", 0);
        var templateHeight = GetInt(step.Params, "templateH", 0);
        if (_matcher == null || !FindImageEnabled(step)
            || templateBase64.Length == 0 || templateWidth <= 0 || templateHeight <= 0)
        {
            return (false, x, y);
        }
        try
        {
            if (!_templateCache.TryGetValue(step, out var cached)
                || cached.Base64Length != templateBase64.Length
                || cached.Template.Length < templateWidth * templateHeight)
            {
                cached = (Convert.FromBase64String(templateBase64), templateBase64.Length);
                _templateCache[step] = cached;
            }
            var template = cached.Template;
            // 半径 300：实测弹窗位移常超过 150（旧日志里校正距离正好卡在 ±150 边界，
            // 说明真实按钮被搜索窗口裁掉了）；固定尺度下用积分图做边缘门控，扩大半径开销可控。
            const int searchRadius = 300;
            const double acceptThreshold = 45.0;
            var hit = _matcher.Match(template, templateWidth, templateHeight, x, y, searchRadius);
            if (hit != null && hit.Score <= acceptThreshold)
            {
                if (Math.Abs(hit.X - x) + Math.Abs(hit.Y - y) > 3)
                {
                    _log($"[找图] {step.Name} 已校正偏移 ({x},{y}) → ({hit.X},{hit.Y})，误差 {hit.Score:0.0}");
                }
                return (true, hit.X, hit.Y);
            }
            if (hit != null)
            {
                _log($"[找图] {step.Name} 未找到足够相似的按钮（误差 {hit.Score:0.0}），使用原坐标");
            }
            else
            {
                // 模板无足够边缘（纯色块）或搜索区内没有结构相近的候选，无法校正。
                _log($"[找图] {step.Name} 参考图特征不足或无候选，使用原坐标 ({x},{y})");
            }
        }
        catch (FormatException)
        {
            // 参考图数据无效时按原坐标执行。
        }
        return (false, x, y);
    }

    private (int X, int Y) ResolvePoint(StepDoc step)
    {
        var locator = step.Locator;
        var x = locator?.Absolute?.X ?? 0;
        var y = locator?.Absolute?.Y ?? 0;

        // 只有窗口相对模式才使用窗口偏移；绝对坐标模式忽略遗留的窗口信息。
        var windowRelative = string.IsNullOrEmpty(locator?.Mode)
            || string.Equals(locator.Mode, "window", StringComparison.OrdinalIgnoreCase);
        if (windowRelative && locator?.Window is { } window && locator.Offset is { } offset)
        {
            var found = _windows.Find(new WindowQuery(window.TitleRegex, window.ClassName, window.Process));
            if (found != null)
            {
                var resolvedX = found.Left + offset.Dx;
                var resolvedY = found.Top + offset.Dy;
                // 录制时识别到的右上角关闭按钮按右边界定位，避免窗口变宽后点击旧位置。
                var anchor = GetString(step.Params, "anchor", "");
                var rightOffset = GetInt(step.Params, "rightOffset", -1);
                var topOffset = GetInt(step.Params, "topOffset", -1);
                if (anchor == "top-right" && rightOffset >= 0 && topOffset >= 0)
                {
                    resolvedX = found.Left + found.Width - rightOffset;
                    resolvedY = found.Top + topOffset;
                }
                return (resolvedX, resolvedY);
            }
            if (string.Equals(locator.Mode, "window", StringComparison.OrdinalIgnoreCase))
            {
                _log($"[警告] 未找到窗口「{window.TitleRegex}」，回退绝对坐标 ({x}, {y})");
            }
        }
        return (x, y);
    }

    private static string GetString(Dictionary<string, JsonElement>? data, string key, string fallback)
    {
        if (data != null && data.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? fallback;
        }
        return fallback;
    }

    private static int GetInt(Dictionary<string, JsonElement>? data, string key, int fallback)
    {
        if (data != null && data.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }
        return fallback;
    }

    private static List<string> GetKeys(Dictionary<string, JsonElement>? data)
    {
        if (data == null || !data.TryGetValue("keys", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return new List<string>();
        }
        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? "")
            .Where(item => item.Length > 0)
            .ToList();
    }

    /// <summary>判断按键名是否只是修饰键（历史录制可能留下 vk_0xA2 这类左右修饰键）。</summary>
    private static bool IsModifierKey(string key)
    {
        var normalized = key.Trim().ToLowerInvariant();
        return normalized is "ctrl" or "control" or "shift" or "alt" or "win"
            or "vk_0xa0" or "vk_0xa1" or "vk_0xa2" or "vk_0xa3" or "vk_0xa4" or "vk_0xa5"
            or "vk_0x5b" or "vk_0x5c";
    }

    /// <summary>把按键数组格式化为悬浮提示文本，例如 [ctrl, c] → "Ctrl+C"。</summary>
    private static string FormatKeyHint(IEnumerable<string> keys)
    {
        return string.Join("+", keys.Select(k =>
            k.Length == 0 ? k : char.ToUpperInvariant(k[0]) + k.Substring(1)));
    }
}
