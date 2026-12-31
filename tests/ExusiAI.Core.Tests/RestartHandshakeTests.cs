using System.Diagnostics;
using ExusiAI.Infrastructure;

namespace ExusiAI.Core.Tests;

public sealed class RestartHandshakeTests
{
    [Fact]
    public async Task CandidateThatExitsAfter150msIsNotArmedAndOldInstanceIsNotCommitted()
    {
        using var channel = RestartHandshakeChannel.Create();
        using var process = StartPingProcess(2, exitCode: 37);

        var result = await Task.Run(() => channel.WaitForArmed(process, TimeSpan.FromSeconds(10)));

        Assert.Equal(RestartArmOutcome.ExitedBeforeArmed, result.Outcome);
        Assert.False(result.IsArmed);
        Assert.True(result.Elapsed > TimeSpan.FromMilliseconds(150));
        Assert.Equal(37, result.ExitCode);
    }

    [Fact]
    public async Task AliveWithoutArmedTimesOutInsteadOfBeingTreatedAsReady()
    {
        using var channel = RestartHandshakeChannel.Create();
        using var process = StartPingProcess(5, exitCode: 0);
        try
        {
            var result = await Task.Run(() => channel.WaitForArmed(process, TimeSpan.FromMilliseconds(350)));

            Assert.Equal(RestartArmOutcome.TimedOut, result.Outcome);
            Assert.False(result.IsArmed);
            Assert.False(process.HasExited);
            Assert.True(result.Elapsed >= TimeSpan.FromMilliseconds(300));
        }
        finally
        {
            KillQuietly(process);
        }
    }

    [Fact]
    public async Task ArmedSignalIsObservedOnlyWhileProcessIsStillAlive()
    {
        using var channel = RestartHandshakeChannel.Create();
        using var process = StartPingProcess(5, exitCode: 0);
        try
        {
            var signal = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300));
                channel.SignalArmed();
            });

            var result = await Task.Run(() => channel.WaitForArmed(process, TimeSpan.FromSeconds(5)));
            await signal;

            Assert.Equal(RestartArmOutcome.Armed, result.Outcome);
            Assert.True(result.IsArmed);
            Assert.True(result.Elapsed > TimeSpan.FromMilliseconds(250));
        }
        finally
        {
            KillQuietly(process);
        }
    }

    [Fact]
    public void ArmedAndExitRacingIsRejectedByLivenessRecheck()
    {
        using var channel = RestartHandshakeChannel.Create();
        using var process = StartPingProcess(0, exitCode: 9);
        Assert.True(process.WaitForExit(5000));
        channel.SignalArmed();

        var result = channel.WaitForArmed(process, TimeSpan.FromSeconds(1));

        Assert.Equal(RestartArmOutcome.ExitedBeforeArmed, result.Outcome);
        Assert.False(result.IsArmed);
        Assert.Equal(9, result.ExitCode);
    }

    [Fact]
    public async Task CancelledCandidateNeverAcquiresEvenWhenMutexBecomesAvailable()
    {
        var mutexName = UniqueMutexName();
        using var parentMutex = new Mutex(true, mutexName, out var createdNew);
        Assert.True(createdNew);
        using var channel = RestartHandshakeChannel.Create();

        var candidate = Task.Run(() =>
        {
            using var candidateMutex = new Mutex(false, mutexName);
            return channel.WaitForStartupOwnership(candidateMutex);
        });
        Assert.True(channel.WaitForArmedSignal(TimeSpan.FromSeconds(5)));

        channel.SignalCancel();
        parentMutex.ReleaseMutex();
        var outcome = await candidate.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RestartCandidateOutcome.Cancelled, outcome);
        Assert.True(parentMutex.WaitOne(0), "取消的候选不得保留 Mutex 所有权。");
        parentMutex.ReleaseMutex();
    }

    [Fact]
    public async Task MutexReleasedWithoutCommitDoesNotStartCandidate()
    {
        var mutexName = UniqueMutexName();
        using var parentMutex = new Mutex(true, mutexName, out var createdNew);
        Assert.True(createdNew);
        using var channel = RestartHandshakeChannel.Create();

        var candidate = Task.Run(() =>
        {
            using var candidateMutex = new Mutex(false, mutexName);
            return channel.WaitForStartupOwnership(candidateMutex);
        });
        Assert.True(channel.WaitForArmedSignal(TimeSpan.FromSeconds(5)));

        parentMutex.ReleaseMutex();
        var outcome = await candidate.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RestartCandidateOutcome.CommitNotSignaled, outcome);
        Assert.True(parentMutex.WaitOne(0), "未提交的释放已唤醒候选，但候选必须立即归还所有权并退出。");
        parentMutex.ReleaseMutex();
    }

    [Fact]
    public async Task OnlyCommittedMutexReleaseLetsCandidateAcquireOwnership()
    {
        var mutexName = UniqueMutexName();
        using var parentMutex = new Mutex(true, mutexName, out var createdNew);
        Assert.True(createdNew);
        using var channel = RestartHandshakeChannel.Create();

        var candidate = Task.Run(() =>
        {
            using var candidateMutex = new Mutex(false, mutexName);
            var outcome = channel.WaitForStartupOwnership(candidateMutex);
            if (outcome == RestartCandidateOutcome.Acquired)
                candidateMutex.ReleaseMutex();
            return outcome;
        });
        Assert.True(channel.WaitForArmedSignal(TimeSpan.FromSeconds(5)));

        channel.SignalCommit();
        parentMutex.ReleaseMutex();
        var outcome = await candidate.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RestartCandidateOutcome.Acquired, outcome);
        Assert.True(parentMutex.WaitOne(0), "候选释放后父测试线程可重新取得同名 Mutex。");
        parentMutex.ReleaseMutex();
    }

    [Fact]
    public void CancelledBeforeArmingDoesNotSignalArmed()
    {
        using var channel = RestartHandshakeChannel.Create();
        channel.SignalCancel();
        using var candidateMutex = new Mutex(false, UniqueMutexName());

        var outcome = channel.WaitForStartupOwnership(candidateMutex);

        Assert.Equal(RestartCandidateOutcome.Cancelled, outcome);
        Assert.False(channel.WaitForArmedSignal(TimeSpan.Zero));
    }

    [Fact]
    public async Task OwnerThreadDeathWithoutReleaseDoesNotStartUncommittedCandidate()
    {
        var mutexName = UniqueMutexName();
        using var owner = new AbandonedMutexOwner(mutexName);
        using var channel = RestartHandshakeChannel.Create();

        var candidate = Task.Run(() =>
        {
            using var candidateMutex = new Mutex(false, mutexName);
            return channel.WaitForStartupOwnership(candidateMutex);
        });
        Assert.True(channel.WaitForArmedSignal(TimeSpan.FromSeconds(5)));

        owner.Abandon();
        var outcome = await candidate.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RestartCandidateOutcome.CommitNotSignaled, outcome);
        using var probe = new Mutex(false, mutexName);
        Assert.True(probe.WaitOne(0), "未提交的 abandoned Mutex 被候选短暂接管后必须归还。");
        probe.ReleaseMutex();
    }

    [Fact]
    public async Task OwnerThreadDeathAfterCommitAbandonsMutexAndStartsCandidate()
    {
        var mutexName = UniqueMutexName();
        using var owner = new AbandonedMutexOwner(mutexName);
        using var channel = RestartHandshakeChannel.Create();

        var candidate = Task.Run(() =>
        {
            using var candidateMutex = new Mutex(false, mutexName);
            var outcome = channel.WaitForStartupOwnership(candidateMutex);
            if (outcome == RestartCandidateOutcome.Acquired)
                candidateMutex.ReleaseMutex();
            return outcome;
        });
        Assert.True(channel.WaitForArmedSignal(TimeSpan.FromSeconds(5)));

        channel.SignalCommit();
        owner.Abandon();
        var outcome = await candidate.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RestartCandidateOutcome.Acquired, outcome);
        using var probe = new Mutex(false, mutexName);
        Assert.True(probe.WaitOne(0));
        probe.ReleaseMutex();
    }

    [Fact]
    public void LateCandidateAfterCommittedParentExitCanAcquireAbandonedMutex()
    {
        var mutexName = UniqueMutexName();
        using var owner = new AbandonedMutexOwner(mutexName);
        using var channel = RestartHandshakeChannel.Create();
        using var exitedParent = StartPingProcess(1, exitCode: 0);
        Assert.True(exitedParent.WaitForExit(5000), "模拟父进程必须在候选恢复前退出。");
        // 模拟父进程在提交点设置 commit 后最终终止，候选直到此刻才恢复执行。
        channel.SignalCommit();
        owner.Abandon();
        using var candidateMutex = new Mutex(false, mutexName);

        var outcome = channel.WaitForStartupOwnership(candidateMutex, TimeSpan.FromSeconds(5), exitedParent);

        Assert.Equal(RestartCandidateOutcome.Acquired, outcome);
        candidateMutex.ReleaseMutex();
        using var probe = new Mutex(false, mutexName);
        Assert.True(probe.WaitOne(0), "已提交且父已退出的 abandoned Mutex 必须交给候选而非被误拒绝。");
        probe.ReleaseMutex();
    }

    [Fact]
    public void ExitedParentWithoutCommitIsStillRejectedWhenCandidateResumes()
    {
        using var channel = RestartHandshakeChannel.Create();
        using var exitedParent = StartPingProcess(1, exitCode: 0);
        Assert.True(exitedParent.WaitForExit(5000), "模拟父进程必须已退出。");
        using var candidateMutex = new Mutex(false, UniqueMutexName());

        var outcome = channel.WaitForStartupOwnership(candidateMutex, TimeSpan.FromSeconds(1), exitedParent);

        Assert.Equal(RestartCandidateOutcome.CommitNotSignaled, outcome);
    }

    /// <summary>专用线程拥有 Mutex；结束时故意不 Release，模拟父进程直接终止后的 abandoned Mutex。</summary>
    private sealed class AbandonedMutexOwner : IDisposable
    {
        private readonly ManualResetEventSlim ready = new(false);
        private readonly ManualResetEventSlim stop = new(false);
        private readonly Thread thread;
        private int disposed;

        public AbandonedMutexOwner(string name)
        {
            var acquired = false;
            thread = new Thread(() =>
            {
                var mutex = new Mutex(true, name, out var createdNew);
                acquired = createdNew;
                ready.Set();
                stop.Wait();
                // 不调用 ReleaseMutex，也不手动释放句柄：线程终止后内核将 Mutex 标记为 abandoned。
            }) { IsBackground = true };
            thread.Start();
            if (!ready.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("等待 Mutex 属主线程启动超时。");
            if (!acquired)
                throw new InvalidOperationException("测试用同名 Mutex 已被其他实例占用。");
        }

        public void Abandon()
        {
            stop.Set();
            if (!thread.Join(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("等待 Mutex 属主线程退出超时。");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            stop.Set();
            thread.Join(TimeSpan.FromSeconds(5));
            stop.Dispose();
            ready.Dispose();
        }
    }

    private static string UniqueMutexName() => "ExusiAI.RestartHandshakeTests." + Guid.NewGuid().ToString("N");

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (Exception)
        {
        }
    }

    private static Process StartPingProcess(int pings, int exitCode)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add($"ping -n {pings} 127.0.0.1 >nul & exit /b {exitCode}");
        return Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动测试子进程。");
    }
}