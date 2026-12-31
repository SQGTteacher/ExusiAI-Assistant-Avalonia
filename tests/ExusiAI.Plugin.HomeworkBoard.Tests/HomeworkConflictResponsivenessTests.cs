using System.Diagnostics;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>r81 风险一：可控慢盘不冻结 Avalonia UI 调度心跳；确认/重载仍只由后台者持有写归属并保持草稿。</summary>
public sealed class HomeworkConflictResponsivenessTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-conflict-heartbeat-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private static async Task<bool> WaitSignal(ManualResetEventSlim signal, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline && !signal.IsSet) await Task.Delay(15);
        return signal.IsSet;
    }

    private async Task<(HomeworkBoardSession Session, byte[] ExternalJson)> MakeFileConflict(string localDraft)
    {
        var date = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
        var settings = new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(date), ClassName = "默认班" };
        var store = new HomeworkStore(root);
        Assert.True(store.TrySaveSettings(settings, out var e), e);
        var session = new HomeworkBoardSession(store, new QuietLogger(), TimeSpan.FromMilliseconds(60));
        Assert.True(session.Load(), session.LastError);
        session.Day.Entry("chinese")!.Runs = [new RichRun { Text = "最初已保存版本" }];
        await session.SaveAsync();
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        var external = HomeworkDay.Create(date, "默认班", settings.VisibleSubjects, settings.Template);
        external.Entry("chinese")!.Runs = [new RichRun { Text = "另一个程序写入的外部版本" }];
        var externalJson = JsonSerializer.SerializeToUtf8Bytes(external);
        File.WriteAllBytes(store.DayPath(date), externalJson);
        session.Day.Entry("chinese")!.Runs = [new RichRun { Text = localDraft }];
        await session.SaveAsync();
        Assert.True(session.HasConflict, "夹具必须先进入真实文件冲突状态");
        return (session, externalJson);
    }

    [AvaloniaFact]
    public async Task SlowConfirmDisk_KeepsAvaloniaTimerHeartbeatAndOnlyCommitsDraftAfterRelease()
    {
        var (session, _) = await MakeFileConflict("确认时写入的本地完整草稿");
        using var _session = session;
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var hookArmed = true;
        session.Store.BeforeWriteForTests = path =>
        {
            if (hookArmed && path == session.Store.DayPath(session.CurrentDate))
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("慢盘确认测试未释放");
            }
        };
        var ticks = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => Interlocked.Increment(ref ticks);
        try
        {
            timer.Start();
            var confirm = session.ConfirmConflictRecoveryAsync();
            Assert.True(await WaitSignal(entered), "确认流程没有在工作线程进入慢盘写入");
            await Task.Delay(140);
            var observedWhileBlocked = Volatile.Read(ref ticks);
            Assert.True(observedWhileBlocked >= 2, "慢盘写盘期间UI调度器心跳未持续推进，ticks=" + observedWhileBlocked);
            Assert.False(confirm.IsCompleted, "磁盘写入尚未完成时不得报告确认成功");
            // 这段慢盘期间不读取需与Store同步的会话属性；它们会等待写归属，正是后台慢盘不冻结调度器的对照边界。
            release.Set();
            Assert.True(await confirm, session.LastError);
            Assert.False(session.HasConflict);
            var saved = new HomeworkStore(root).ReadDay(session.CurrentDate, new BoardSettings());
            Assert.Equal(HomeworkReadStatus.Valid, saved.Status);
            Assert.Equal("确认时写入的本地完整草稿", saved.Value!.Entry("chinese")!.PlainText);
        }
        finally
        {
            hookArmed = false; release.Set(); timer.Stop(); session.Store.BeforeWriteForTests = null;
        }
    }

    [AvaloniaFact]
    public async Task SlowReloadProbe_HoldsProtectionWithoutFreezingUIHeartbeatThenAppliesExternalVersionOnce()
    {
        var (session, externalJson) = await MakeFileConflict("重载前本地草稿不得提前丢失");
        using var _session = session;
        var date = session.CurrentDate;
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var hookArmed = true;
        session.Store.AfterReloadConflictReadForTests = () =>
        {
            if (hookArmed)
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("慢盘重载测试未释放");
            }
        };
        var ticks = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => Interlocked.Increment(ref ticks);
        try
        {
            timer.Start();
            var reload = session.ReloadAfterConflictAsync();
            Assert.True(await WaitSignal(entered), "重载流程没有在后台进入只读磁盘核对");
            await Task.Delay(140);
            var observedWhileBlocked = Volatile.Read(ref ticks);
            Assert.True(observedWhileBlocked >= 2, "慢盘重载期间UI调度器心跳未持续推进，ticks=" + observedWhileBlocked);
            Assert.False(reload.IsCompleted, "磁盘回读尚未完成时不得报告重载成功");
            // 慢盘期间心跳只验证Avalonia调度器；会话状态需同步等待提交，不在此处锁住UI线程。
            release.Set();
            Assert.True(await reload, session.LastError);
            Assert.False(session.HasConflict);
            Assert.Equal("另一个程序写入的外部版本", session.Day.Entry("chinese")!.PlainText);
            Assert.Equal(externalJson, File.ReadAllBytes(session.Store.DayPath(date)));
        }
        finally
        {
            hookArmed = false; release.Set(); timer.Stop(); session.Store.AfterReloadConflictReadForTests = null;
        }
    }

    private sealed class QuietLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
