using ExusiAI.Extension.Avalonia;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExusiAI.Desktop.Avalonia.Tests;

/// <summary>A4 局部：真实宿主的可等待挂起/恢复、串行与失败状态；不冒充上游整代保存或真实系统注销已完成。</summary>
public sealed class ClassIslandSessionHostTransitionTests
{
    [Fact]
    public async Task RequestSuspendedAsync_ReturnsRealPendingTask_AndDoesNotClaimSuspendedBeforeUpstreamCompletes()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new ClassIslandSessionHost(NullLogger.Instance, async () => { entered.SetResult(); await release.Task; }, () => Task.CompletedTask);
        var seen = new List<ClassIslandSessionStatus>();
        host.StatusChanged += () => seen.Add(host.Status);
        host.OnSessionReady();
        var pending = host.RequestSuspendedAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(pending.IsCompleted);
        Assert.Equal(ClassIslandSessionStatus.Suspending, host.Status);
        Assert.DoesNotContain(ClassIslandSessionStatus.Suspended, seen);
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ClassIslandSessionStatus.Suspended, host.Status);
        Assert.Equal([ClassIslandSessionStatus.Running, ClassIslandSessionStatus.Suspending, ClassIslandSessionStatus.Suspended], seen);
    }

    [Fact]
    public async Task SuspendException_IsRetainedAsTransitionFailed_NotRunningOrSuspended_AndNoBlindResumeOrRetry()
    {
        var suspendCalls = 0; var resumeCalls = 0;
        var host = new ClassIslandSessionHost(NullLogger.Instance,
            () => { suspendCalls++; return Task.FromException(new InvalidOperationException("upstream disposed after teardown")); },
            () => { resumeCalls++; return Task.CompletedTask; });
        host.OnSessionReady();
        await host.RequestSuspendedAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ClassIslandSessionStatus.TransitionFailed, host.Status);
        Assert.Contains("InvalidOperationException", host.LastTransitionError);
        Assert.Equal(1, suspendCalls);
        host.RequestRunning();
        await host.RequestSuspendedAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(80);
        Assert.Equal(0, resumeCalls);
        Assert.Equal(1, suspendCalls);
        Assert.Equal(ClassIslandSessionStatus.TransitionFailed, host.Status);
        Assert.NotNull(host.LastTransitionError);
    }

    [Fact]
    public async Task PendingSuspendThenRequestRunning_IsSerialized_ResumeStartsOnlyAfterSuspendCompletes()
    {
        var suspendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var suspendRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var host = new ClassIslandSessionHost(NullLogger.Instance,
            async () => { order.Add("suspend-enter"); suspendEntered.SetResult(); await suspendRelease.Task; order.Add("suspend-exit"); },
            () => { order.Add("resume"); resumeEntered.SetResult(); return Task.CompletedTask; });
        host.OnSessionReady();
        var pendingSuspend = host.RequestSuspendedAsync();
        await suspendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.RequestRunning();
        await Task.Delay(50);
        Assert.False(resumeEntered.Task.IsCompleted);
        Assert.Equal(ClassIslandSessionStatus.Suspending, host.Status);
        suspendRelease.SetResult();
        await pendingSuspend.WaitAsync(TimeSpan.FromSeconds(5));
        await resumeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntil(() => host.Status == ClassIslandSessionStatus.Running);
        Assert.Equal(["suspend-enter", "suspend-exit", "resume"], order);
        Assert.Equal(ClassIslandSessionStatus.Running, host.Status);
    }

    [Fact]
    public async Task ResumeException_DoesNotPretendSuspendedOrRunning_RecordsTransitionFailed()
    {
        var host = new ClassIslandSessionHost(NullLogger.Instance, () => Task.CompletedTask,
            () => Task.FromException(new IOException("resume partially disposed")));
        host.OnSessionReady();
        await host.RequestSuspendedAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ClassIslandSessionStatus.Suspended, host.Status);
        host.RequestRunning();
        await WaitUntil(() => host.Status == ClassIslandSessionStatus.TransitionFailed);
        Assert.Contains("resume partially disposed", host.LastTransitionError);
    }

    [Fact]
    public async Task StopPreparation_DoesNotTreatInProgressOrFailedTransitionAsNoChanges()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new ClassIslandSessionHost(NullLogger.Instance, async () => { entered.SetResult(); await release.Task; }, () => Task.CompletedTask);
        host.OnSessionReady();
        var pending = host.RequestSuspendedAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var whileTransition = await host.PrepareForStopAsync(ExusiAI.Extension.Abstractions.ExtensionStopReason.Exit, CancellationToken.None);
        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.TimedOut, whileTransition.Status);
        Assert.False(whileTransition.IsDurable);
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        var suspended = await host.PrepareForStopAsync(ExusiAI.Extension.Abstractions.ExtensionStopReason.Exit, CancellationToken.None);
        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.NoChanges, suspended.Status);

        var failed = new ClassIslandSessionHost(NullLogger.Instance,
            () => Task.FromException(new InvalidOperationException("disposed")), () => Task.CompletedTask);
        failed.OnSessionReady();
        await failed.RequestSuspendedAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var afterFailure = await failed.PrepareForStopAsync(ExusiAI.Extension.Abstractions.ExtensionStopReason.Exit, CancellationToken.None);
        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.Failed, afterFailure.Status);
        Assert.False(afterFailure.IsDurable);
        Assert.False(afterFailure.Retryable);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition() && Environment.TickCount64 < deadline) await Task.Delay(10);
        Assert.True(condition());
    }
}
