using System.Diagnostics;
using System.Threading;

namespace ExusiAI.Infrastructure;

public enum RestartArmOutcome
{
    Armed,
    ExitedBeforeArmed,
    TimedOut,
}

public readonly record struct RestartArmWaitResult(RestartArmOutcome Outcome, TimeSpan Elapsed, int? ExitCode)
{
    public bool IsArmed => Outcome == RestartArmOutcome.Armed;
}

public enum RestartCandidateOutcome
{
    Acquired,
    Cancelled,
    CommitNotSignaled,
}

/// <summary>
/// 旧实例与带 -m 的继任候选之间的无窗口握手。候选在初始化 App 和服务之前只发出 armed
/// 并阻塞等待旧实例的单实例 Mutex；获得所有权后还必须看到旧实例在提交点发出的 commit。
/// cancel 由旧实例在放弃重启时发出，候选不依赖 Kill 成功也能在初始化前退出。事件按
/// 一次重启唯一命名，只通过子进程环境变量传递，不进入命令行。
/// </summary>
public sealed class RestartHandshakeChannel : IDisposable
{
    public const string EnvironmentVariable = "EXUSIAI_RESTART_HANDSHAKE";
    public const string ParentProcessVariable = "EXUSIAI_RESTART_PARENT_PID";
    public const string NamePrefix = "ExusiAI.RestartHandshake.";
    public static readonly TimeSpan DefaultOwnershipWaitTimeout = TimeSpan.FromMinutes(2);

    private readonly EventWaitHandle armedHandle;
    private readonly EventWaitHandle cancelHandle;
    private readonly EventWaitHandle commitHandle;
    private bool disposed;

    private RestartHandshakeChannel(string name, EventWaitHandle armed, EventWaitHandle cancel, EventWaitHandle commit)
    {
        Name = name;
        armedHandle = armed;
        cancelHandle = cancel;
        commitHandle = commit;
    }

    public string Name { get; }

    public static RestartHandshakeChannel Create()
    {
        var name = NamePrefix + Guid.NewGuid().ToString("N");
        EventWaitHandle? armed = null;
        EventWaitHandle? cancel = null;
        EventWaitHandle? commit = null;
        try
        {
            armed = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".armed", out _);
            cancel = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".cancel", out _);
            commit = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".commit", out _);
            return new RestartHandshakeChannel(name, armed, cancel, commit);
        }
        catch
        {
            armed?.Dispose();
            cancel?.Dispose();
            commit?.Dispose();
            throw;
        }
    }

    /// <summary>仅供候选进程按父进程放进环境变量的名字打开同一组命名事件。</summary>
    public static RestartHandshakeChannel? TryOpen(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || !OperatingSystem.IsWindows())
            return null;
        var guard = name.StartsWith(NamePrefix, StringComparison.Ordinal)
            ? name[NamePrefix.Length..]
            : string.Empty;
        if (guard.Length != 32 || guard.Any(character => !Uri.IsHexDigit(character)))
            return null;

        EventWaitHandle? armed = null;
        EventWaitHandle? cancel = null;
        EventWaitHandle? commit = null;
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name + ".armed", out armed) ||
                !EventWaitHandle.TryOpenExisting(name + ".cancel", out cancel) ||
                !EventWaitHandle.TryOpenExisting(name + ".commit", out commit))
            {
                armed?.Dispose();
                cancel?.Dispose();
                commit?.Dispose();
                return null;
            }

            return new RestartHandshakeChannel(name, armed, cancel, commit);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            armed?.Dispose();
            cancel?.Dispose();
            commit?.Dispose();
            return null;
        }
    }

    public void SignalArmed() => armedHandle.Set();

    /// <summary>测试和宿主诊断用：只等待 armed 信号本身，不代表候选仍然存活或已就绪。</summary>
    public bool WaitForArmedSignal(TimeSpan timeout) => armedHandle.WaitOne(timeout);

    public bool IsCancelled => cancelHandle.WaitOne(0);

    public void SignalCancel() => cancelHandle.Set();

    public void SignalCommit() => commitHandle.Set();

    public bool IsCommitSignaled => commitHandle.WaitOne(0);

    /// <summary>
    /// 旧实例等待候选真正进入等待器。Armed 只表示候选已经在 App/任何服务初始化之前
    /// 准备就绪并开始阻塞等锁，绝不表示继任窗口或会话已就绪。返回前复核候选仍存活，
    /// 避免事件与提前退出同时发生仍被当作可提交。
    /// </summary>
    public RestartArmWaitResult WaitForArmed(Process process, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            if (armedHandle.WaitOne(0))
                return HasExited(process)
                    ? new RestartArmWaitResult(RestartArmOutcome.ExitedBeforeArmed, stopwatch.Elapsed, TryGetExitCode(process))
                    : new RestartArmWaitResult(RestartArmOutcome.Armed, stopwatch.Elapsed, null);

            if (HasExited(process))
                return new RestartArmWaitResult(RestartArmOutcome.ExitedBeforeArmed, stopwatch.Elapsed, TryGetExitCode(process));

            var remaining = timeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
                return new RestartArmWaitResult(RestartArmOutcome.TimedOut, stopwatch.Elapsed, null);

            var slice = remaining < TimeSpan.FromMilliseconds(25) ? remaining : TimeSpan.FromMilliseconds(25);
            // 下一轮先复核 armed 后仍存活，再返回 Armed。
            armedHandle.WaitOne(slice);
        }
    }

    /// <summary>
    /// 只能在候选进程调用：确认未被取消后发出 armed，然后阻塞等待旧实例释放 Mutex。
    /// 只有提交点已经落子并成功取得所有权才返回 Acquired；取消或没有提交的释放都
    /// 必须释放可能的锁并退出，绝不继续初始化 App。
    /// </summary>
    public RestartCandidateOutcome WaitForStartupOwnership(Mutex mutex, TimeSpan? timeout = null, Process? parent = null)
    {
        ArgumentNullException.ThrowIfNull(mutex);
        var budget = timeout ?? DefaultOwnershipWaitTimeout;
        if (budget <= TimeSpan.Zero && budget != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (IsCancelled)
            return RestartCandidateOutcome.Cancelled;

        SignalArmed();
        WaitHandle[] waitHandles = [mutex, cancelHandle];
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (IsCancelled) return RestartCandidateOutcome.Cancelled;
            // 提交后旧实例可能刻意保留 Mutex 直到退出；候选恢复执行时父进程已退出并不代表未提交。
            // 只有“已退出且没有提交”才能提前拒绝；已提交则继续等 Mutex（含 abandoned 接管）并复核提交信号。
            if (parent is not null && HasExited(parent) && !IsCommitSignaled) return RestartCandidateOutcome.CommitNotSignaled;
            var remaining = budget == Timeout.InfiniteTimeSpan ? int.MaxValue : (long)(budget - clock.Elapsed).TotalMilliseconds;
            if (remaining <= 0) return RestartCandidateOutcome.Cancelled;
            var slice = (int)Math.Min(50, remaining);
            int index;
            try
            {
                index = WaitHandle.WaitAny(waitHandles, slice);
            }
            catch (AbandonedMutexException exception)
            {
                // WaitAny 在把已废弃的 Mutex 交给当前线程后抛异常。
                if (exception.MutexIndex != 0)
                    continue;
                index = 0;
            }

            if (index == WaitHandle.WaitTimeout) continue;
            if (index != 0 || IsCancelled)
            {
                if (index == 0)
                    TryReleaseMutex(mutex);
                return RestartCandidateOutcome.Cancelled;
            }

            if (!IsCommitSignaled)
            {
                TryReleaseMutex(mutex);
                return RestartCandidateOutcome.CommitNotSignaled;
            }

            return RestartCandidateOutcome.Acquired;
        }
    }

    private static void TryReleaseMutex(Mutex mutex)
    {
        try
        {
            mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static int? TryGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        armedHandle.Dispose();
        cancelHandle.Dispose();
        commitHandle.Dispose();
    }
}
