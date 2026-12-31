using System;

namespace ClassIsland.Core.Models.XamlTheme;

/// <summary>一次 XAML 主题启用状态变更的结果。</summary>
public enum XamlThemeChangeStatus
{
    /// <summary>候选主题已加载、挂到当前资源宿主并保存启用列表。</summary>
    Applied,
    /// <summary>启停列表无变化，无需写盘或重挂样式。</summary>
    NoChange,
    /// <summary>调用参数/目标主题无效，未改变任何状态。</summary>
    Rejected,
    /// <summary>另一个切换正在进行，本次请求未改变任何状态。</summary>
    Busy,
    /// <summary>候选未生效（或写盘失败），已经恢复原启用列表和原样式；磁盘未被半成品覆盖。</summary>
    RolledBack,
    /// <summary>原样式无法恢复，内置 Fluent 样式已挂载并保存。</summary>
    FallbackApplied,
    /// <summary>失败，且存在未生效/未保存的状态；调用方必须阻止后续自动保存覆盖最后可读配置。</summary>
    Failed,
    /// <summary>仅保存了启用偏好，未应用样式（安全模式或资源宿主当前不可用），需要正常重启后生效。</summary>
    PreferenceSaved
}

/// <summary>一次 XAML 主题启用状态变更的原子执行结果。</summary>
public sealed class XamlThemeChangeResult
{
    /// <summary>记录状态、面向用户的消息及可选的失败异常。</summary>
    public XamlThemeChangeResult(XamlThemeChangeStatus status, string message, Exception? exception = null)
    {
        Status = status;
        Message = message;
        Exception = exception;
    }

    /// <summary>本次操作的结构化结果状态。</summary>
    public XamlThemeChangeStatus Status { get; }

    /// <summary>面向用户的结果说明。</summary>
    public string Message { get; }

    /// <summary>导致失败的异常（若有）。</summary>
    public Exception? Exception { get; }

    /// <summary>是否真正应用成功（包括无需改动的 NoChange）。仅保存偏好不算成功应用。</summary>
    public bool Succeeded => Status is XamlThemeChangeStatus.Applied or XamlThemeChangeStatus.NoChange;
}
