using LiteMind.Client.Core;
using Xunit;

namespace LiteMind.Client.Tests;

/// <summary>快捷键解析、规范化与冲突检测的回归测试。</summary>
public sealed class ShortcutKeysTests
{
    [Theory]
    [InlineData("f9", "F9")]
    [InlineData("F2", "F2")]
    [InlineData("ctrl+n", "Ctrl+N")]
    [InlineData("Shift+Ctrl+F2", "Ctrl+Shift+F2")]
    [InlineData("Ctrl-N", "Ctrl+N")]
    [InlineData("esc", "Esc")]
    [InlineData("Ctrl+-", "Ctrl+-")]
    [InlineData("Ctrl+Minus", "Ctrl+-")]
    [InlineData("Alt+Space", "Alt+Space")]
    public void TryNormalize_ProducesCanonicalText(string raw, string expected)
    {
        Assert.True(ShortcutKeys.TryNormalize(raw, out var normalized, out var error), error);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("", "不能为空")]
    [InlineData("   ", "不能为空")]
    [InlineData("a", "无修饰键")]
    [InlineData("1", "无修饰键")]
    [InlineData("Delete", "无修饰键")]
    [InlineData("Enter", "无修饰键")]
    [InlineData("F25", "无法识别")]
    [InlineData("Ctrl+Shift", "缺少主按键")]
    [InlineData("F2+F3", "只能绑定一个主按键")]
    public void TryNormalize_RejectsInvalidBindings(string raw, string expectedMessagePart)
    {
        Assert.False(ShortcutKeys.TryNormalize(raw, out _, out var error));
        Assert.Contains(expectedMessagePart, error);
    }

    [Fact]
    public void Validate_DefaultSettings_HasNoErrorsAndNoWarnings()
    {
        var result = ShortcutKeys.Validate(new ShortcutSettings());
        Assert.Empty(result.Errors);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Validate_DuplicateBinding_FlagsEveryOwner()
    {
        var settings = new ShortcutSettings
        {
            InsertHumanAssist = "F9",
            InsertHumanInput = "F9"
        };
        var result = ShortcutKeys.Validate(settings);

        // 三个动作占用了同一个 F9：起始 / 停止录制、插入人工辅助、插入人工输入。
        Assert.Equal(3, result.Errors.Count);
        Assert.Contains(ShortcutAction.ToggleRecording, result.Errors.Keys);
        Assert.Contains(ShortcutAction.InsertHumanAssist, result.Errors.Keys);
        Assert.Contains(ShortcutAction.InsertHumanInput, result.Errors.Keys);
        Assert.Contains("F9", result.Errors[ShortcutAction.InsertHumanInput]);
        Assert.Contains("同时占用", result.Errors[ShortcutAction.ToggleRecording]);
    }

    [Fact]
    public void Validate_EquivalentSpellings_AreTreatedAsSameKey()
    {
        var settings = new ShortcutSettings
        {
            ToggleRecording = "ctrl+n",
            NewRecording = "Ctrl+N"
        };
        var result = ShortcutKeys.Validate(settings);
        Assert.True(result.Errors.ContainsKey(ShortcutAction.ToggleRecording));
        Assert.True(result.Errors.ContainsKey(ShortcutAction.NewRecording));
    }

    [Fact]
    public void Validate_ReservedCombo_IsWarningOnly()
    {
        var settings = new ShortcutSettings { StepForward = "Alt+F4" };
        var result = ShortcutKeys.Validate(settings);
        Assert.Empty(result.Errors);
        Assert.Contains(ShortcutAction.StepForward, result.Warnings.Keys);
    }

    [Fact]
    public void Validate_EscBoundToOtherAction_IsWarningOnly()
    {
        var settings = new ShortcutSettings
        {
            StopExecution = "Ctrl+Shift+E",
            StepForward = "Esc"
        };
        var result = ShortcutKeys.Validate(settings);
        Assert.Empty(result.Errors);
        Assert.Contains(ShortcutAction.StepForward, result.Warnings.Keys);
    }

    [Fact]
    public void Validate_CtrlAltDelete_IsWarningOnly()
    {
        Assert.True(ShortcutKeys.TryNormalize("Ctrl+Alt+Del", out var normalized, out _));
        Assert.Equal("Ctrl+Alt+Delete", normalized);

        var result = ShortcutKeys.Validate(new ShortcutSettings { ToggleRecording = "Ctrl+Alt+Del" });
        Assert.Empty(result.Errors);
        Assert.Contains(ShortcutAction.ToggleRecording, result.Warnings.Keys);
    }

    [Fact]
    public void Matches_UsesSameNormalizationAsValidator()
    {
        Assert.True(ShortcutKeys.Matches("ctrl+n", "Ctrl+N"));
        Assert.False(ShortcutKeys.Matches("Ctrl+M", "Ctrl+N"));
        Assert.False(ShortcutKeys.Matches("", "Ctrl+N"));
    }
}
