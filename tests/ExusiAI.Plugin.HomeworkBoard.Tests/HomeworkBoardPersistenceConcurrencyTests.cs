using System.Diagnostics;
using Avalonia.Headless.XUnit;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>P1-4：单写者、慢盘不卡输入、类别独立保存、快速 A-B-A 与迟到结果不覆盖新修订。</summary>
public sealed class HomeworkBoardPersistenceConcurrencyTests : IDisposable
{
    private static readonly DateOnly A = new(2026, 12, 20);
    private static readonly DateOnly B = new(2026, 12, 21);
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-p14-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void SetText(HomeworkBoardSession session, string text) =>
        session.Day.Entry("chinese")!.Runs = [new RichRun { Text = text }];

    private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    private static HomeworkDay Day(DateOnly date, string text)
    {
        var settings = new BoardSettings();
        var day = HomeworkDay.Create(date, string.Empty, settings.VisibleSubjects, settings.Template);
        day.Entry("chinese")!.Runs = [new RichRun { Text = text }];
        return day;
    }

    [AvaloniaFact]
    public async Task SlowDisk_DoesNotBlockInput_AndNewerImmutableSnapshotWins()
    {
        var store = new HomeworkStore(root);
        Assert.True(store.TrySaveSettings(new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(A) }, out var setupError), setupError);
        using var session = new HomeworkBoardSession(store, new SilentLogger(), TimeSpan.FromMilliseconds(90));
        Assert.True(session.Load());
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var hookArmed = true;
        store.BeforeWriteForTests = path =>
        {
            if (hookArmed && path == store.DayPath(session.CurrentDate))
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("慢盘测试未释放");
            }
        };
        try
        {
            SetText(session, "慢盘第一版");
            session.SaveDebounced();
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(4))), "第一版没有进入磁盘写入");

            var watch = Stopwatch.StartNew();
            SetText(session, "慢盘期间的新输入");
            session.UpdateSettings(s => s.ClassName = "慢盘期间仍可设置");
            session.SaveDebounced();
            watch.Stop();

            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(700), "慢盘占位时输入/设置调度被阻塞：" + watch.Elapsed);
            Assert.Equal(HomeworkSavePhase.Pending, session.SaveStatus.Phase);
            Assert.Equal("慢盘期间的新输入", session.Day.Entry("chinese")!.PlainText);
            release.Set();
            Assert.True(await WaitForAsync(() => session.SaveStatus.Phase == HomeworkSavePhase.Saved), "新修订未完成保存");

            var reloaded = new HomeworkStore(root).ReadDay(A, new BoardSettings());
            Assert.Equal(HomeworkReadStatus.Valid, reloaded.Status);
            Assert.Equal("慢盘期间的新输入", reloaded.Value!.Entry("chinese")!.PlainText);
            Assert.Equal("慢盘期间仍可设置", new HomeworkStore(root).ReadSettings().Value!.ClassName);
        }
        finally
        {
            hookArmed = false;
            release.Set();
            store.BeforeWriteForTests = null;
        }
    }

    [AvaloniaFact]
    public async Task SettingsOnlyFailure_DoesNotClaimDayWrite_OrCreateBlankDay_RetryWritesOnlySettings()
    {
        var store = new HomeworkStore(root);
        Assert.True(store.TrySaveSettings(new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(A) }, out var e), e);
        using var session = new HomeworkBoardSession(store, new SilentLogger(), TimeSpan.FromMilliseconds(70));
        Assert.True(session.Load());
        Assert.Equal(A, session.CurrentDate);
        Assert.False(File.Exists(store.DayPath(A)));
        store.BeforeWriteForTests = path => { if (path == store.SettingsPath) throw new IOException("simulated settings locked"); };

        session.UpdateSettings(s => s.ClassName = "只改变设置");
        Assert.True(await WaitForAsync(() => session.SaveStatus.Phase == HomeworkSavePhase.Failed), "设置写入失败没有进入 Failed");
        Assert.Contains("simulated settings locked", session.LastError);
        Assert.False(File.Exists(store.DayPath(A)), "仅设置保存失败不应创建空白作业档案");

        store.BeforeWriteForTests = null;
        Assert.True(await session.RetrySaveAsync());
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.False(File.Exists(store.DayPath(A)), "设置重试成功不应顺带创建空白作业档案");
        Assert.Equal("只改变设置", store.ReadSettings().Value!.ClassName);
    }

    [AvaloniaFact]
    public async Task RapidDateRequests_AreSerialized_AndFinalDateIsLastIntent_WithoutStaleOverwrite()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(A) };
        Assert.True(store.TrySaveSettings(settings, out var e1), e1);
        Assert.True(store.TrySaveDay(Day(A, "A 原始正文"), out var e2), e2);
        Assert.True(store.TrySaveDay(Day(B, "B 原始正文"), out var e3), e3);
        using var session = new HomeworkBoardSession(store, new SilentLogger(), TimeSpan.FromMilliseconds(110));
        Assert.True(session.Load());
        Assert.Equal(A, session.CurrentDate);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var hookArmed = true;
        store.BeforeWriteForTests = path =>
        {
            if (hookArmed && path == store.DayPath(A))
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("切日测试未释放");
            }
        };
        try
        {
            SetText(session, "A 最后修改必须落盘");
            session.SaveDebounced();
            var goB = session.GoToDayAsync(B);
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(4))), "旧日 A 尚未开始保存");
            var goBackA = session.GoToDayAsync(A);
            await Task.Delay(60);
            Assert.False(goB.IsCompleted);
            Assert.False(goBackA.IsCompleted, "快速后到的 A 请求必须排队而不是在 B 完成后被忽略");

            release.Set();
            Assert.True(await goB.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(B, session.CurrentDate);
            Assert.True(await goBackA.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(A, session.CurrentDate);
            Assert.Null(session.LastSavedAt);
            Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
            var aOnDisk = new HomeworkStore(root).ReadDay(A, new BoardSettings());
            Assert.Equal("A 最后修改必须落盘", aOnDisk.Value!.Entry("chinese")!.PlainText);
            Assert.Equal("B 原始正文", new HomeworkStore(root).ReadDay(B, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.Equal(HomeworkDay.Format(A), new HomeworkStore(root).ReadSettings().Value!.LastDate);
        }
        finally
        {
            hookArmed = false;
            release.Set();
            store.BeforeWriteForTests = null;
        }
    }

    [AvaloniaFact]
    public async Task OldSavedOutcome_CannotClearNewerPendingOrOverwriteWithStaleState()
    {
        var store = new HomeworkStore(root);
        Assert.True(store.TrySaveSettings(new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(A) }, out var e), e);
        using var session = new HomeworkBoardSession(store, new SilentLogger(), TimeSpan.FromMilliseconds(90));
        Assert.True(session.Load());
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        store.BeforeWriteForTests = path =>
        {
            if (path == store.DayPath(A)) { entered.Set(); release.Wait(TimeSpan.FromSeconds(8)); }
        };
        try
        {
            SetText(session, "旧修订");
            session.SaveDebounced();
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(4))));
            SetText(session, "更新修订");
            session.SaveDebounced();
            var newVersion = session.SaveStatus.Version;
            release.Set();
            Assert.True(await WaitForAsync(() => session.SaveStatus.Phase == HomeworkSavePhase.Saved), "新修订未完成保存");
            Assert.True(session.SaveStatus.Version > newVersion);
            Assert.Equal("更新修订", new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
        }
        finally
        {
            release.Set();
            store.BeforeWriteForTests = null;
        }
    }

    [AvaloniaFact]
    public async Task SwitchDay_SettingsCandidateFailure_KeepsSavedDayAndRetryOnlyPersistsDatePreference()
    {
        var store = new HomeworkStore(root);
        Assert.True(store.TrySaveSettings(new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(A) }, out var e1), e1);
        Assert.True(store.TrySaveDay(Day(A, "A 原始"), out var e2), e2);
        using var session = new HomeworkBoardSession(store, new SilentLogger(), TimeSpan.FromMilliseconds(90));
        Assert.True(session.Load());
        store.BeforeWriteForTests = path => { if (path == store.SettingsPath) throw new IOException("simulated settings locked on switch"); };

        SetText(session, "A 已编辑，切日前必须保存");
        session.SaveDebounced();
        Assert.True(await session.GoToDayAsync(B));
        Assert.Equal(B, session.CurrentDate);
        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
        Assert.Contains("simulated settings locked on switch", session.LastError);
        Assert.Contains("当天作业内容已保存", session.LastError);
        var aOnDisk = new HomeworkStore(root).ReadDay(A, new BoardSettings());
        Assert.Equal(HomeworkReadStatus.Valid, aOnDisk.Status);
        Assert.Equal("A 已编辑，切日前必须保存", aOnDisk.Value!.Entry("chinese")!.PlainText);
        Assert.False(File.Exists(store.DayPath(B)), "仅 LastDate 设置失败不应创建空白日档");
        Assert.Equal(HomeworkDay.Format(A), new HomeworkStore(root).ReadSettings().Value!.LastDate);

        store.BeforeWriteForTests = null;
        Assert.True(await session.RetrySaveAsync());
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.Null(session.LastError);
        Assert.False(File.Exists(store.DayPath(B)), "设置重试不应把未编辑的空白作业落盘");
        Assert.Equal(HomeworkDay.Format(B), new HomeworkStore(root).ReadSettings().Value!.LastDate);
    }

    [AvaloniaFact]
    public async Task PausedOldSnapshotBeforeWritePermission_LetsNewerSaveCommit_AndNeverOverwritesIt()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings
        {
            RememberLastDate = true,
            LastDate = HomeworkDay.Format(A),
            ClassName = "A 快照的设置",
        };
        Assert.True(store.TrySaveSettings(settings, out var setupError), setupError);
        using var session = new HomeworkBoardSession(store, new SilentLogger(), TimeSpan.FromSeconds(30));
        Assert.True(session.Load());
        Assert.Equal(A, session.CurrentDate);

        using var oldSnapshotPaused = new ManualResetEventSlim(false);
        using var releaseOldSnapshot = new ManualResetEventSlim(false);
        long pausedSequence = 0;
        session.BeforeSaveJobForTests = sequence =>
        {
            if (sequence <= 0) return;
            if (Interlocked.CompareExchange(ref pausedSequence, sequence, 0) != 0) return;
            oldSnapshotPaused.Set();
            if (!releaseOldSnapshot.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("旧快照 A 未被测试释放");
        };
        try
        {
            SetText(session, "A 旧快照正文");
            session.UpdateSettings(s => s.ClassName = "A 旧快照设置");
            var saveA = session.SaveAsync();
            Assert.True(oldSnapshotPaused.Wait(TimeSpan.FromSeconds(5)), "旧快照 A 未到达已捕获但尚未取得写许可的屏障");

            SetText(session, "B 新快照正文");
            session.UpdateSettings(s =>
            {
                s.ClassName = "B 新快照设置";
                s.LastDate = HomeworkDay.Format(B);
            });
            var saveB = session.SaveAsync();
            await saveB.WaitAsync(TimeSpan.FromSeconds(5)); // B 必须在 A 仍暂停时真实提交，不能依赖随机调度

            Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
            Assert.Equal("B 新快照正文", new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            var afterB = new HomeworkStore(root).ReadSettings().Value!;
            Assert.Equal("B 新快照设置", afterB.ClassName);
            Assert.Equal(HomeworkDay.Format(A), afterB.LastDate); // LastDate 始终记录当前加载日，不采用调用方写入的任意日期
            var dayBytesAfterB = File.ReadAllBytes(store.DayPath(A));
            var settingsBytesAfterB = File.ReadAllBytes(store.SettingsPath);

            releaseOldSnapshot.Set();
            await saveA.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(dayBytesAfterB, File.ReadAllBytes(store.DayPath(A)));
            Assert.Equal(settingsBytesAfterB, File.ReadAllBytes(store.SettingsPath));
            var reloadedStore = new HomeworkStore(root);
            Assert.Equal("B 新快照正文", reloadedStore.ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            var reloadedSettings = reloadedStore.ReadSettings().Value!;
            Assert.Equal("B 新快照设置", reloadedSettings.ClassName);
            Assert.Equal(HomeworkDay.Format(A), reloadedSettings.LastDate);
            Assert.Equal("B 新快照正文", session.Day.Entry("chinese")!.PlainText);
            Assert.Equal("B 新快照设置", session.Settings.ClassName);
            Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
            Assert.Null(session.LastError);
            Assert.True(session.LastSavedAt.HasValue);
            // 重新实例化后再保存一次 B 相同内容应走幂等，不再改写磁盘字节。
            using var reborn = new HomeworkBoardSession(reloadedStore, new SilentLogger(), TimeSpan.FromSeconds(30));
            Assert.True(reborn.Load());
            reborn.BeforeSaveJobForTests = null;
            reborn.UpdateSettings(s => s.ClassName = "B 新快照设置");
            Assert.True(await reborn.RetrySaveAsync());
            Assert.Equal(settingsBytesAfterB, File.ReadAllBytes(store.SettingsPath));
        }
        finally
        {
            releaseOldSnapshot.Set();
            session.BeforeSaveJobForTests = null;
        }
    }

    private sealed class SilentLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
