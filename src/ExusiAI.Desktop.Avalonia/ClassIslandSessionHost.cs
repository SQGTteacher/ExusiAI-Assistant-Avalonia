using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using ExusiAI.Extension.Avalonia;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// ClassIsland 会话的宿主门面。插件通过 <see cref="IClassIslandSessionControl"/> 只表达意图，
/// 这里统一处理启动时序：会话仍由上游生命周期启动，插件禁用时在会话就绪后再挂起，
/// 避免插件与会话启动互相等待。
/// </summary>
internal sealed class ClassIslandSessionHost : IClassIslandSessionControl
{
    private readonly ILogger logger;
    private readonly object preparationGate = new();
    private bool sessionReady;
    private bool desiredRunning = true;
    private bool shuttingDown;
    private long stopPreparationSequence;
    private long activeStopPreparationId;
    private bool stopPrepared;
    private readonly SemaphoreSlim transitionGate = new(1, 1);
    private readonly Func<Task>? suspendForTests;
    private readonly Func<Task>? resumeForTests;
    private readonly Action? releasePreparedForTests;

    public string? LastTransitionError { get; private set; }

    public ClassIslandSessionHost(ILogger logger) => this.logger = logger;

    /// <summary>仅测试：替代上游服务和 UI 调度，验证真实等待、状态/异常/串行；生产仍走上游同一挂起保存实现。</summary>
    internal ClassIslandSessionHost(ILogger logger, Func<Task> suspend, Func<Task> resume, Action? releasePreparedForTests = null)
    {
        this.logger = logger;
        suspendForTests = suspend;
        resumeForTests = resume;
        this.releasePreparedForTests = releasePreparedForTests;
    }

    public ClassIslandSessionStatus Status { get; private set; } = ClassIslandSessionStatus.Unknown;

    public event Action? StatusChanged;

    /// <summary>上游开始启动会话时由宿主调用。</summary>
    public void MarkStarting() => SetStatus(ClassIslandSessionStatus.Starting);

    /// <summary>上游会话启动完成后由宿主调用；此时才允许挂起/恢复。</summary>
    public void OnSessionReady()
    {
        sessionReady = true;
        SetStatus(ClassIslandSessionStatus.Running);
        logger.LogInformation("ClassIsland session ready; desired running: {Desired}.", desiredRunning);
        bool shouldSuspend;
        lock (preparationGate) shouldSuspend = !desiredRunning;
        if (shouldSuspend)
        {
            _ = RunTransitionObservedAsync(requestResume: false);
        }
    }

    /// <summary>插件声明"会话应运行"；若已挂起则恢复。</summary>
    public void RequestRunning()
    {
        lock (preparationGate)
        {
            desiredRunning = true;
            if (shuttingDown || Status is ClassIslandSessionStatus.Stopped or ClassIslandSessionStatus.TransitionFailed) return;
        }
        _ = RunTransitionObservedAsync(requestResume: true);
    }

    /// <summary>插件声明"会话应停止"；会话就绪后挂起，主窗口不受影响。</summary>
    public void RequestSuspended()
    {
        _ = RequestSuspendedAsync();
    }

    /// <summary>返回真实挂起事务任务，调用方可等待但不会阻塞 UI 释放锁外的状态回调；重复请求共享同一串行门。</summary>
    public async Task RequestSuspendedAsync()
    {
        lock (preparationGate)
        {
            desiredRunning = false;
            if (shuttingDown || !sessionReady)
            {
                logger.LogInformation(
                    "ClassIsland session suspend deferred (ready: {Ready}, status: {Status}).",
                    sessionReady, Status);
                return;
            }
        }
        await RunTransitionObservedAsync(requestResume: false).ConfigureAwait(false);
    }

    /// <summary>宿主开始退出：不再接受挂起/恢复请求，交给上游正常停机。</summary>
    public void BeginShutdown()
    {
        shuttingDown = true;
        desiredRunning = false;
        lock (preparationGate) LastTransitionError = "宿主正在退出，ClassIsland 会话已停止接受恢复。";
        SetStatus(ClassIslandSessionStatus.Stopped);
    }

    /// <summary>仅运行中的会话需要整代预存；未启动、正在启动或已挂起都无改动可保存。</summary>
    public Task<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult> PrepareForStopAsync(
        ExusiAI.Extension.Abstractions.ExtensionStopReason reason, CancellationToken cancellationToken)
    {
        long id;
        lock (preparationGate)
        {
            if (shuttingDown || !sessionReady || Status != ClassIslandSessionStatus.Running)
            {
                // 只有确实未运行/已挂起才是无改动。挂起或恢复正在执行/已失败时底层状态仍在变化或不确定，
                // 不能返回 NoChanges 让退出后续直接拆掉可能仍可写且尚未整代保存的服务。
                if (Status is ClassIslandSessionStatus.Suspending or ClassIslandSessionStatus.Resuming)
                    return Task.FromResult(ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.TimedOut("ClassIsland 正在挂起或恢复，状态尚未稳定；本次未提交退出，请稍后重试。"));
                if (Status == ClassIslandSessionStatus.TransitionFailed)
                    return Task.FromResult(new ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult(
                        ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.Failed,
                        "ClassIsland 上一轮挂起/恢复失败，状态不确定；不能确认已保存或已挂起，请重启宿主后再退出。",
                        Retryable: false));
                return Task.FromResult(ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.NoChanges);
            }
            if (cancellationToken.IsCancellationRequested)
                return Task.FromResult(ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.TimedOut("ClassIsland 状态保存等待已取消，应用保持运行。"));
            id = ++stopPreparationSequence;
            activeStopPreparationId = id;
            stopPrepared = false;
        }
        return PrepareCoreAsync(id, cancellationToken);
    }

    private async Task<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult> PrepareCoreAsync(long id, CancellationToken cancellationToken)
    {
        try
        {
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                lock (preparationGate)
                {
                    if (shuttingDown || !sessionReady || Status != ClassIslandSessionStatus.Running)
                    {
                        if (activeStopPreparationId == id) activeStopPreparationId = 0;
                        return ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.NoChanges;
                    }
                    if (activeStopPreparationId != id || cancellationToken.IsCancellationRequested)
                        return ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.TimedOut("本次 ClassIsland 状态准备已超时或被取消；应用保持运行。");
                }

                if (Application.Current is not global::ClassIsland.App app)
                    return ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.Failed("ClassIsland 应用不可用，未能保存当前状态。");

                try
                {
                    // UI 上下文仅进入等待/采集快照；冻结许可等待与正式原子提交让出 UI，失败只释放本次冻结。
                    await app.SaveEmbeddedStateForRestartAsync(cancellationToken).ConfigureAwait(true);
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "ClassIsland state preparation failed; keeping session running and editable.");
                    lock (preparationGate)
                    {
                        if (activeStopPreparationId == id) activeStopPreparationId = 0;
                    }
                    return ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.Failed("ClassIsland 当前状态未能保存，应用保持运行，可重试。");
                }

                lock (preparationGate)
                {
                    if (!shuttingDown && activeStopPreparationId == id && !cancellationToken.IsCancellationRequested
                        && Status == ClassIslandSessionStatus.Running)
                    {
                        stopPrepared = true;
                        return ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.Persisted;
                    }

                    // 迟到完成：准备已超时/取消或已被新一轮取代。立刻撤销本次写入冻结，不留下后台自动保存被冻结的会话。
                    try { app.ReleaseEmbeddedStateAfterCancelledRestartSave(); }
                    catch (Exception exception) { logger.LogWarning(exception, "Failed to release stale ClassIsland state freeze."); }
                    return ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.Failed("本次 ClassIsland 状态准备已失效，应用保持运行。");
                }
            });
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "ClassIsland stop preparation dispatch failed.");
            return ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.Failed("ClassIsland 状态准备失败，应用保持运行，可重试。");
        }
    }

    /// <summary>
    /// 已编号的系统注销预存原语（保留供可靠提交信号接入时复用）：在已确认会话运行且未挂起时同步做整代预存并登记冻结。
    /// 第24轮起未提交平台查询在 App 入口即时否决，不在查询内调用本方法；仅编号所有权回归直接执行。失败只记日志、不拆服务。
    /// </summary>
    public long PrepareForSystemShutdown()
    {
        long id;
        lock (preparationGate)
        {
            if (shuttingDown || !sessionReady || Status != ClassIslandSessionStatus.Running)
            {
                if (Status is ClassIslandSessionStatus.Suspending or ClassIslandSessionStatus.Resuming or ClassIslandSessionStatus.TransitionFailed)
                    logger.LogWarning("System shutdown ClassIsland save refused: session transition status is {Status}, not a confirmed Running/NoChanges state.", Status);
                return 0;
            }
            id = ++stopPreparationSequence;
            activeStopPreparationId = id;
            stopPrepared = false;
        }
        if (Application.Current is not global::ClassIsland.App app)
        {
            lock (preparationGate)
            {
                if (activeStopPreparationId == id) activeStopPreparationId = 0;
            }
            return 0;
        }
        try
        {
            app.SaveEmbeddedStateForRestart();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "System shutdown could not save the running ClassIsland state; leaving the session intact.");
            lock (preparationGate)
            {
                if (activeStopPreparationId == id) activeStopPreparationId = 0;
            }
            return 0;
        }
        lock (preparationGate)
        {
            if (!shuttingDown && activeStopPreparationId == id && Status == ClassIslandSessionStatus.Running)
            {
                stopPrepared = true;
                return id;
            }
        }
        try { app.ReleaseEmbeddedStateAfterCancelledRestartSave(); }
        catch (Exception exception) { logger.LogWarning(exception, "Failed to release stale system-shutdown ClassIsland state freeze."); }
        return 0;
    }

    /// <summary>只撤销指定编号的预存冻结；旧注销计时器不得清除后来挂起/停用或第二轮注销登记的冻结。</summary>
    public bool CancelSystemShutdownPreparation(long operationId)
    {
        bool release;
        lock (preparationGate)
        {
            if (operationId <= 0 || activeStopPreparationId != operationId)
                return false;
            activeStopPreparationId = 0;
            release = stopPrepared;
            stopPrepared = false;
        }
        if (release) ReleasePreparedStateAfterCancel();
        return true;
    }

    private void ReleasePreparedStateAfterCancel()
    {
        if (releasePreparedForTests is not null)
        {
            try { releasePreparedForTests(); }
            catch (Exception exception) { logger.LogWarning(exception, "Failed to release ClassIsland state freeze after cancelled stop preparation."); }
            return;
        }
        if (Application.Current is global::ClassIsland.App app)
        {
            try { app.ReleaseEmbeddedStateAfterCancelledRestartSave(); }
            catch (Exception exception) { logger.LogWarning(exception, "Failed to release ClassIsland state freeze after cancelled stop preparation."); }
        }
    }

    /// <summary>只释放当前这一代已确认的预存冻结；若保存仍在 UI 线程进行，则由其完成时的所有权检查自行释放。</summary>
    public void CancelStopPreparation()
    {
        bool release;
        lock (preparationGate)
        {
            activeStopPreparationId = 0;
            release = stopPrepared;
            stopPrepared = false;
        }
        if (!release) return;
        if (Application.Current is global::ClassIsland.App app)
        {
            try { app.ReleaseEmbeddedStateAfterCancelledRestartSave(); }
            catch (Exception exception) { logger.LogWarning(exception, "Failed to release ClassIsland state freeze after cancelled stop preparation."); }
        }
    }

    private async Task RunTransitionObservedAsync(bool requestResume)
    {
        await transitionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (shuttingDown) return;
            bool desired;
            lock (preparationGate) desired = desiredRunning;
            if (requestResume)
            {
                if (desired && Status == ClassIslandSessionStatus.Suspended) await ResumeCoreAsync().ConfigureAwait(false);
            }
            else if (!desired && Status == ClassIslandSessionStatus.Running)
            {
                await SuspendCoreAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            // 最后一道异常防线也必须保留故障：上游可能在抛异常前已释放服务，不能翻回 Running。
            RecordTransitionFailure("ClassIsland session transition failed", exception);
        }
        finally { transitionGate.Release(); }
    }

    private void RecordTransitionFailure(string message, Exception exception)
    {
        LastTransitionError = exception.GetType().Name + ": " + exception.Message;
        logger.LogError(exception, message + "; status={Status}. Recovery requires a fresh session/application instance.", Status);
        lock (preparationGate)
        {
            stopPrepared = false;
            activeStopPreparationId = 0;
        }
        SetStatus(ClassIslandSessionStatus.TransitionFailed);
    }

    private async Task SuspendCoreAsync()
    {
        SetStatus(ClassIslandSessionStatus.Suspending);
        LastTransitionError = null;
        logger.LogInformation("Suspending the embedded ClassIsland session.");
        try
        {
            if (suspendForTests is not null) await suspendForTests().ConfigureAwait(false);
            else
            {
                if (Application.Current is not global::ClassIsland.App app)
                    throw new InvalidOperationException("ClassIsland 应用服务当前不可用，不能确认挂起。");
                await Dispatcher.UIThread.InvokeAsync(() => app.SuspendEmbeddedAsync());
            }
            lock (preparationGate)
            {
                stopPrepared = false;
                activeStopPreparationId = 0;
            }
            // 只有上游任务真正正常完成后才宣称已挂起。
            SetStatus(ClassIslandSessionStatus.Suspended);
            logger.LogInformation("ClassIsland session suspended; island hidden and services stopped.");
        }
        catch (Exception exception)
        {
            RecordTransitionFailure("ClassIsland session suspend failed", exception);
        }
    }

    private async Task ResumeCoreAsync()
    {
        SetStatus(ClassIslandSessionStatus.Resuming);
        LastTransitionError = null;
        try
        {
            if (resumeForTests is not null) await resumeForTests().ConfigureAwait(false);
            else
            {
                if (Application.Current is not global::ClassIsland.App app)
                    throw new InvalidOperationException("ClassIsland 应用服务当前不可用，不能确认恢复。");
                await Dispatcher.UIThread.InvokeAsync(() => app.ResumeEmbeddedAsync());
            }
            SetStatus(ClassIslandSessionStatus.Running);
            logger.LogInformation("ClassIsland session resumed.");
        }
        catch (Exception exception)
        {
            RecordTransitionFailure("ClassIsland session resume failed; status is uncertain, not assumed Running/Suspended", exception);
        }
    }

    private void SetStatus(ClassIslandSessionStatus status)
    {
        if (Status == status)
        {
            return;
        }

        Status = status;
        StatusChanged?.Invoke();
    }
}
