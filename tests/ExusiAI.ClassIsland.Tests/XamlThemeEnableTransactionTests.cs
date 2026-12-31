using ClassIsland.Core.Models.XamlTheme;

namespace ExusiAI.ClassIsland.Tests;

public sealed class XamlThemeEnableTransactionTests
{
    private static readonly string[] Original = ["classisland.fluent", "theme.base"];

    [Fact]
    public void SuccessfulEnableKeepsOrderAndPersistsCandidateAfterApply()
    {
        var scenario = new Scenario(Original);

        var result = scenario.Run("theme.candidate", true, "候选主题");

        Assert.Equal(XamlThemeChangeStatus.Applied, result.Status);
        Assert.True(result.Succeeded);
        Assert.Equal(new[] { "classisland.fluent", "theme.base", "theme.candidate" }, scenario.Enabled);
        Assert.Equal(scenario.Enabled, Assert.Single(scenario.SavedStates));
        Assert.Equal(scenario.Enabled, Assert.Single(scenario.AppliedStates));
        Assert.Equal(0, scenario.RestoreCount);
    }

    [Fact]
    public void SuccessfulDisablePreservesRemainingOrder()
    {
        var scenario = new Scenario(["classisland.fluent", "theme.base", "theme.candidate"]);

        var result = scenario.Run("theme.base", false, "基础主题");

        Assert.Equal(XamlThemeChangeStatus.Applied, result.Status);
        Assert.Equal(new[] { "classisland.fluent", "theme.candidate" }, scenario.Enabled);
        Assert.Equal(scenario.Enabled, Assert.Single(scenario.SavedStates));
    }

    [Fact]
    public void DisablingLastThemeIsRejectedBeforeChangingAnything()
    {
        var scenario = new Scenario(["classisland.fluent"]);

        var result = scenario.Run("classisland.fluent", false, "Fluent");

        Assert.Equal(XamlThemeChangeStatus.Rejected, result.Status);
        Assert.False(result.Succeeded);
        Assert.Contains("至少一个主题", result.Message);
        Assert.Equal(new[] { "classisland.fluent" }, scenario.Enabled);
        Assert.Empty(scenario.SavedStates);
        Assert.Empty(scenario.AppliedStates);
    }

    [Fact]
    public void ThemeApplyErrorRollsBackWithoutWritingUnchangedConfig()
    {
        var scenario = new Scenario(Original);
        scenario.Apply = ids => ids.Contains("theme.corrupt")
            ? XamlThemeApplyOutcome.Failure("主题“损坏主题”加载失败：无法解析 Styles.axaml")
            : XamlThemeApplyOutcome.Success();

        var result = scenario.Run("theme.corrupt", true, "损坏主题");

        Assert.Equal(XamlThemeChangeStatus.RolledBack, result.Status);
        Assert.False(result.Succeeded);
        Assert.Equal(Original, scenario.Enabled);
        Assert.Equal(0, scenario.PersistAttempts);
        Assert.Empty(scenario.SavedStates);
        Assert.Equal(1, scenario.RestoreCount);
        Assert.Contains("损坏主题", result.Message);
        Assert.Contains("无法解析 Styles.axaml", result.Message);
        Assert.Contains("已恢复原来的主题设置", result.Message);
    }

    [Fact]
    public void ApplyExceptionRollsBackAndReportsConcreteError()
    {
        var scenario = new Scenario(Original);
        scenario.Apply = ids => ids.Contains("theme.candidate")
            ? throw new InvalidOperationException("XAML 加载器异常")
            : XamlThemeApplyOutcome.Success();

        var result = scenario.Run("theme.candidate", true, "候选主题");

        Assert.Equal(XamlThemeChangeStatus.RolledBack, result.Status);
        Assert.Equal(Original, scenario.Enabled);
        Assert.Equal(0, scenario.PersistAttempts);
        Assert.Equal(1, scenario.RestoreCount);
        Assert.Contains("XAML 加载器异常", result.Message);
        Assert.Contains("已恢复原来的主题设置", result.Message);
    }

    [Fact]
    public void PersistFailureRestoresOriginalListAndStylesWithoutWritingAgain()
    {
        var scenario = new Scenario(Original);
        scenario.PersistShouldThrow = _ => true;

        var result = scenario.Run("theme.candidate", true, "候选主题");

        Assert.Equal(XamlThemeChangeStatus.RolledBack, result.Status);
        Assert.False(result.Succeeded);
        Assert.Equal(Original, scenario.Enabled);
        Assert.Equal(1, scenario.PersistAttempts);
        Assert.Empty(scenario.SavedStates);
        Assert.Equal(1, scenario.RestoreCount);
        Assert.Equal(["classisland.fluent", "theme.base", "theme.candidate"], Assert.Single(scenario.AppliedStates));
        Assert.Contains("已恢复原来的主题设置", result.Message);
    }

    [Fact]
    public void RestoreFailureFallsBackToBuiltInFluentAndPersistsOnlyThat()
    {
        var scenario = new Scenario(Original);
        scenario.Apply = ids => ids.Contains("theme.candidate")
            ? XamlThemeApplyOutcome.Failure("候选主题样式异常")
            : XamlThemeApplyOutcome.Success();
        scenario.Restore = () => XamlThemeApplyOutcome.Failure("原主题也无法重新加载");

        var result = scenario.Run("theme.candidate", true, "候选主题");

        Assert.Equal(XamlThemeChangeStatus.FallbackApplied, result.Status);
        Assert.False(result.Succeeded);
        Assert.Equal(new[] { XamlThemeEnableTransaction.BuiltInFallbackThemeId }, scenario.Enabled);
        Assert.Equal(scenario.Enabled, Assert.Single(scenario.SavedStates));
        Assert.Equal(1, scenario.RestoreCount);
        Assert.Contains("候选主题样式异常", result.Message);
        Assert.Contains("原主题也无法重新加载", result.Message);
        Assert.Contains("内置主题“Fluent”", result.Message);
        Assert.Contains("并保存配置", result.Message);
    }

    [Fact]
    public void FallbackPersistFailureIsFailedNotFallbackApplied()
    {
        var scenario = new Scenario(Original);
        scenario.PersistShouldThrow = _ => true;
        scenario.Restore = () => XamlThemeApplyOutcome.Failure("原主题无法重新挂载");

        var result = scenario.Run("theme.candidate", true, "候选主题");

        Assert.Equal(XamlThemeChangeStatus.Failed, result.Status);
        Assert.False(result.Succeeded);
        Assert.Equal(new[] { XamlThemeEnableTransaction.BuiltInFallbackThemeId }, scenario.Enabled);
        Assert.Empty(scenario.SavedStates);
        Assert.Equal(2, scenario.PersistAttempts);
        Assert.Contains("磁盘保留最后一次可读配置", result.Message);
        Assert.Contains("保存配置失败", result.Message);
        Assert.DoesNotContain("并保存配置", result.Message);
    }

    [Fact]
    public void FallbackApplyFailureIsFailedWithoutPersistingAnything()
    {
        var scenario = new Scenario(Original);
        scenario.Apply = ids => ids.Contains("theme.candidate") || ids.Contains("classisland.fluent")
            ? XamlThemeApplyOutcome.Failure("样式无法加载")
            : XamlThemeApplyOutcome.Success();
        scenario.Restore = () => XamlThemeApplyOutcome.Failure("原样式无法恢复");

        var result = scenario.Run("theme.candidate", true, "候选主题");

        Assert.Equal(XamlThemeChangeStatus.Failed, result.Status);
        Assert.Empty(scenario.SavedStates);
        Assert.Equal(0, scenario.PersistAttempts);
        Assert.Contains("未更改磁盘上的主题配置", result.Message);
    }

    [Fact]
    public void SafeModeOnlySavesPreferenceAndNeverReportsApplied()
    {
        var scenario = new Scenario(Original)
        {
            DeferredReason = "当前为安全模式，不会加载或应用主题样式。",
            Apply = _ => throw new InvalidOperationException("安全模式不得构建或挂载样式"),
            Restore = () => throw new InvalidOperationException("安全模式不得恢复或切换样式")
        };

        var result = scenario.Run("theme.candidate", true, "候选主题");

        Assert.Equal(XamlThemeChangeStatus.PreferenceSaved, result.Status);
        Assert.False(result.Succeeded);
        Assert.Equal(new[] { "classisland.fluent", "theme.base", "theme.candidate" }, scenario.Enabled);
        Assert.Equal(scenario.Enabled, Assert.Single(scenario.SavedStates));
        Assert.Empty(scenario.AppliedStates);
        Assert.Equal(0, scenario.RestoreCount);
        Assert.Contains("未应用", result.Message);
        Assert.Contains("安全模式", result.Message);
    }

    [Fact]
    public void SafeModePreferencePersistFailureRestoresOriginalList()
    {
        var scenario = new Scenario(Original)
        {
            DeferredReason = "当前为安全模式。",
            Apply = _ => throw new InvalidOperationException("安全模式不得应用样式"),
            PersistShouldThrow = _ => true
        };

        var result = scenario.Run("theme.candidate", true, "候选主题");

        Assert.Equal(XamlThemeChangeStatus.RolledBack, result.Status);
        Assert.False(result.Succeeded);
        Assert.Equal(Original, scenario.Enabled);
        Assert.Empty(scenario.SavedStates);
        Assert.Empty(scenario.AppliedStates);
        Assert.Contains("已恢复原来的启用列表", result.Message);
    }

    [Fact]
    public void NoChangeDoesNotApplyOrWrite()
    {
        var scenario = new Scenario(["classisland.fluent", "theme.base"]);

        var result = scenario.Run("theme.base", true, "基础主题");

        Assert.Equal(XamlThemeChangeStatus.NoChange, result.Status);
        Assert.True(result.Succeeded);
        Assert.Empty(scenario.AppliedStates);
        Assert.Equal(0, scenario.PersistAttempts);
        Assert.Equal(0, scenario.RestoreCount);
    }

    private sealed class Scenario
    {
        public Scenario(IEnumerable<string> enabled)
        {
            Enabled = enabled.ToList();
        }

        public List<string> Enabled { get; private set; }
        public Func<IReadOnlyList<string>, XamlThemeApplyOutcome> Apply { get; set; } = _ => XamlThemeApplyOutcome.Success();
        public Func<XamlThemeApplyOutcome> Restore { get; set; } = () => XamlThemeApplyOutcome.Success();
        public Func<IReadOnlyList<string>, bool> PersistShouldThrow { get; set; } = _ => false;
        public string? DeferredReason { get; set; }
        public List<string[]> SavedStates { get; } = [];
        public List<string[]> AppliedStates { get; } = [];
        public int PersistAttempts { get; private set; }
        public int RestoreCount { get; private set; }

        public XamlThemeChangeResult Run(string themeId, bool enable, string displayName)
        {
            return XamlThemeEnableTransaction.Execute(
                Enabled.ToArray(),
                themeId,
                enable,
                displayName,
                ids => Enabled = ids.ToList(),
                ids =>
                {
                    AppliedStates.Add(ids.ToArray());
                    return Apply(ids);
                },
                ids =>
                {
                    PersistAttempts++;
                    if (PersistShouldThrow(ids))
                        throw new IOException("注入的配置写入失败");
                    SavedStates.Add(ids.ToArray());
                },
                () =>
                {
                    RestoreCount++;
                    return Restore();
                },
                DeferredReason);
        }
    }
}
