namespace ExusiAI.Extension.Avalonia;

/// <summary>ClassIsland 服务会话在宿主进程内的运行状态。</summary>
public enum ClassIslandSessionStatus
{
    /// <summary>宿主尚未报告状态（早期启动阶段）。</summary>
    Unknown,

    /// <summary>会话正在启动。</summary>
    Starting,

    /// <summary>挂起已开始但上游尚未完成；期间不宣称已经挂起，也不接受伪恢复。</summary>
    Suspending,

    /// <summary>恢复已开始但上游尚未确认；与挂起互斥串行。</summary>
    Resuming,

    /// <summary>上游挂起/恢复抛出或返回后状态不确定；禁止假装 Running，需重启宿主。</summary>
    TransitionFailed,

    /// <summary>会话运行中：信息岛、课表、组件、自动化服务都可用。</summary>
    Running,

    /// <summary>会话已挂起：信息岛消失、服务停止，但宿主进程与主窗口仍在。</summary>
    Suspended,

    /// <summary>宿主正在退出，会话不再接受恢复。</summary>
    Stopped,
}

/// <summary>
/// 由宿主实现的 ClassIsland 会话语义。插件只表达"希望会话运行/停止"的意图，
/// 真正的启动、挂起、恢复由宿主统一调度，避免插件与宿主启动时序互相踩踏。
/// </summary>
public interface IClassIslandSessionControl
{
    /// <summary>当前会话状态。</summary>
    ClassIslandSessionStatus Status { get; }

    /// <summary>最近一次挂起/恢复失败的可显示摘要；成功完成新事务后清除。默认旧实现没有该信息。</summary>
    string? LastTransitionError => null;

    /// <summary>状态变化回调（在宿主 UI 线程触发）。</summary>
    event Action? StatusChanged;

    /// <summary>请求会话保持运行；若已挂起则恢复。</summary>
    void RequestRunning();

    /// <summary>请求会话挂起；宿主主窗口不会因此关闭。</summary>
    void RequestSuspended();

    /// <summary>等待本次挂起真正完成（含排队在前面的事务）。默认适配旧实现，新实现必须返回真实任务。</summary>
    Task RequestSuspendedAsync() { RequestSuspended(); return Task.CompletedTask; }

    /// <summary>宿主退出/禁用/卸载前的可撤销预存；成功返回 Persisted 后本次退出应接续同一份冻结，不重复保存。</summary>
    Task<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult> PrepareForStopAsync(
        ExusiAI.Extension.Abstractions.ExtensionStopReason reason, CancellationToken cancellationToken)
        => Task.FromResult(ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.NoChanges);

    /// <summary>取消尚未提交的退出/禁用准备：释放预存写入冻结，恢复自动保存与编辑。</summary>
    void CancelStopPreparation() { }
}

/// <summary>
/// Avalonia 扩展的宿主侧入口。宿主在启动插件运行时之前把实现放进 <see cref="Session"/>，
/// 插件从共享程序集读取；插件包内的同名副本会被共享 ALC 忽略。
/// </summary>
public static class AvaloniaExtensionHost
{
    /// <summary>ClassIsland 会话控制器；宿主未注册时为 null。</summary>
    public static IClassIslandSessionControl? Session { get; set; }
}
