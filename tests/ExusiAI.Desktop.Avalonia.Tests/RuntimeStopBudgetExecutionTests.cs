using System.Runtime.CompilerServices;

namespace ExusiAI.Desktop.Avalonia.Tests;

/// <summary>
/// A4 正常停机的真实异步等待边界回归：运行宿主调用的 App 方法，操作真实 Task/续延。
/// 不启动 Avalonia 消息循环；证明预算、传播与迟到故障观察，不代替真实插件Stop或进程退出证据。
/// </summary>
public sealed class RuntimeStopBudgetExecutionTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ShortBudget = TimeSpan.FromMilliseconds(30);

    [Fact]
    public async Task PendingStop_CompletesWithinBudget_ReturnsTrueAfterUnderlyingTaskFinishes()
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = App.AwaitRuntimeStopWithinBudgetAsync(stop.Task, Budget);

        Assert.False(waiting.IsCompleted);
        stop.SetResult();

        Assert.True(await waiting);
        Assert.True(stop.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task FaultedStop_WithinBudget_PropagatesOriginalFailureWithoutWaitingForTimeout()
    {
        var failure = new InvalidOperationException("fixture stop failure");
        var stop = Task.FromException(failure);

        var observed = await Assert.ThrowsAsync<InvalidOperationException>(
            () => App.AwaitRuntimeStopWithinBudgetAsync(stop, Budget));

        Assert.Same(failure, observed);
    }

    [Fact]
    public async Task TimedOutStopTask_AlreadyFaultedWithTimeoutException_IsPropagatedAsOriginalFailure()
    {
        var failure = new TimeoutException("fixture stop itself timed out");
        var stop = Task.FromException(failure);

        var observed = await Assert.ThrowsAsync<TimeoutException>(
            () => App.AwaitRuntimeStopWithinBudgetAsync(stop, Budget));

        // 这不是两秒预算到期：stop 已完成并带有原始 TimeoutException，必须保留同一故障对象。
        Assert.Same(failure, observed);
    }

    [Fact]
    public async Task CanceledStop_WithinBudget_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var stop = Task.FromCanceled(cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => App.AwaitRuntimeStopWithinBudgetAsync(stop, Budget));
    }

    [Fact]
    public async Task UnfinishedStop_ExceedsBudget_ReturnsFalseAndLateCompletionIsNotAwaited()
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var finishedInBudget = await App.AwaitRuntimeStopWithinBudgetAsync(stop.Task, ShortBudget);

        Assert.False(finishedInBudget);
        Assert.False(stop.Task.IsCompleted);
        stop.SetResult();
    }

    [Fact]
    public async Task RealBudgetExpiry_ReturnsAttachedLateFaultObservation_ThatObservesSubsequentFailure()
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var wait = await App.AwaitRuntimeStopWithObservationAsync(stop.Task, ShortBudget);

        Assert.False(wait.CompletedWithinBudget);
        var observation = Assert.IsAssignableFrom<Task>(wait.LateFaultObservation);
        Assert.False(stop.Task.IsCompleted);
        Assert.False(observation.IsCompleted);
        var failure = new TimeoutException("late stop failure after budget expiry");
        stop.SetException(failure);

        await observation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(observation.IsCompletedSuccessfully);
        Assert.Same(failure, stop.Task.Exception?.InnerException);
    }

    [Fact]
    public async Task LateStopFault_AfterTimeout_IsObservedByContinuationInsteadOfEscaping()
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observation = App.ObserveLateRuntimeStopFault(stop.Task);
        Assert.False(observation.IsCompleted);

        var failure = new InvalidOperationException("late fixture stop failure");
        stop.SetException(failure);

        await observation;
        Assert.True(observation.IsCompletedSuccessfully);
        Assert.Same(failure, stop.Task.Exception?.InnerException);
    }
    [Fact]
    public async Task IndependentCancellationFromRuntimePreparation_IsFailureNotCallerBudgetTimeout()
    {
        var observedToken = CancellationToken.None;
        var canceled = Task.FromCanceled<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult>(new CancellationToken(canceled: true));

        var result = await App.AwaitRuntimePreparationForStopAsync(token =>
        {
            observedToken = token;
            return canceled;
        }, TimeSpan.FromSeconds(30), "fixture cancellation message");

        Assert.False(observedToken.IsCancellationRequested);
        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.Failed, result.Status);
        Assert.NotEqual(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.TimedOut, result.Status);
        Assert.False(result.IsDurable);
    }

    [Fact]
    public async Task RealPreparationBudgetExpiry_RemainsTimeout()
    {
        var result = await App.AwaitRuntimePreparationForStopAsync(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("unreachable");
        }, ShortBudget, "fixture budget expiry message");

        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.TimedOut, result.Status);
        Assert.Equal("fixture budget expiry message", result.Message);
        Assert.False(result.IsDurable);
    }
    [Fact]
    public async Task IndependentFaultFromRuntimePreparation_BecomesRetryableFailureRatherThanTimeout()
    {
        var faulted = Task.FromException<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult>(
            new InvalidOperationException("fixture preparation fault"));

        var result = await App.AwaitRuntimePreparationForStopAsync(_ => faulted, Budget, "fixture cancellation message");

        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.Failed, result.Status);
        Assert.False(result.IsDurable);
        Assert.Contains("fixture preparation fault", result.Message);
    }

    [Fact]
    public async Task PreparationBudgetToken_RemainsSafeForStillRunningPreparationAfterTimeout()
    {
        var lateUse = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var result = await App.AwaitRuntimePreparationForStopAsync(async token =>
        {
            // 插件/底层保存可能忽略取消直到写入返回；预算超时不能让仍在运行的它使用已释放的令牌源。
            await Task.Delay(TimeSpan.FromMilliseconds(180));
            try
            {
                using var registration = token.Register(static () => { });
                lateUse.TrySetResult(true);
            }
            catch (Exception exception)
            {
                lateUse.TrySetException(exception);
            }
            throw new InvalidOperationException("late fixture preparation failure after budget expiry");
        }, TimeSpan.FromMilliseconds(30), "fixture budget expiry before late token use");

        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.TimedOut, result.Status);
        Assert.True(await lateUse.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }
    [Fact]
    public async Task PreparationTimeout_ReturnsLateFaultObservationThatObservesFailureAndReleasesBudgetAfterCompletion()
    {
        var preparation = new TaskCompletionSource<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var wait = await App.AwaitRuntimePreparationWithObservationAsync(_ => preparation.Task,
            TimeSpan.FromMilliseconds(30), "fixture structural preparation timeout");

        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.TimedOut, wait.Result.Status);
        var observation = Assert.IsAssignableFrom<Task>(wait.LateObservation);
        Assert.False(preparation.Task.IsCompleted);
        Assert.False(observation.IsCompleted);
        var failure = new InvalidOperationException("late fixture structural preparation failure");
        preparation.SetException(failure);

        await observation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(observation.IsCompletedSuccessfully);
        Assert.Same(failure, preparation.Task.Exception?.InnerException);
    }

    [Fact]
    public async Task PreparationWithinBudget_ReturnsDurableResultWithoutLateObservation()
    {
        var expected = ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.Persisted;
        var wait = await App.AwaitRuntimePreparationWithObservationAsync(_ => Task.FromResult(expected), Budget, "unused timeout message");

        Assert.Same(expected, wait.Result);
        Assert.True(wait.Result.IsDurable);
        Assert.Null(wait.LateObservation);
    }

    [Theory]
    [InlineData(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.Persisted)]
    [InlineData(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.NoChanges)]
    public async Task PreparationTimeout_LateDurableLease_IsRevokedExactlyOnce(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus status)
    {
        var lease = new CountingPreparationLease();
        var preparation = new TaskCompletionSource<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = await App.AwaitRuntimePreparationWithObservationAsync(_ => preparation.Task, ShortBudget, "budget expiry before late durable handle");
        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.TimedOut, wait.Result.Status);
        Assert.Null(wait.Result.Lease);
        var observation = Assert.IsAssignableFrom<Task>(wait.LateObservation);
        preparation.SetResult(new ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult(status) { Lease = lease });

        await observation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, lease.CancelCalls);
        Assert.Equal(0, lease.CancelFailures);
    }

    [Fact]
    public async Task PreparationTimeout_LateLeaseRevocationFailure_IsObservedAndLoggedWithoutEscapingOrRetrying()
    {
        var lease = new CountingPreparationLease { CancelFailure = new IOException("fixture lease revocation failed") };
        var preparation = new TaskCompletionSource<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger<App>();
        var wait = await App.AwaitRuntimePreparationWithObservationAsync(_ => preparation.Task, ShortBudget, "budget expiry before failing lease revocation", logger);
        var observation = Assert.IsAssignableFrom<Task>(wait.LateObservation);
        preparation.SetResult(new ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.Persisted) { Lease = lease });

        await observation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(observation.IsCompletedSuccessfully);
        Assert.Equal(1, lease.CancelCalls);
        Assert.Equal(1, lease.CancelFailures);
        Assert.Contains(logger.Messages, message => message.Contains("revoke", StringComparison.Ordinal) && message.Contains("fixture lease revocation failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PreparationWithinBudget_DurableLeaseRemainsOwnedBySuccessfulHostTransition()
    {
        var lease = new CountingPreparationLease();
        var expected = new ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.Persisted) { Lease = lease };
        var wait = await App.AwaitRuntimePreparationWithObservationAsync(_ => Task.FromResult(expected), Budget, "unused timeout message");

        Assert.Same(expected, wait.Result);
        Assert.Same(lease, wait.Result.Lease);
        Assert.Null(wait.LateObservation);
        Assert.Equal(0, lease.CancelCalls);
    }

    [Fact]
    public async Task PreparationBudgetExpiresSameInstantAsDurableResult_StillConsumesAndRevokesLateLease()
    {
        var lease = new CountingPreparationLease();
        var preparation = new TaskCompletionSource<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<CancellationToken, Task<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult>> prepare = token =>
        {
            // 在宿主预算的同一取消传播中交付成功；不能因结果任务此刻恰好已完成而丢弃句柄。
            token.Register(() => preparation.TrySetResult(new ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.Persisted) { Lease = lease }));
            return preparation.Task;
        };
        var wait = await App.AwaitRuntimePreparationWithObservationAsync(prepare, ShortBudget, "race at budget expiry");

        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.TimedOut, wait.Result.Status);
        Assert.Null(wait.Result.Lease);
        var observation = Assert.IsAssignableFrom<Task>(wait.LateObservation);
        await observation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, lease.CancelCalls);
    }

    [Fact]
    public async Task ProductionPreparationWrapper_RevokesLateLeaseEvenThoughHostReturnedTimeout()
    {
        var lease = new CountingPreparationLease();
        var preparation = new TaskCompletionSource<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = await App.AwaitRuntimePreparationForStopAsync(_ => preparation.Task, ShortBudget, "wrapper timeout before late success");
        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.TimedOut, result.Status);
        Assert.Null(result.Lease);
        preparation.SetResult(new ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.Persisted) { Lease = lease });

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (lease.CancelCalls == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(1, lease.CancelCalls);
        await Task.Delay(30);
        Assert.Equal(1, lease.CancelCalls);
    }

    [Fact]
    public async Task PreparationLateSuccess_CompletesReturnedObservationWithoutFailureOrFalseTimeout()
    {
        var preparation = new TaskCompletionSource<ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var wait = await App.AwaitRuntimePreparationWithObservationAsync(_ => preparation.Task,
            TimeSpan.FromMilliseconds(30), "fixture timeout awaiting late success");

        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.TimedOut, wait.Result.Status);
        var observation = Assert.IsAssignableFrom<Task>(wait.LateObservation);
        Assert.False(observation.IsCompleted);
        preparation.SetResult(ExusiAI.Extension.Abstractions.ExtensionStopPreparationResult.NoChanges);

        await observation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(observation.IsCompletedSuccessfully);
        Assert.True(preparation.Task.IsCompletedSuccessfully);
        Assert.Equal(ExusiAI.Extension.Abstractions.ExtensionStopPreparationStatus.NoChanges, (await preparation.Task).Status);
    }


    private sealed class CountingPreparationLease : ExusiAI.Extension.Abstractions.IExtensionStopPreparationLease
    {
        public int CancelCalls;
        public int CancelFailures;
        public Exception? CancelFailure;
        public Task CancelAsync()
        {
            Interlocked.Increment(ref CancelCalls);
            if (CancelFailure is not null)
            {
                Interlocked.Increment(ref CancelFailures);
                return Task.FromException(CancelFailure);
            }
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception) + (exception is null ? string.Empty : " | " + exception.Message));
    }
}


/// <summary>r74宿主设置页真实等待令牌生命周期：新代次取消旧等待，共享验证/新等待不被旧释放误取消。</summary>
public sealed class CancelableSettingsWaitTests
{
    [Fact]
    public async Task ReplacingWaitCancelsOldWaiterAndReleaseOfOldTokenCannotCancelReplacement()
    {
        var lifetime = new CancelableSettingsWait();
        var first = lifetime.Begin();
        var firstWaiter = Task.Delay(Timeout.InfiniteTimeSpan, first);

        var second = lifetime.Begin();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstWaiter.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(first.IsCancellationRequested);
        Assert.False(second.IsCancellationRequested);

        lifetime.Release(first); // 旧TryAttach可能晚于新Begin收尾，绝不能释放/取消新令牌
        var secondWaiter = Task.Delay(Timeout.InfiniteTimeSpan, second);
        Assert.False(secondWaiter.IsCompleted);

        lifetime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondWaiter.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(second.IsCancellationRequested);
        lifetime.Release(second);
    }
}
