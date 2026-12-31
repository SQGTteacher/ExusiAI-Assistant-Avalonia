using System.Diagnostics;
using ExusiAI.Infrastructure;

namespace ExusiAI.Desktop.Avalonia.Tests;

/// <summary>
/// 真正启动构建出来的 ExusiAI 宿主 exe 作为候选：验证 Program 在任何 App/服务初始化前
/// 阻塞在 armed 等锁阶段，取消由候选自行退出，并且未提交的 Mutex 释放不会让它启动。
/// 不驱动真实 UI 的 RestartHostAsync，也不触碰默认数据根。
/// </summary>
[Collection("HostProcessEnvironment")]
public sealed class RestartCandidateGateHostTests
{
    [Fact]
    public async Task RealHostCandidateArmsBeforeAnyDataSideEffectAndSelfExitsOnCancel()
    {
        var root = NewRoot();
        var executable = Path.Combine(AppContext.BaseDirectory, "ExusiAI.Desktop.Avalonia.exe");
        Assert.True(File.Exists(executable), $"找不到待测宿主 exe：{executable}");
        using var parent = new HeldMutex(DataRootIsolation.GetSingleInstanceMutexName(root));
        RestartSuccessorAttempt? attempt = null;
        var parentReleased = false;
        try
        {
            attempt = Program.StartRestartSuccessor([], root, executable);
            var armed = await Task.Run(() => attempt.WaitForArmed(TimeSpan.FromSeconds(20)));
            Assert.True(armed.IsArmed, $"候选未发出 armed：{armed.Outcome}，退出码 {armed.ExitCode}");
            Assert.True(attempt.IsProcessAlive);
            Assert.False(Directory.Exists(root), "候选在 armed 前不得初始化 AppPaths、设置或任何数据根内容。");

            // 不发 Kill：父仍持有 Mutex。先发 cancel 再在同属主线程释放 Mutex，即使两个事件同时满足也只能退出。
            attempt.SignalCancel();
            parent.Release();
            parentReleased = true;
            Assert.True(await Task.Run(() => attempt.WaitForExitAfterCancel(TimeSpan.FromSeconds(10))),
                "取消后候选必须自行退出，而不是依赖 Kill 或 30 秒 Mutex 等待。");
            Assert.Equal(0, attempt.Process.ExitCode);
            Assert.False(Directory.Exists(root));

            using var probe = new Mutex(false, DataRootIsolation.GetSingleInstanceMutexName(root));
            Assert.True(probe.WaitOne(0), "候选被取消后不能再持有同名 Mutex。");
            probe.ReleaseMutex();
        }
        finally
        {
            try
            {
                if (attempt is not null)
                {
                    if (!attempt.Process.HasExited)
                        attempt.Process.Kill();
                    attempt.Dispose();
                }
            }
            catch (Exception)
            {
            }

            if (!parentReleased)
                parent.Release();
        }
    }

    [Fact]
    public async Task RealHostCandidateDoesNotStartWhenMutexIsReleasedWithoutCommit()
    {
        var root = NewRoot();
        var executable = Path.Combine(AppContext.BaseDirectory, "ExusiAI.Desktop.Avalonia.exe");
        Assert.True(File.Exists(executable), $"找不到待测宿主 exe：{executable}");
        using var parent = new HeldMutex(DataRootIsolation.GetSingleInstanceMutexName(root));
        RestartSuccessorAttempt? attempt = null;
        try
        {
            attempt = Program.StartRestartSuccessor([], root, executable);
            var armed = await Task.Run(() => attempt.WaitForArmed(TimeSpan.FromSeconds(20)));
            Assert.True(armed.IsArmed, $"候选未发出 armed：{armed.Outcome}，退出码 {armed.ExitCode}");

            // 模拟旧实例未经提交就释放锁：候选会短暂取得 Mutex，但必须归还并退出、不能启动 App。
            parent.Release();
            Assert.True(await Task.Run(() => attempt.WaitForExitAfterCancel(TimeSpan.FromSeconds(10))),
                "未看到 commit 的候选必须立即退出，不能继续 App 初始化。");
            Assert.Equal(0, attempt.Process.ExitCode);
            Assert.False(Directory.Exists(root), "未获提交的候选不得初始化或写盘。");
            using var probe = new Mutex(false, DataRootIsolation.GetSingleInstanceMutexName(root));
            Assert.True(probe.WaitOne(0), "候选退出前必须归还未提交的 Mutex 所有权。");
            probe.ReleaseMutex();
        }
        finally
        {
            try
            {
                if (attempt is not null)
                {
                    if (!attempt.Process.HasExited)
                        attempt.Process.Kill();
                    attempt.Dispose();
                }
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>xUnit 的 await 会切线程；Mutex 必须在同一个专用线程上取得并释放。</summary>
    private sealed class HeldMutex : IDisposable
    {
        private readonly ManualResetEventSlim ready = new(false);
        private readonly ManualResetEventSlim release = new(false);
        private readonly Thread thread;
        private int released;

        public HeldMutex(string name)
        {
            thread = new Thread(() =>
            {
                using var mutex = new Mutex(true, name, out var createdNew);
                if (!createdNew)
                {
                    ready.Set();
                    return;
                }

                ready.Set();
                release.Wait();
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                }
            }) { IsBackground = true };
            thread.Start();
            if (!ready.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("等待测试 Mutex 属主线程启动超时。");
            if (!thread.IsAlive)
                throw new InvalidOperationException("测试用同名 Mutex 已被其他实例占用。");
        }

        public void Release()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
                return;
            release.Set();
            if (!thread.Join(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("等待测试 Mutex 属主线程释放超时。");
        }

        public void Dispose()
        {
            if (Volatile.Read(ref released) == 0)
                Release();
            release.Dispose();
            ready.Dispose();
        }
    }

    private static string NewRoot() =>
        Path.Combine(AppContext.BaseDirectory, "restart-gate-" + Guid.NewGuid().ToString("N"));
}
