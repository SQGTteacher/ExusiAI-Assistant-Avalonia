using System;
using System.Collections.Generic;
using System.Linq;

namespace ClassIsland.Core.Models.XamlTheme;

/// <summary>一次主题验证/挂载尝试的结果。不读写 Avalonia 或磁盘，由调用方实现具体动作。</summary>
public sealed class XamlThemeApplyOutcome
{
    private XamlThemeApplyOutcome(bool succeeded, string? error, Exception? exception)
    {
        Succeeded = succeeded;
        Error = error;
        Exception = exception;
    }

    /// <summary>候选是否已构建并成功挂到当前资源宿主。</summary>
    public bool Succeeded { get; }
    /// <summary>面向用户的失败说明。</summary>
    public string? Error { get; }
    /// <summary>应用阶段的异常（若有）。</summary>
    public Exception? Exception { get; }

    /// <summary>构造成功结果。</summary>
    public static XamlThemeApplyOutcome Success() => new(true, null, null);

    /// <summary>构造失败结果；空错误会替换为通用说明。</summary>
    public static XamlThemeApplyOutcome Failure(string? error, Exception? exception = null)
        => new(false, string.IsNullOrWhiteSpace(error) ? "未知错误" : error, exception);
}

/// <summary>
/// 主题启用状态的小型事务：候选先离树构建并校验，成功挂到当前资源宿主后才保存启用列表。
/// 加载阶段失败不写盘；写盘失败恢复原列表与原样式对象；原样式也无法恢复时才退回内置 Fluent，
/// 并且只有 Fluent 真正挂载且保存成功才报告 FallbackApplied。安全模式/宿主不可用只能保存偏好。
/// 不读写 Avalonia 状态，以便通过委托直接验证成功、异常和回滚路径。
/// </summary>
public static class XamlThemeEnableTransaction
{
    /// <summary>回滚也失败时使用的已知内置主题 ID。</summary>
    public const string BuiltInFallbackThemeId = "classisland.fluent";

    /// <summary>在给定的状态、样式与 I/O 委托上执行一次启用状态变更。</summary>
    public static XamlThemeChangeResult Execute(
        IReadOnlyList<string> originalThemeIds,
        string themeId,
        bool enable,
        string themeDisplayName,
        Action<IReadOnlyList<string>> setEnabledThemes,
        Func<IReadOnlyList<string>, XamlThemeApplyOutcome> applyThemes,
        Action<IReadOnlyList<string>> persistThemes,
        Func<XamlThemeApplyOutcome> restoreOriginalThemes,
        string? deferredReason = null)
    {
        var original = originalThemeIds.ToArray();
        if (string.IsNullOrWhiteSpace(themeId))
            return new XamlThemeChangeResult(XamlThemeChangeStatus.Rejected, "无法切换主题：主题标识为空。");

        var candidate = CreateCandidate(original, themeId, enable, out var rejection);
        if (candidate is null)
            return new XamlThemeChangeResult(XamlThemeChangeStatus.Rejected, rejection!);
        if (candidate.SequenceEqual(original))
            return new XamlThemeChangeResult(XamlThemeChangeStatus.NoChange, "主题启用状态没有变化。");

        var action = enable ? "启用" : "关闭";
        var displayName = string.IsNullOrWhiteSpace(themeDisplayName) ? themeId : themeDisplayName;

        if (!string.IsNullOrWhiteSpace(deferredReason))
        {
            setEnabledThemes(candidate);
            try
            {
                persistThemes(candidate);
                return new XamlThemeChangeResult(
                    XamlThemeChangeStatus.PreferenceSaved,
                    $"已保存主题“{displayName}”的启用偏好，但未应用样式：{deferredReason}");
            }
            catch (Exception exception)
            {
                setEnabledThemes(original);
                return new XamlThemeChangeResult(
                    XamlThemeChangeStatus.RolledBack,
                    $"无法保存{action}主题“{displayName}”的启用偏好：{DescribeException(exception)}。已恢复原来的启用列表，主题样式未改变。",
                    exception);
            }
        }

        setEnabledThemes(candidate);
        XamlThemeApplyOutcome apply;
        try
        {
            apply = applyThemes(candidate) ?? XamlThemeApplyOutcome.Failure("主题应用未返回结果。");
        }
        catch (Exception exception)
        {
            apply = XamlThemeApplyOutcome.Failure(DescribeException(exception), exception);
        }

        if (apply.Succeeded)
        {
            try
            {
                persistThemes(candidate);
                return new XamlThemeChangeResult(
                    XamlThemeChangeStatus.Applied,
                    $"已{action}主题“{displayName}”。");
            }
            catch (Exception exception)
            {
                var candidateMessage = $"无法{action}主题“{displayName}”：{TrimError(DescribeException(exception))}。";
                return RestoreOrFallback(original, candidateMessage, exception,
                    setEnabledThemes, applyThemes, persistThemes, restoreOriginalThemes);
            }
        }

        var failedMessage = $"无法{action}主题“{displayName}”：{TrimError(apply.Error ?? "未知错误")}。";
        return RestoreOrFallback(original, failedMessage, apply.Exception,
            setEnabledThemes, applyThemes, persistThemes, restoreOriginalThemes);
    }

    /// <summary>将异常及内部异常消息拼成单行的具体错误文本。</summary>
    public static string DescribeException(Exception? exception)
    {
        if (exception is null)
            return "未知错误";

        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            var message = current.Message?.Trim();
            if (!string.IsNullOrWhiteSpace(message) && !messages.Contains(message))
                messages.Add(message);
        }

        return messages.Count > 0 ? string.Join(" → ", messages) : exception.GetType().Name;
    }

    private static XamlThemeChangeResult RestoreOrFallback(
        IReadOnlyList<string> original,
        string candidateMessage,
        Exception? candidateException,
        Action<IReadOnlyList<string>> setEnabledThemes,
        Func<IReadOnlyList<string>, XamlThemeApplyOutcome> applyThemes,
        Action<IReadOnlyList<string>> persistThemes,
        Func<XamlThemeApplyOutcome> restoreOriginalThemes)
    {
        string rollbackError;
        try
        {
            setEnabledThemes(original);
            var restore = restoreOriginalThemes();
            if (restore is not null && restore.Succeeded)
            {
                return new XamlThemeChangeResult(
                    XamlThemeChangeStatus.RolledBack,
                    candidateMessage + "已恢复原来的主题设置。",
                    candidateException);
            }
            rollbackError = restore?.Error ?? "恢复原主题样式未返回结果";
        }
        catch (Exception exception)
        {
            rollbackError = DescribeException(exception);
        }

        var fallback = new[] { BuiltInFallbackThemeId };
        try
        {
            setEnabledThemes(fallback);
            var fallbackApply = applyThemes(fallback) ?? XamlThemeApplyOutcome.Failure("内置主题应用未返回结果。");
            if (!fallbackApply.Succeeded)
            {
                return new XamlThemeChangeResult(
                    XamlThemeChangeStatus.Failed,
                    candidateMessage + $"恢复原主题设置也失败：{TrimError(rollbackError)}。" +
                    $"改用内置主题“Fluent”也失败：{TrimError(fallbackApply.Error ?? "未知错误")}。" +
                    "未更改磁盘上的主题配置，请检查主题文件后重试。",
                    fallbackApply.Exception ?? candidateException);
            }

            try
            {
                persistThemes(fallback);
            }
            catch (Exception persistException)
            {
                return new XamlThemeChangeResult(
                    XamlThemeChangeStatus.Failed,
                    candidateMessage + $"恢复原主题设置也失败：{TrimError(rollbackError)}。" +
                    $"已临时改用内置主题“Fluent”样式，但保存配置失败：{TrimError(DescribeException(persistException))}。" +
                    "磁盘保留最后一次可读配置，自动保存已暂停；请检查配置目录后重试或重启。",
                    persistException);
            }

            return new XamlThemeChangeResult(
                XamlThemeChangeStatus.FallbackApplied,
                candidateMessage + $"恢复原主题设置也失败：{TrimError(rollbackError)}。" +
                "已改用内置主题“Fluent”并保存配置，请检查主题文件后重试。",
                candidateException);
        }
        catch (Exception exception)
        {
            return new XamlThemeChangeResult(
                XamlThemeChangeStatus.Failed,
                candidateMessage + $"恢复原主题设置也失败：{TrimError(rollbackError)}。" +
                $"改用内置主题“Fluent”也失败：{TrimError(DescribeException(exception))}。" +
                "未更改磁盘上的主题配置，请检查主题文件后重试。",
                exception);
        }
    }

    private static List<string>? CreateCandidate(
        IReadOnlyList<string> original,
        string themeId,
        bool enable,
        out string? rejection)
    {
        rejection = null;
        var candidate = original.ToList();
        if (enable)
        {
            if (!candidate.Contains(themeId))
                candidate.Add(themeId);
            return candidate;
        }

        if (!candidate.Contains(themeId))
            return candidate;

        if (original.Count <= 1)
        {
            rejection = "您必须启用至少一个主题，以保证主界面有显示样式可用。";
            return null;
        }

        candidate.Remove(themeId);
        if (candidate.Count == 0)
        {
            rejection = "您必须启用至少一个主题，以保证主界面有显示样式可用。";
            return null;
        }

        return candidate;
    }

    private static string TrimError(string error) => error.TrimEnd('。', '.', ';', '；');
}
