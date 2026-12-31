using ClassIsland.Services;
using ClassIsland.Shared.Enums;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExusiAI.ClassIsland.Tests;

public sealed class SettingsAccessGateTests
{
    private sealed class State
    {
        public SettingsAuthorizationContext Current = Ctx("fp-a", AuthorizeLevel.Admin, false);
        public int Calls;
        public readonly List<AuthorizeLevel> Levels = [];
        public Func<AuthorizeLevel, Task<bool>>? Reply;
    }

    private static SettingsAuthorizationContext Ctx(string fp, AuthorizeLevel level, bool disabled) => new(disabled, level, fp);

    private static SettingsAccessGate NewGate(State s) => new(() => s.Current,
        level =>
        {
            s.Calls++;
            s.Levels.Add(level);
            return s.Reply is null ? Task.FromResult(true) : s.Reply(level);
        }, NullLogger.Instance);

    [Fact]
    public async Task AuthorizedSnapshotIsReusedAfterOneCredentialCheck()
    {
        var s = new State();
        var gate = NewGate(s);

        Assert.True(await gate.EnsureAuthorizedAsync());
        Assert.True(await gate.EnsureAuthorizedAsync());

        Assert.Equal(1, s.Calls);
        Assert.Equal([AuthorizeLevel.Admin], s.Levels);
    }

    [Fact]
    public async Task ConcurrentCallersShareExactlyOneOutstandingAuthorize()
    {
        var s = new State();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Reply = _ => { entered.TrySetResult(); return release.Task; };
        var gate = NewGate(s);

        var first = gate.EnsureAuthorizedAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = gate.EnsureAuthorizedAsync();
        Assert.Equal(1, s.Calls);
        release.SetResult(true);
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, s.Calls);
    }

    [Fact]
    public async Task DenialDoesNotBecomeLeaseAndNextAttemptCanAskAgain()
    {
        var s = new State { Reply = _ => Task.FromResult(false) };
        var gate = NewGate(s);
        Assert.False(await gate.EnsureAuthorizedAsync());
        Assert.False(await gate.EnsureAuthorizedAsync());
        Assert.Equal(2, s.Calls);
    }

    [Fact]
    public async Task ExceptionIsContainedAsDenialAndRetryCanSucceed()
    {
        var s = new State { Reply = _ => throw new InvalidOperationException("模拟凭据服务故障") };
        var gate = NewGate(s);

        Assert.False(await gate.EnsureAuthorizedAsync());
        Assert.False(gate.IsAuthorizedForCurrentContext());
        s.Reply = _ => Task.FromResult(true);
        Assert.True(await gate.EnsureAuthorizedAsync());
        Assert.Equal(2, s.Calls);
    }

    [Fact]
    public async Task PolicyFingerprintChangeInvalidatesLeaseWithoutExplicitRevoke()
    {
        var s = new State();
        var gate = NewGate(s);
        Assert.True(await gate.EnsureAuthorizedAsync());

        s.Current = Ctx("fp-b", AuthorizeLevel.Admin, false);
        Assert.False(gate.IsAuthorizedForCurrentContext());
        Assert.True(await gate.EnsureAuthorizedAsync());
        Assert.Equal(2, s.Calls);
    }

    [Fact]
    public async Task DisableSettingsPolicyDeniesBeforeCallingCredentialService()
    {
        var s = new State { Current = Ctx("disabled", AuthorizeLevel.Admin, true) };
        var gate = NewGate(s);

        Assert.False(await gate.EnsureAuthorizedAsync());
        Assert.Equal(0, s.Calls);
    }

    [Fact]
    public async Task RevokeDuringPendingPromptMakesOldResultStaleAndLaterNewRequestRechecks()
    {
        var s = new State();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Reply = _ => { entered.TrySetResult(); return release.Task; };
        var gate = NewGate(s);
        var pending = gate.EnsureAuthorizedAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        gate.Invalidate();
        release.SetResult(true);
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(gate.IsAuthorizedForCurrentContext());
        Assert.Equal(1, s.Calls);

        s.Reply = _ => Task.FromResult(true);
        Assert.True(await gate.EnsureAuthorizedAsync());
        Assert.Equal(2, s.Calls);
    }

    [Fact]
    public async Task InvalidateDuringPendingPromptReleasesSlotForNewAuthorizationAndOldResultStaysStale()
    {
        var s = new State();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        s.Reply = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                return release.Task;
            }
            return Task.FromResult(true);
        };
        var gate = NewGate(s);
        var oldCall = gate.EnsureAuthorizedAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, s.Calls);

        gate.Invalidate(); // 页面隐藏/离开：旧弹框仍开着，但新进入意图不得被它占用等待槽
        var freshCall = gate.EnsureAuthorizedAsync();
        Assert.True(await freshCall.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, s.Calls);
        Assert.True(gate.IsAuthorizedForCurrentContext());

        release.SetResult(true);
        Assert.False(await oldCall.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(gate.IsAuthorizedForCurrentContext()); // 旧任务迟到完成不能清掉新一代的授权
        Assert.Equal(2, s.Calls);
    }

    [Fact]
    public async Task ContextChangeDuringPendingPromptStartsFreshFlightForNewPolicy()
    {
        var s = new State();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        s.Reply = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                return release.Task;
            }
            return Task.FromResult(true);
        };
        var gate = NewGate(s);
        var oldCall = gate.EnsureAuthorizedAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        s.Current = Ctx("fp-new-policy", AuthorizeLevel.Admin, false);
        var freshCall = gate.EnsureAuthorizedAsync();
        Assert.True(await freshCall.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, s.Calls);
        release.SetResult(true);
        Assert.False(await oldCall.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(gate.IsAuthorizedForCurrentContext());
        Assert.Equal(2, s.Calls);
    }

    [Fact]
    public async Task ContextChangeDuringPendingPromptCannotGrantOldCaller()
    {
        var s = new State();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Reply = _ => { entered.TrySetResult(); return release.Task; };
        var gate = NewGate(s);
        var oldCall = gate.EnsureAuthorizedAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        s.Current = Ctx("new-policy", AuthorizeLevel.Admin, false);
        release.SetResult(true);
        Assert.False(await oldCall.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(gate.IsAuthorizedForCurrentContext());
    }

    [Fact]
    public async Task ContextAwayAndBackWhilePromptPending_OldGrantCannotResurrectOrAuthorizeCaller()
    {
        var s = new State { Current = Ctx("policy-a", AuthorizeLevel.Admin, false) };
        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replyCalls = 0;
        s.Reply = _ =>
        {
            var call = Interlocked.Increment(ref replyCalls);
            if (call == 1) { enteredA.TrySetResult(); return releaseA.Task; }
            if (call == 2) { enteredB.TrySetResult(); return releaseB.Task; }
            return Task.FromResult(true);
        };
        var gate = NewGate(s);
        var oldA = gate.EnsureAuthorizedAsync();
        await enteredA.Task.WaitAsync(TimeSpan.FromSeconds(2));

        s.Current = Ctx("policy-b", AuthorizeLevel.Admin, false);
        var callB = gate.EnsureAuthorizedAsync();
        await enteredB.Task.WaitAsync(TimeSpan.FromSeconds(2));
        s.Current = Ctx("policy-a", AuthorizeLevel.Admin, false);
        releaseB.SetResult(true);
        Assert.False(await callB.WaitAsync(TimeSpan.FromSeconds(2)));

        releaseA.SetResult(true);
        Assert.False(await oldA.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(gate.IsAuthorizedForCurrentContext());
        Assert.Equal(2, s.Calls);
    }

    [Fact]
    public async Task RevertingFingerprintAfterObservedChange_RequiresFreshAuthorizationAndDoesNotResurrectLease()
    {
        var s = new State { Current = Ctx("policy-a", AuthorizeLevel.Admin, false) };
        var enteredB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replyCalls = 0;
        s.Reply = _ =>
        {
            var call = Interlocked.Increment(ref replyCalls);
            if (call == 1) return Task.FromResult(true);
            if (call == 2) { enteredB.TrySetResult(); return releaseB.Task; }
            return Task.FromResult(true);
        };
        var gate = NewGate(s);
        Assert.True(await gate.EnsureAuthorizedAsync());
        Assert.True(gate.IsAuthorizedForCurrentContext());

        s.Current = Ctx("policy-b", AuthorizeLevel.Admin, false);
        var pendingB = gate.EnsureAuthorizedAsync();
        await enteredB.Task.WaitAsync(TimeSpan.FromSeconds(2));
        s.Current = Ctx("policy-a", AuthorizeLevel.Admin, false);

        Assert.True(await gate.EnsureAuthorizedAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(3, s.Calls);
        Assert.True(gate.IsAuthorizedForCurrentContext());
        releaseB.SetResult(true);
        Assert.False(await pendingB.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(gate.IsAuthorizedForCurrentContext());
        Assert.Equal(3, s.Calls);
    }
    [Fact]
    public async Task CancelingCallerWaitStopsThatCallerWithoutCancelingSharedAuthorization()
    {
        var s = new State();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Reply = _ => { entered.TrySetResult(); return release.Task; };
        var gate = NewGate(s);
        using var cancellation = new CancellationTokenSource();
        var waitingCaller = gate.EnsureAuthorizedAsync(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        cancellation.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingCaller.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(gate.IsAuthorizedForCurrentContext());
        }
        finally
        {
            release.TrySetResult(true);
        }

        Assert.True(await gate.EnsureAuthorizedAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(gate.IsAuthorizedForCurrentContext());
        Assert.Equal(1, s.Calls);
    }
}
