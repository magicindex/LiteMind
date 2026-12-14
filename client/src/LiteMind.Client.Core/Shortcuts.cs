namespace LiteMind.Client.Core;

/// <summary>可自定义的全局快捷键动作。</summary>
public enum ShortcutAction
{
    ToggleRecording,
    StopExecution,
    StepForward,
    ExecuteCurrent,
    InsertHumanAssist,
    InsertHumanInput,
    InsertHumanChoice,
    InsertText,
    NewRecording
}

/// <summary>全局快捷键配置：每项保存规范化后的组合键文本，例如 F9、Esc、Ctrl+N。</summary>
public sealed class ShortcutSettings
{
    public string ToggleRecording { get; set; } = "F9";
    public string StopExecution { get; set; } = "Esc";
    public string StepForward { get; set; } = "F10";
    public string ExecuteCurrent { get; set; } = "F5";
    public string InsertHumanAssist { get; set; } = "F2";
    public string InsertHumanInput { get; set; } = "F3";
    public string InsertHumanChoice { get; set; } = "F4";
    public string InsertText { get; set; } = "F6";
    public string NewRecording { get; set; } = "Ctrl+N";

    public string Get(ShortcutAction action) => action switch
    {
        ShortcutAction.ToggleRecording => ToggleRecording,
        ShortcutAction.StopExecution => StopExecution,
        ShortcutAction.StepForward => StepForward,
        ShortcutAction.ExecuteCurrent => ExecuteCurrent,
        ShortcutAction.InsertHumanAssist => InsertHumanAssist,
        ShortcutAction.InsertHumanInput => InsertHumanInput,
        ShortcutAction.InsertHumanChoice => InsertHumanChoice,
        ShortcutAction.InsertText => InsertText,
        _ => NewRecording
    };

    public void Set(ShortcutAction action, string value)
    {
        switch (action)
        {
            case ShortcutAction.ToggleRecording: ToggleRecording = value; break;
            case ShortcutAction.StopExecution: StopExecution = value; break;
            case ShortcutAction.StepForward: StepForward = value; break;
            case ShortcutAction.ExecuteCurrent: ExecuteCurrent = value; break;
            case ShortcutAction.InsertHumanAssist: InsertHumanAssist = value; break;
            case ShortcutAction.InsertHumanInput: InsertHumanInput = value; break;
            case ShortcutAction.InsertHumanChoice: InsertHumanChoice = value; break;
            case ShortcutAction.InsertText: InsertText = value; break;
            default: NewRecording = value; break;
        }
    }

    public ShortcutSettings Clone() => new()
    {
        ToggleRecording = ToggleRecording,
        StopExecution = StopExecution,
        StepForward = StepForward,
        ExecuteCurrent = ExecuteCurrent,
        InsertHumanAssist = InsertHumanAssist,
        InsertHumanInput = InsertHumanInput,
        InsertHumanChoice = InsertHumanChoice,
        InsertText = InsertText,
        NewRecording = NewRecording
    };

    /// <summary>补齐缺失项（旧配置文件没有 shortcuts 字段时用默认值）。</summary>
    public void Normalize()
    {
        foreach (var action in ShortcutCatalog.All)
        {
            if (string.IsNullOrWhiteSpace(Get(action)))
            {
                Set(action, ShortcutCatalog.Default(action));
            }
        }
    }
}

/// <summary>快捷键动作的展示名称、默认值与说明。</summary>
public static class ShortcutCatalog
{
    public static readonly ShortcutAction[] All =
    {
        ShortcutAction.ToggleRecording,
        ShortcutAction.StopExecution,
        ShortcutAction.StepForward,
        ShortcutAction.ExecuteCurrent,
        ShortcutAction.InsertHumanAssist,
        ShortcutAction.InsertHumanInput,
        ShortcutAction.InsertHumanChoice,
        ShortcutAction.InsertText,
        ShortcutAction.NewRecording
    };

    public static string Name(ShortcutAction action) => action switch
    {
        ShortcutAction.ToggleRecording => "开始 / 停止录制",
        ShortcutAction.StopExecution => "停止录制 / 停止执行",
        ShortcutAction.StepForward => "积木步进执行",
        ShortcutAction.ExecuteCurrent => "执行当前动作",
        ShortcutAction.InsertHumanAssist => "录制中插入人工辅助",
        ShortcutAction.InsertHumanInput => "录制中插入人工输入",
        ShortcutAction.InsertHumanChoice => "录制中插入人工选择",
        ShortcutAction.InsertText => "录制中插入文本",
        _ => "新建录制"
    };

    public static string Default(ShortcutAction action) => action switch
    {
        ShortcutAction.ToggleRecording => "F9",
        ShortcutAction.StopExecution => "Esc",
        ShortcutAction.StepForward => "F10",
        ShortcutAction.ExecuteCurrent => "F5",
        ShortcutAction.InsertHumanAssist => "F2",
        ShortcutAction.InsertHumanInput => "F3",
        ShortcutAction.InsertHumanChoice => "F4",
        ShortcutAction.InsertText => "F6",
        _ => "Ctrl+N"
    };

    public static string Description(ShortcutAction action) => action switch
    {
        ShortcutAction.ToggleRecording => "全局生效，录制中再按一次即结束录制",
        ShortcutAction.StopExecution => "仅在录制中或任务执行中生效，避免占用正常按键",
        ShortcutAction.StepForward => "积木流程页打开时全局生效，焦点在目标程序上也能步进",
        ShortcutAction.ExecuteCurrent => "积木流程页内生效，执行当前选中卡片",
        ShortcutAction.InsertHumanAssist => "仅在录制中生效：插入一张人工辅助卡片",
        ShortcutAction.InsertHumanInput => "仅在录制中生效：插入一张人工输入卡片",
        ShortcutAction.InsertHumanChoice => "仅在录制中生效：插入一张人工选择卡片",
        ShortcutAction.InsertText => "仅在录制中生效：弹窗录入文本，提交后自动粘贴到输入点并生成文本卡片",
        _ => "主窗口内生效，清掉上一次未保存的录制"
    };

    public static bool IsGlobal(ShortcutAction action) => action != ShortcutAction.NewRecording;

    public static bool IsRecordingOnly(ShortcutAction action) =>
        action is ShortcutAction.InsertHumanAssist or ShortcutAction.InsertHumanInput
            or ShortcutAction.InsertHumanChoice or ShortcutAction.InsertText;
}

/// <summary>快捷键文本解析、规范化与冲突检测（客户端设置页与平台钩子共用同一套规则）。</summary>
public static class ShortcutKeys
{
    private static readonly string[] ModifierNames = { "Ctrl", "Shift", "Alt", "Win" };

    /// <summary>系统保留组合键：系统优先响应，软件通常收不到，仅提示不拦截保存。</summary>
    private static readonly string[] ReservedCombos = { "CTRL+ALT+DELETE", "ALT+F4", "CTRL+ESC", "WIN+L", "ALT+TAB", "WIN+D" };

    private static readonly Dictionary<string, string> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["esc"] = "Esc",
        ["escape"] = "Esc",
        ["enter"] = "Enter",
        ["return"] = "Enter",
        ["tab"] = "Tab",
        ["space"] = "Space",
        ["spacebar"] = "Space",
        ["backspace"] = "Backspace",
        ["insert"] = "Insert",
        ["ins"] = "Insert",
        ["delete"] = "Delete",
        ["del"] = "Delete",
        ["home"] = "Home",
        ["end"] = "End",
        ["pageup"] = "PageUp",
        ["pgup"] = "PageUp",
        ["pagedown"] = "PageDown",
        ["pgdn"] = "PageDown",
        ["up"] = "Up",
        ["down"] = "Down",
        ["left"] = "Left",
        ["right"] = "Right",
        ["capslock"] = "CapsLock",
        ["pause"] = "Pause",
        ["printscreen"] = "PrintScreen",
        // 符号键的英文别名：避免与「-」这种分隔符写法混淆。
        ["minus"] = "-",
        ["hyphen"] = "-",
        ["equal"] = "=",
        ["comma"] = ",",
        ["period"] = ".",
        ["dot"] = ".",
        ["slash"] = "/",
        ["backslash"] = "\\",
        ["semicolon"] = ";",
        ["quote"] = "'",
        ["grave"] = "`",
        ["bracketleft"] = "[",
        ["lbracket"] = "[",
        ["bracketright"] = "]",
        ["rbracket"] = "]"
    };

    /// <summary>解析并规范化快捷键文本；返回 false 时 error 为可直接展示的原因。</summary>
    public static bool TryNormalize(string? raw, out string normalized, out string error)
    {
        normalized = "";
        error = "";
        var text = (raw ?? "").Trim();
        if (text.Length == 0)
        {
            error = "快捷键不能为空";
            return false;
        }

        var parts = new List<string>();
        foreach (var segment in text.Split(new[] { '+', '＋', ' ', '\t', ',', '，' }, StringSplitOptions.RemoveEmptyEntries))
        {
            // 「-」既可能是分隔符（Ctrl-N），也可能是减号键本身（Ctrl+-）：先按整体识别，认不出再当分隔符拆开。
            if (CanonicalKey(segment) != null || !segment.Contains('-'))
            {
                parts.Add(segment);
                continue;
            }
            parts.AddRange(segment.Split('-', StringSplitOptions.RemoveEmptyEntries));
        }

        var modifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? key = null;
        foreach (var partRaw in parts)
        {
            var part = partRaw.Trim();
            if (part.Length == 0)
            {
                continue;
            }
            var modifier = part.ToLowerInvariant() switch
            {
                "ctrl" or "control" => "Ctrl",
                "shift" => "Shift",
                "alt" or "option" => "Alt",
                "win" or "meta" or "cmd" or "command" => "Win",
                _ => null
            };
            if (modifier != null)
            {
                modifiers.Add(modifier);
                continue;
            }
            if (key != null)
            {
                error = "只能绑定一个主按键";
                return false;
            }
            key = CanonicalKey(part);
            if (key == null)
            {
                error = $"无法识别的按键「{part}」";
                return false;
            }
        }

        if (key == null)
        {
            error = "缺少主按键（如 F2、Ctrl+N）";
            return false;
        }
        // 只有 F1–F24 与 Esc 可以不带修饰键：其余按键不带修饰会抢占正常输入/编辑。
        if (modifiers.Count == 0 && RequiresModifier(key))
        {
            error = "无修饰键的按键会抢占正常输入，请改用 F1–F24 / Esc，或加上 Ctrl / Alt / Shift / Win";
            return false;
        }
        var ordered = ModifierNames.Where(modifiers.Contains).ToList();
        ordered.Add(key);
        normalized = string.Join("+", ordered);
        return true;
    }

    /// <summary>校验结果：Errors 会阻止保存，Warnings 只提示风险。</summary>
    public sealed record ValidationResult(Dictionary<ShortcutAction, string> Errors, Dictionary<ShortcutAction, string> Warnings);

    /// <summary>逐项校验快捷键：同一按键被多个动作占用属于冲突（阻止保存），系统保留键与 Esc 复用只提示。</summary>
    public static ValidationResult Validate(ShortcutSettings settings)
    {
        var errors = new Dictionary<ShortcutAction, string>();
        var warnings = new Dictionary<ShortcutAction, string>();
        var byKey = new Dictionary<string, List<ShortcutAction>>(StringComparer.OrdinalIgnoreCase);
        foreach (var action in ShortcutCatalog.All)
        {
            if (!TryNormalize(settings.Get(action), out var normalized, out var error))
            {
                errors[action] = error;
                continue;
            }
            if (!byKey.TryGetValue(normalized, out var owners))
            {
                owners = new List<ShortcutAction>();
                byKey[normalized] = owners;
            }
            owners.Add(action);

            if (ReservedCombos.Contains(normalized.ToUpperInvariant()))
            {
                AppendWarning(warnings, action, $"{normalized} 是系统保留组合键，按下时通常被系统截走，建议换按键");
            }
            // Esc 在软件内部还承担「取消拾取坐标 / 关闭弹窗」，绑到别的动作会互相干扰。
            if (normalized.Equals("Esc", StringComparison.OrdinalIgnoreCase) && action != ShortcutAction.StopExecution)
            {
                AppendWarning(warnings, action, "Esc 同时用于取消拾取坐标和关闭弹窗，绑到该动作会与这些操作互相干扰");
            }
        }

        // 同一按键被多个动作重复占用：涉及的每一行都给出完整提示，避免只提示其中一方。
        foreach (var (normalized, owners) in byKey)
        {
            if (owners.Count < 2)
            {
                continue;
            }
            var names = string.Join("、", owners.Select(owner => $"「{ShortcutCatalog.Name(owner)}」"));
            foreach (var owner in owners)
            {
                errors[owner] = $"{normalized} 被 {names} 同时占用，请改成不同的按键";
            }
        }
        return new ValidationResult(errors, warnings);
    }

    private static void AppendWarning(Dictionary<ShortcutAction, string> warnings, ShortcutAction action, string message)
    {
        warnings[action] = warnings.TryGetValue(action, out var existing) ? existing + "；" + message : message;
    }

    /// <summary>规范化文本是否匹配给定的（未规范化的）绑定文本。</summary>
    public static bool Matches(string? binding, string normalizedKey)
        => TryNormalize(binding, out var normalized, out _)
           && string.Equals(normalized, normalizedKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>该主按键是否必须搭配修饰键：除 F1–F24 与 Esc 外都要求（避免抢占正常输入）。</summary>
    private static bool RequiresModifier(string key)
    {
        if (key == "Esc")
        {
            return false;
        }
        if (key.Length is >= 2 and <= 3 && key[0] == 'F' && int.TryParse(key[1..], out var number) && number is >= 1 and <= 24)
        {
            return false;
        }
        return true;
    }

    private static string? CanonicalKey(string part)
    {
        var upper = part.ToUpperInvariant();
        // F1 ~ F24
        if (upper.Length is >= 2 and <= 3 && upper[0] == 'F' && int.TryParse(upper[1..], out var number) && number is >= 1 and <= 24)
        {
            return "F" + number;
        }
        if (part.Length == 1)
        {
            var c = char.ToUpperInvariant(part[0]);
            if (char.IsLetterOrDigit(c) || "`-=[]\\;',./".Contains(c))
            {
                return c.ToString();
            }
            return null;
        }
        return NamedKeys.TryGetValue(part, out var name) ? name : null;
    }
}
