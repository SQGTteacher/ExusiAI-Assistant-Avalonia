namespace ExusiAI.Extension.Abstractions;

public interface IExtensionLogger
{
    void Information(string message);
    void Warning(string message);
    void Error(string message, Exception? exception = null);
}

public interface IExtensionContext
{
    string PackageId { get; }
    IExtensionLogger Logger { get; }
}

// Optional package location for plugins that load files alongside their assemblies.
public interface IExtensionPackageContext : IExtensionContext
{
    string PackageDirectory { get; }
}

public interface IExusiAIPlugin
{
    Task InitializeAsync(IExtensionContext context, CancellationToken cancellationToken);
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}


/// <summary>触发可选停机准备的原因；准备必须在摘页、清实例或提交重启前成功。</summary>
public enum ExtensionStopReason
{
    Exit,
    Restart,
    Disable,
    Uninstall
}

public enum ExtensionStopPreparationStatus
{
    NoChanges,
    Persisted,
    EphemeralOnly,
    Failed,
    TimedOut
}

/// <summary>逐项停机准备结果；Message 仅供 UI/脱敏日志，不包含作业正文或名单。</summary>
public sealed record ExtensionStopPreparationResult(
    ExtensionStopPreparationStatus Status,
    string? Message = null,
    bool Retryable = true)
{
    /// <summary>本轮成功准备的一次性取消句柄；只解冻这一轮、这些实例，旧句柄不能取消后来新开始的准备。</summary>
    public IExtensionStopPreparationLease? Lease { get; init; }
    public bool IsDurable => Status is ExtensionStopPreparationStatus.NoChanges or ExtensionStopPreparationStatus.Persisted;

    public static ExtensionStopPreparationResult NoChanges { get; } = new(ExtensionStopPreparationStatus.NoChanges);
    public static ExtensionStopPreparationResult Persisted { get; } = new(ExtensionStopPreparationStatus.Persisted);
    public static ExtensionStopPreparationResult Failed(string message) => new(ExtensionStopPreparationStatus.Failed, message);
    public static ExtensionStopPreparationResult TimedOut(string message) => new(ExtensionStopPreparationStatus.TimedOut, message);
}

public interface IExtensionStopPreparationLease
{
    /// <summary>幂等；若已有更新一轮准备，或参与者实例已更换，则不做任何事。</summary>
    Task CancelAsync();
}

/// <summary>
/// 可选插件停机屏障（旧插件无需实现）。实现方冻结修改并等待已开始的保存，在预算内把最后一份已提交
/// 内存快照落盘；成功提交后 Stop/Dispose 只清理，不得再次写可变状态。
/// </summary>
public interface IExtensionStopPreparation
{
    Task<ExtensionStopPreparationResult> PrepareForStopAsync(ExtensionStopReason reason, CancellationToken cancellationToken);

    /// <summary>准备失败、超时或宿主取消候选后恢复编辑；实现的旧后台任务不得覆盖恢复后的新版本。</summary>
    void CancelStopPreparation();
}

/// <summary>
/// Optional lifecycle for plugins that must retain process-scoped native state
/// while disabling all user-visible and background behavior.
/// </summary>
public interface ISuspendablePlugin : IExusiAIPlugin
{
    Task SuspendAsync(CancellationToken cancellationToken);
    Task ResumeAsync(CancellationToken cancellationToken);
}
