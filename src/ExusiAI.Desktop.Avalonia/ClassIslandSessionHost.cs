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
    private bool sessionReady;
    private bool desiredRunning = true;
    private bool shuttingDown;

    public ClassIslandSessionHost(ILogger logger) => this.logger = logger;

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
        if (!desiredRunning)
        {
            _ = RunOnUiAsync(SuspendCoreAsync);
        }
    }

    /// <summary>插件声明"会话应运行"；若已挂起则恢复。</summary>
    public void RequestRunning()
    {
        desiredRunning = true;
        if (shuttingDown)
        {
            return;
        }

        if (Status is ClassIslandSessionStatus.Suspended or ClassIslandSessionStatus.Stopped)
        {
            _ = RunOnUiAsync(ResumeCoreAsync);
        }
    }

    /// <summary>插件声明"会话应停止"；会话就绪后挂起，主窗口不受影响。</summary>
    public void RequestSuspended()
    {
        desiredRunning = false;
        if (shuttingDown || !sessionReady)
        {
            // 会话尚未就绪：就绪后 OnSessionReady 会补一次挂起，这里只记录意图。
            logger.LogInformation(
                "ClassIsland session suspend deferred (ready: {Ready}, status: {Status}).",
                sessionReady,
                Status);
            return;
        }

        if (Status == ClassIslandSessionStatus.Running)
        {
            _ = RunOnUiAsync(SuspendCoreAsync);
        }
    }

    /// <summary>宿主开始退出：不再接受挂起/恢复请求，交给上游正常停机。</summary>
    public void BeginShutdown()
    {
        shuttingDown = true;
        desiredRunning = false;
        SetStatus(ClassIslandSessionStatus.Stopped);
    }

    private async Task RunOnUiAsync(Func<Task> action)
    {
        try
        {
            await Dispatcher.UIThread.InvokeAsync(action);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "ClassIsland session transition failed.");
        }
    }

    private async Task SuspendCoreAsync()
    {
        if (!sessionReady || Status is ClassIslandSessionStatus.Suspended or ClassIslandSessionStatus.Stopped)
        {
            return;
        }

        if (Application.Current is not global::ClassIsland.App app)
        {
            return;
        }

        // 先置位，避免并发请求重复进入挂起流程；失败时回滚。
        SetStatus(ClassIslandSessionStatus.Suspended);
        logger.LogInformation("Suspending the embedded ClassIsland session.");
        try
        {
            await app.SuspendEmbeddedAsync();
            logger.LogInformation("ClassIsland session suspended; island hidden and services stopped.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "ClassIsland session suspend failed; keeping it running.");
            SetStatus(ClassIslandSessionStatus.Running);
        }
    }

    private async Task ResumeCoreAsync()
    {
        if (Application.Current is not global::ClassIsland.App app)
        {
            return;
        }

        SetStatus(ClassIslandSessionStatus.Starting);
        try
        {
            await app.ResumeEmbeddedAsync();
            SetStatus(ClassIslandSessionStatus.Running);
            logger.LogInformation("ClassIsland session resumed.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "ClassIsland session resume failed; staying suspended.");
            SetStatus(ClassIslandSessionStatus.Suspended);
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
