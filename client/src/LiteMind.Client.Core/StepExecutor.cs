using System.Text.Json;

namespace LiteMind.Client.Core;

/// <summary>卡片最终执行异常时的人工确认回调；返回 true 表示继续任务并重试当前卡片，false 表示退出。</summary>
public delegate Task<bool> StepExceptionHandler(StepDoc step, Exception error, CancellationToken ct);

/// <summary>人工辅助 / 人工输入 / 人工选择节点的回调：弹出置顶窗口等人工操作；返回 null 表示取消，否则返回录入内容（人工辅助返回空串）。</summary>
public delegate Task<string?> HumanStepHandler(StepDoc step, int index, int total, CancellationToken ct);

/// <summary>录制中按下插入人工卡片的快捷键后抛出：录制已暂停，界面弹窗等人工完成后调用 ResumeRecordingAfterHuman。</summary>
public sealed record HumanStepRequest(string Type, string Name, string Prompt, string Prefill, IReadOnlyList<string> Options, int X, int Y);

/// <summary>录制中按下「插入文本」快捷键后抛出：文本卡片已插入（内容待填），界面弹窗录入后写回卡片并粘贴到目标点。</summary>
public sealed record TextStepRequest(StepDoc Step, int X, int Y);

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
    private readonly StepExceptionHandler? _onException;
    private readonly HumanStepHandler? _onHuman;
    /// <summary>抓搜索区灰度图回调（OCR 定位用）：抓 (x,y,w,h) 写入 buffer，返回是否成功。</summary>
    private readonly Func<int, int, int, int, byte[], bool>? _captureGray;
    /// <summary>服务端 OCR 客户端（定位文字 / 判断文字存在）。</summary>
    private readonly ServerClient? _server;
    /// <summary>服务端是否开启了 OCR（由调用方传入；未开则 OCR 步骤直接跳过）。</summary>
    private readonly bool _ocrEnabled;
    private int _currentStepIndex;
    private int _stepTotal;
    /// <summary>条件跳过计数：if_text 判断不满足时设为后续要跳过的步数，主循环逐次递减。</summary>
    private int _skipRemaining;
    /// <summary>上一次 locate_text 命中的文字框中心（供后续 click 的 textTarget 复用，避免重复 OCR）。</summary>
    private int _lastOcrX, _lastOcrY, _lastOcrW, _lastOcrH;
    /// <summary>参考图解码缓存：循环执行时同一步骤的 base64 只解码一次。
    /// 以步骤对象本身为键（引用相等），避免步骤 Id 为空时不同步骤互相串用参考图；
    /// 同时记录 base64 长度，参数被替换时自动重新解码。</summary>
    private readonly Dictionary<StepDoc, (byte[] Template, int Base64Length)> _templateCache = new();
    /// <summary>本次运行内已由人工确认「按原坐标执行」的卡片：跳过找图校正，
    /// 避免循环任务每次都停在同一张卡片上反复弹人工确认。</summary>
    private readonly HashSet<StepDoc> _imageCorrectionSkipped = new();
    /// <summary>运行期找图锚点：同一张卡连续执行（循环任务 / 表格逐行点击）时，
    /// 上一次命中的位置远比录制坐标更接近本次目标（行消失后下方内容整体上移）。</summary>
    private readonly Dictionary<StepDoc, (int X, int Y)> _findImageAnchors = new();

    public StepExecutor(
        IInputBackend input,
        IWindowLocator windows,
        ICountdownOverlay overlay,
        Func<string, string?> snippet,
        Action<string> log,
        Action<StepDoc>? onStep = null,
        IScreenMatcher? matcher = null,
        bool findImagePositioning = false,
        StepExceptionHandler? onException = null,
        HumanStepHandler? onHuman = null,
        Func<int, int, int, int, byte[], bool>? captureGray = null,
        ServerClient? server = null,
        bool ocrEnabled = false,
        Func<ScreenInfo>? probeScreen = null)
    {
        _input = input;
        _windows = windows;
        _overlay = overlay;
        _snippet = snippet;
        _log = log;
        _onStep = onStep;
        _matcher = matcher;
        _findImagePositioning = findImagePositioning;
        _onException = onException;
        _onHuman = onHuman;
        _captureGray = captureGray;
        _server = server;
        _ocrEnabled = ocrEnabled;
        _probeScreen = probeScreen;
    }

    /// <summary>执行前采集当前屏幕环境的回调（分辨率/DPI）；为 null 则跳过环境校验。</summary>
    private readonly Func<ScreenInfo>? _probeScreen;

    /// <summary>执行前环境校验：对比当前屏幕与项目录制基线，把结果写入执行日志。</summary>
    private void CheckExecutionEnvironment(ProjectDoc project)
    {
        if (_probeScreen == null) return;
        ScreenInfo cur;
        try { cur = _probeScreen(); }
        catch (Exception ex) { _log($"[环境校验] 当前屏幕采集失败：{ex.Message}"); return; }

        if (cur.Width <= 0 || cur.Height <= 0)
        {
            _log("[环境校验] 无法读取当前屏幕分辨率，跳过校验");
            return;
        }

        var baseline = project.RecordedScreen;
        if (baseline == null || baseline.Width <= 0)
        {
            // 无基线：仅记录当前环境，作为本次执行的基线留存。
            _log($"[环境校验] 当前环境 {cur.Width}×{cur.Height} @{(int)(cur.DpiScale * 100)}%（项目无录制基线，已记录当前环境）");
            return;
        }

        _log($"[环境校验] 当前 {cur.Width}×{cur.Height} @{(int)(cur.DpiScale * 100)}% / 录制基线 {baseline.Width}×{baseline.Height} @{(int)(baseline.DpiScale * 100)}%");

        var warns = new List<string>();
        if (cur.Width != baseline.Width || cur.Height != baseline.Height)
            warns.Add($"分辨率不一致（录制 {baseline.Width}×{baseline.Height}，当前 {cur.Width}×{cur.Height}），找图坐标可能偏移");
        if (Math.Abs(cur.DpiScale - baseline.DpiScale) > 0.05)
            warns.Add($"缩放比例不一致（录制 {(int)(baseline.DpiScale * 100)}%，当前 {(int)(cur.DpiScale * 100)}%），UI 元素尺寸会变化");

        if (warns.Count == 0)
            _log("[环境校验] 通过：分辨率与缩放比例与录制环境一致");
        else
            foreach (var w in warns)
                _log("[环境校验·警告] " + w);
    }

    public async Task RunAsync(ProjectDoc project, CancellationToken ct)
    {
        _log($"开始执行「{project.Name}」，共 {project.Steps.Count} 个节点");
        // 执行前环境校验：对比当前屏幕与录制基线，输出到执行日志（复用现有 logs 上报渠道）。
        CheckExecutionEnvironment(project);
        // 注意：人工确认状态与找图锚点只在执行器实例内累积，不在每轮 RunAsync 开头清空。
        // 循环任务由同一个执行器重复调用 RunAsync，锚点（上一行命中位置）正是下一轮最有用的先验；
        // 每次全新执行都会新建执行器，实例销毁时状态自然重置。
        _stepTotal = project.Steps.Count;
        _skipRemaining = 0;
        for (var index = 0; index < project.Steps.Count; index++)
        {
            var step = project.Steps[index];
            _currentStepIndex = index + 1;
            ct.ThrowIfCancellationRequested();
            if (!step.Enabled)
            {
                LogStep(step, $"[跳过] {step.Name}（已禁用）");
                continue;
            }
            // if_text 判断不满足时：跳过后续 N 步（_skipRemaining 由 if_text 节点设置）。
            if (_skipRemaining > 0)
            {
                _skipRemaining--;
                LogStep(step, $"[跳过] {step.Name}（条件不满足）");
                continue;
            }
            _onStep?.Invoke(step);
            LogStep(step, $"[开始] {step.Name}");
            await ExecuteWithRetryAsync(step, ct);
        }
        _log("执行完成");
    }

    /// <summary>节点日志统一带卡片号，服务端执行记录据此显示当前卡片号与执行命令。</summary>
    private void LogStep(StepDoc step, string message)
    {
        _log($"[卡片 {_currentStepIndex}/{_stepTotal}] {message}");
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
                    if (_onException != null)
                    {
                        LogStep(step, $"[异常] {step.Name}：{ex.Message}，任务已暂停，等待人工判断");
                        var resume = await _onException(step, ex, ct);
                        ct.ThrowIfCancellationRequested();
                        if (resume)
                        {
                            // 找图类异常（置信度不足 / 无候选 / 参考图无效）：人工确认后直接按原坐标执行，
                            // 并在本次运行内不再对该卡片找图，否则每次重试都会在同一处再次暂停。
                            if (ex.Message.StartsWith("找图", StringComparison.Ordinal))
                            {
                                _imageCorrectionSkipped.Add(step);
                                LogStep(step, "[人工确认] 本次运行该卡片不再找图校正，按录制坐标执行");
                            }
                            else
                            {
                                LogStep(step, "[人工确认] 继续任务，重试当前卡片");
                            }
                            // 从第一轮重试计数重新开始；再次失败仍会暂停并询问。
                            attempt = -1;
                            continue;
                        }
                        LogStep(step, "[人工确认] 退出任务");
                        // 人工选择退出：直接结束本次执行，绝不按 OnError 配置继续往下跑，
                        // 否则复核弹窗已经解锁的鼠标会在无人值守状态下影响后续卡片。
                        // 保留原始异常信息（例如「找图…」），便于在服务端记录里定位问题。
                        throw new InvalidOperationException(ex.Message, ex);
                    }
                    if (string.Equals(step.OnError?.Action, "continue", StringComparison.OrdinalIgnoreCase))
                    {
                        LogStep(step, $"[失败] {step.Name}：{ex.Message}，按配置继续");
                        return;
                    }
                    throw new InvalidOperationException($"卡片 {_currentStepIndex}/{_stepTotal}「{step.Name}」执行失败：{ex.Message}", ex);
                }
                var interval = Math.Max(0, step.OnError?.IntervalMs ?? 500);
                LogStep(step, $"[重试] {step.Name}：{ex.Message}，{interval}ms 后重试");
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
        if (step.Type is not ("click" or "drag" or "human_assist" or "human_input" or "human_choice"))
        {
            var (cx, cy) = _input.GetCursorPosition();
            await WaitDelayAsync(cx, cy, preDelayMs, ct);
        }

        switch (step.Type)
        {
            case "click":
            {
                var (x, y) = ResolvePoint(step);
                // 文字附近选项：配置了 textTarget 时，先 OCR 定位目标文字中心，再加 dx/dy 偏移落点。
                var textTarget = GetString(step.Params, "textTarget", "");
                if (!string.IsNullOrWhiteSpace(textTarget) && await EnsureOcrReadyAsync(step, ct))
                {
                    var hit = await OcrLocateForStepAsync(step, textTarget, "locate", ct);
                    if (hit != null)
                    {
                        var dx = GetInt(step.Params, "dx", 0);
                        var dy = GetInt(step.Params, "dy", 0);
                        x = hit.X + dx;
                        y = hit.Y + dy;
                        LogStep(step, $"[文字点击] {step.Name}「{textTarget}」中心 ({hit.X},{hit.Y}) +偏移 ({dx},{dy}) → ({x},{y})");
                    }
                    else
                    {
                        LogStep(step, $"[文字点击] {step.Name}：未定位到「{textTarget}」，回退录制坐标 ({x},{y})");
                    }
                }
                var (corrected, cx, cy) = await CorrectByTemplateAsync(step, x, y, ct);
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
                LogStep(step, $"[点击] {step.Name} ({x}, {y})");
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
                    LogStep(step, $"[跳过] {step.Name}：文本为空");
                    break;
                }
                // 手动录入的文本卡片带目标坐标：先点击输入点激活，再粘贴/输入。
                if (step.Locator?.Absolute is { } target && (target.X != 0 || target.Y != 0))
                {
                    await MoveMouseAsync(target.X, target.Y, ct);
                    _input.Click("left", 1);
                    await Task.Delay(150, ct);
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
                LogStep(step, $"[文本] {step.Name}");
                break;
            }
            case "hotkey":
            {
                var keys = GetKeys(step.Params);
                if (keys.Count == 0)
                {
                    LogStep(step, $"[跳过] {step.Name}：未配置按键");
                    break;
                }
                if (keys.All(IsModifierKey))
                {
                    LogStep(step, $"[跳过] {step.Name}：仅包含修饰键");
                    break;
                }
                _overlay.ShowKeyHint(FormatKeyHint(keys), position: KeyHintPosition.NearCursor);
                _input.KeyCombo(keys);
                LogStep(step, $"[快捷键] {string.Join("+", keys)}");
                break;
            }
            case "wait":
            {
                var ms = Math.Max(0, GetInt(step.Params, "ms", 500));
                await Task.Delay(ms, ct);
                LogStep(step, $"[等待] {ms}ms");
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
                var (corrected, cx, cy) = await CorrectByTemplateAsync(step, x, y, ct);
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
                LogStep(step, $"[拖动] {step.Name} ({x}, {y}) → ({points[^1].X}, {points[^1].Y})，{duration}ms");
                break;
            }
            case "mouse_home":
            {
                var x = GetInt(step.Params, "x", 0);
                var y = GetInt(step.Params, "y", 0);
                await MoveMouseAsync(x, y, ct);
                LogStep(step, $"[归零] 鼠标移动到 ({x}, {y})");
                break;
            }
            case "human_assist":
            case "human_input":
            case "human_choice":
            {
                var label = HumanLabel(step.Type);
                if (_onHuman == null)
                {
                    LogStep(step, $"[跳过] {step.Name}：当前环境不支持人工节点");
                    break;
                }
                // 人工输入 / 人工选择要把弹窗内容粘贴进录入点，人工辅助只需把光标激活到目标位置。
                var isInput = step.Type is "human_input" or "human_choice";
                // 未配置坐标（或新建卡片还是 0,0 占位）时只弹窗，不移动 / 点击鼠标。
                var abs = step.Locator?.Absolute;
                var hasPoint = abs != null && (abs.X != 0 || abs.Y != 0);
                var (x, y) = ResolvePoint(step);
                if (hasPoint)
                {
                    await MoveMouseAsync(x, y, ct);
                    await WaitDelayAsync(x, y, preDelayMs, ct);
                    ct.ThrowIfCancellationRequested();
                    if (isInput)
                    {
                        // 先点一下录入点，让输入框获得焦点后再弹窗。
                        _input.Click("left", 1);
                        await Task.Delay(150, ct);
                    }
                }
                else
                {
                    var (cx, cy) = _input.GetCursorPosition();
                    await WaitDelayAsync(cx, cy, preDelayMs, ct);
                }

                LogStep(step, $"[{label}] {step.Name}：已暂停，等待人工操作" + (hasPoint ? $"（{x}, {y}）" : ""));
                var value = await _onHuman(step, _currentStepIndex, _stepTotal, ct);
                ct.ThrowIfCancellationRequested();
                if (value == null)
                {
                    LogStep(step, $"[{label}] 人工操作已取消");
                    throw new OperationCanceledException("人工节点已取消，本次执行已停止");
                }
                if (isInput && value.Length > 0 && hasPoint)
                {
                    // 人工录入完成：重新激活录入点，把弹窗内容粘贴进去。
                    await MoveMouseAsync(x, y, ct);
                    _input.Click("left", 1);
                    await Task.Delay(150, ct);
                    var old = _input.GetClipboardText();
                    _input.SetClipboardText(value);
                    await Task.Delay(120, ct);
                    _overlay.ShowKeyHint("Ctrl+V", position: KeyHintPosition.NearCursor);
                    _input.KeyCombo(new[] { "ctrl", "v" });
                    await Task.Delay(200, ct);
                    if (old != null)
                    {
                        _input.SetClipboardText(old);
                    }
                    LogStep(step, $"[{label}] 已粘贴录入内容到 ({x}, {y})");
                }
                LogStep(step, $"[{label}] 人工操作完成，继续执行下一张卡片");
                break;
            }
            case "locate_text":
            {
                var target = GetString(step.Params, "target", "");
                if (!await EnsureOcrReadyAsync(step, ct))
                {
                    break;
                }
                var hit = await OcrLocateForStepAsync(step, target, "locate", ct);
                if (hit == null)
                {
                    LogStep(step, $"[跳过] {step.Name}：未定位到文字「{target}」");
                    break;
                }
                // 缓存命中框中心，供后续 click 的 textTarget 复用。
                _lastOcrX = hit.X;
                _lastOcrY = hit.Y;
                _lastOcrW = hit.W;
                _lastOcrH = hit.H;
                LogStep(step, $"[定位文字] {step.Name}「{target}」中心 ({hit.X},{hit.Y})，框 {hit.W}×{hit.H}，置信度 {hit.Conf:0}");
                break;
            }
            case "if_text":
            {
                var target = GetString(step.Params, "target", "");
                var skip = Math.Max(0, GetInt(step.Params, "skip", 0));
                if (!await EnsureOcrReadyAsync(step, ct))
                {
                    break;
                }
                var hit = await OcrLocateForStepAsync(step, target, "exists", ct);
                if (hit == null)
                {
                    // 目标词不存在：设置跳过计数，主循环随后逐次跳过后续 N 步。
                    _skipRemaining = skip;
                    LogStep(step, $"[文字判断] {step.Name}：未发现「{target}」，跳过后续 {skip} 步");
                }
                else
                {
                    LogStep(step, $"[文字判断] {step.Name}：发现「{target}」，继续执行");
                }
                break;
            }
            default:
                LogStep(step, $"[跳过] {step.Name}：暂不支持节点类型 {step.Type}");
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
    /// Score 是 ZNCC 相似度分数（0 完全一致 / 12 以内可靠 / 32 以上不可用）。
    /// 普通模式接受 32 以内并保留原坐标兜底；高精度模式只接受 12 以内，
    /// 多个相似目标、疑似误配、无候选或参考图无效都会抛出异常，进入人工确认而不是盲点。
    /// </summary>
    private async Task<(bool Corrected, int X, int Y)> CorrectByTemplateAsync(StepDoc step, int x, int y, CancellationToken ct)
    {
        var templateBase64 = GetString(step.Params, "template", "");
        var templateWidth = GetInt(step.Params, "templateW", 0);
        var templateHeight = GetInt(step.Params, "templateH", 0);
        // 模板尺寸来自工程 JSON（可能由服务端下发或导入）：限制在合理范围内，
        // 避免超大 / 负值尺寸在后续乘法里溢出或申请 GB 级数组导致进程崩溃。
        if (templateWidth > 512 || templateHeight > 512
            || (long)templateWidth * templateHeight > 1 << 20)
        {
            templateWidth = 0;
            templateHeight = 0;
        }
        if (_matcher == null || !FindImageEnabled(step)
            || templateBase64.Length == 0 || templateWidth <= 0 || templateHeight <= 0)
        {
            return (false, x, y);
        }
        // 人工已确认按原坐标执行：本次运行跳过找图，避免循环时反复暂停。
        if (_imageCorrectionSkipped.Contains(step))
        {
            LogStep(step, $"[找图] {step.Name} 已人工确认，按原坐标 ({x},{y}) 执行");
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
            const double acceptThreshold = 32.0;
            const double highPrecisionThreshold = 12.0;
            var hit = await Task.Run(
                () => FindTemplate(template, templateWidth, templateHeight, step, x, y, searchRadius, acceptThreshold),
                ct);
            if (hit != null && hit.Score <= acceptThreshold)
            {
                // 多个几乎同样相似的位置：不再「谁分高谁」，高精度模式下直接交给人工确认。
                if (_onException != null && hit.Ambiguous)
                {
                    throw new InvalidOperationException(
                        $"找图存在多个相似目标：候选 ({hit.X},{hit.Y}) 分数 {hit.Score:0.0}，" +
                        $"另一候选 ({hit.SecondX},{hit.SecondY}) 分数 {hit.SecondScore:0.0}；" +
                        "已禁止原坐标兜底，请人工确认目标");
                }
                if (_onException != null && hit.Score > highPrecisionThreshold)
                {
                    throw new InvalidOperationException(
                        $"找图置信度不足：候选位置 ({hit.X},{hit.Y}) 分数 {hit.Score:0.0}（尺度 {hit.Scale:0.00}），" +
                        $"超过高精度阈值 {highPrecisionThreshold:0}；已禁止原坐标兜底，请人工确认目标");
                }
                if (hit.Ambiguous)
                {
                    LogStep(step, $"[找图] {step.Name} 存在多个相似目标，已按最近的候选 ({hit.X},{hit.Y})，" +
                        $"另一候选 ({hit.SecondX},{hit.SecondY}) 分数 {hit.SecondScore:0.0}");
                }
                if (Math.Abs(hit.X - x) + Math.Abs(hit.Y - y) > 3)
                {
                    LogStep(step, $"[找图] {step.Name} 已校正偏移 ({x},{y}) → ({hit.X},{hit.Y})，" +
                        $"分数 {hit.Score:0.0}，尺度 {hit.Scale:0.00}");
                }
                // 记住本次命中位置：下一轮（下一行）从它出发搜索，比录制坐标准得多。
                _findImageAnchors[step] = (hit.X, hit.Y);
                return (true, hit.X, hit.Y);
            }

            var reason = hit != null
                ? $"最佳候选分数 {hit.Score:0.0} 超过阈值 {acceptThreshold:0}"
                : "参考图特征不足、无候选或截屏失败";
            if (_onException != null)
            {
                throw new InvalidOperationException($"找图无法确认目标：{reason}；已禁止原坐标兜底，请人工确认目标");
            }
            if (hit != null)
            {
                LogStep(step, $"[找图] {step.Name} 未找到足够相似的按钮（分数 {hit.Score:0.0}），使用原坐标");
            }
            else
            {
                // 模板无足够边缘（纯色块）或搜索区内没有结构相近的候选，无法校正。
                LogStep(step, $"[找图] {step.Name} 参考图特征不足或无候选，使用原坐标 ({x},{y})");
            }
        }
        catch (FormatException ex)
        {
            if (_onException != null)
            {
                throw new InvalidOperationException("找图参考图数据无效；已禁止原坐标兜底，请人工确认目标", ex);
            }
            // 普通模式下参考图数据无效时按原坐标执行。
        }
        return (false, x, y);
    }

    /// <summary>
    /// 找图搜索：优先以「运行期锚点」（同一张卡上一次命中的位置）为中心，其次才是录制坐标。
    /// 表格逐行点击时行会消失、下方内容整体上移，录制坐标很快失效，而上一行命中点正好是
    /// 下一行按钮的新位置；锚点附近找不到可靠目标（窗口被移动、列表整体滚动过远）时，
    /// 自动回退到录制坐标重新搜索，两边取分数更好的结果。
    /// </summary>
    private MatchResult? FindTemplate(byte[] template, int templateWidth, int templateHeight,
        StepDoc step, int recordedX, int recordedY, int radius, double acceptThreshold)
    {
        if (!_findImageAnchors.TryGetValue(step, out var anchor)
            || (anchor.X == recordedX && anchor.Y == recordedY))
        {
            return _matcher!.Match(template, templateWidth, templateHeight, recordedX, recordedY, radius);
        }

        var hit = _matcher!.Match(template, templateWidth, templateHeight, anchor.X, anchor.Y, radius);
        if (hit != null && hit.Score <= acceptThreshold)
        {
            return hit;
        }
        var retry = _matcher.Match(template, templateWidth, templateHeight, recordedX, recordedY, radius);
        if (retry != null && (hit == null || retry.Score < hit.Score))
        {
            LogStep(step, $"[找图] {step.Name} 锚点 ({anchor.X},{anchor.Y}) 附近无可靠匹配，已回退到录制坐标 ({recordedX},{recordedY}) 重新搜索");
            return retry;
        }
        return hit;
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
                LogStep(step, $"[警告] 未找到窗口「{window.TitleRegex}」，回退绝对坐标 ({x}, {y})");
            }
        }
        return (x, y);
    }

    /// <summary>OCR 步骤前置检查：开关、抓屏回调、服务端都就绪；任一缺失则记日志并返回 false（调用方直接跳过）。</summary>
    private Task<bool> EnsureOcrReadyAsync(StepDoc step, CancellationToken ct)
    {
        if (!_ocrEnabled || _server == null || _captureGray == null)
        {
            LogStep(step, $"[跳过] {step.Name}：服务端文字识别未启用或不可用");
            return Task.FromResult(false);
        }
        return Task.FromResult(true);
    }

    /// <summary>
    /// 为某一步骤抓搜索区图并发服务端 OCR：搜索区以该步骤录制坐标为中心、radius 为半径。
    /// radius 默认 80（与找图一致）；mode=locate 返回命中框中心，mode=exists 判断目标词是否存在。
    /// 网络异常/未命中时返回 null，由调用方按「跳过/不满足」处理。
    /// </summary>
    private async Task<ServerClient.OcrHit?> OcrLocateForStepAsync(StepDoc step, string target, string mode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            LogStep(step, $"[跳过] {step.Name}：未配置目标文字");
            return null;
        }
        var (centerX, centerY) = ResolvePoint(step);
        var radius = Math.Max(40, GetInt(step.Params, "radius", 80));
        // 搜索区大小比找图稍大，保证文字框完整落入（文字行高通常 > 模板）。
        var areaW = radius * 2 + 40;
        var areaH = radius * 2 + 40;
        var areaLeft = centerX - areaW / 2;
        var areaTop = centerY - areaH / 2;
        var area = new byte[areaW * areaH];
        if (!_captureGray!(areaLeft, areaTop, areaW, areaH, area))
        {
            LogStep(step, $"[跳过] {step.Name}：抓取搜索区失败");
            return null;
        }
        try
        {
            return await _server!.OcrLocateAsync(area, areaW, areaH, target, mode, areaLeft, areaTop, ct);
        }
        catch (Exception ex)
        {
            LogStep(step, $"[跳过] {step.Name}：服务端文字识别请求失败（{ex.Message}）");
            return null;
        }
    }

    private static string HumanLabel(string type) => type switch
    {
        "human_input" => "人工输入",
        "human_choice" => "人工选择",
        _ => "人工辅助"
    };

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
