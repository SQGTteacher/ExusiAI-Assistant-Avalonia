using Avalonia.Headless.XUnit;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>
/// HomeworkBoardSession 的状态机与日期切换保存语义。
/// 重点覆盖：防抖快照/再次调度、切日取消旧代任务、旧代回调不污染新日期、
/// 显式保存的 pending/saved/failed 状态与失败重试。
/// </summary>
public sealed class HomeworkBoardSessionStateTests : IDisposable
{
    private static readonly DateOnly DayA = new(2026, 12, 20);
    private static readonly DateOnly DayB = new(2026, 12, 21);
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-session-" + Guid.NewGuid().ToString("N"));
    private readonly TestLogger logger = new();

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响测试结论。
        }
    }

    [AvaloniaFact]
    public void Load_StartsIdleForRememberedDate_WithoutSavedTimeOrError()
    {
        using var session = CreateSession(DayA);

        Assert.Equal(DayA, session.CurrentDate);
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
        Assert.Equal(DayA, session.SaveStatus.Date);
        Assert.Null(session.SaveStatus.SavedAt);
        Assert.Null(session.SaveStatus.Error);
        Assert.Null(session.LastSavedAt);
        Assert.Null(session.LastError);
        Assert.False(session.IsSavePending);
    }

    [AvaloniaFact]
    public async Task UpdateSettings_RaisesPending_ThenSavedWithTime()
    {
        using var session = CreateSession(DayA);
        var phases = new List<HomeworkSavePhase>();
        session.SaveStatusChanged += (_, _) => phases.Add(session.SaveStatus.Phase);

        session.UpdateSettings(settings => settings.ClassName = "一年级（2）班");

        // 这次事件必须在 UpdateSettings 返回前同步发出（UI 线程内）。
        Assert.Contains(HomeworkSavePhase.Pending, phases);
        Assert.True(await WaitForAsync(() => session.SaveStatus.Phase == HomeworkSavePhase.Saved));

        var status = session.SaveStatus;
        Assert.Equal(HomeworkSavePhase.Saved, status.Phase);
        Assert.Equal(DayA, status.Date);
        Assert.NotNull(status.SavedAt);
        Assert.Null(status.Error);
        Assert.Equal(status.SavedAt, session.LastSavedAt);
        Assert.Equal("一年级（2）班", new HomeworkStore(root).LoadSettings().ClassName);
        Assert.Contains(HomeworkSavePhase.Saved, phases);
    }

    [AvaloniaFact]
    public async Task GoToDay_InsideDebounceWindow_FlushesOldDay_AndNeverWritesNewDay()
    {
        using var session = CreateSession(DayA);
        SetChinese(session, "旧日内容");
        session.SaveDebounced();
        Assert.Equal(HomeworkSavePhase.Pending, session.SaveStatus.Phase);

        Assert.True(session.GoToDay(DayB));
        Assert.Equal(DayB, session.CurrentDate);
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
        Assert.Equal(DayB, session.SaveStatus.Date);
        Assert.Null(session.LastSavedAt);
        var versionAfterSwitch = session.SaveStatus.Version;

        // 等过防抖窗口：旧代的等待任务必须因 epoch 不符而直接退出，不能写 DayB。
        await Task.Delay(1200);

        var store = new HomeworkStore(root);
        Assert.True(File.Exists(store.DayPath(DayA)));
        Assert.False(File.Exists(store.DayPath(DayB)));
        Assert.Equal("旧日内容", ReadSubject(DayA, "chinese"));
        Assert.Equal(versionAfterSwitch, session.SaveStatus.Version);
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
        Assert.Equal(DayB, session.SaveStatus.Date);
        Assert.Null(session.LastSavedAt);
    }

    [AvaloniaFact]
    public async Task DebouncedSave_CapturesLatestRegisteredEditAtWriteTime_AndStaleSnapshotCannotOverwriteNewer()
    {
        using var session = CreateSession(DayA, TimeSpan.FromMilliseconds(250));
        SetChinese(session, "第一次登记的编辑");
        session.SaveDebounced();
        await Task.Delay(80);
        SetChinese(session, "第二次登记的新版本");
        session.SaveDebounced();

        Assert.True(await WaitForAsync(() => session.SaveStatus.Phase == HomeworkSavePhase.Saved));
        Assert.Equal("第二次登记的新版本", ReadSubject(DayA, "chinese"));

        // 显式保存同样走单写者，并携带登记后的最新活内容。
        SetChinese(session, "显式保存的最新版本");
        session.Save();
        Assert.Equal("显式保存的最新版本", ReadSubject(DayA, "chinese"));
    }

    [AvaloniaFact]
    public async Task Save_SupersedesPendingDebounce_AndStaleTaskCannotChangeStatus()
    {
        using var session = CreateSession(DayA);
        SetChinese(session, "第一版");
        session.SaveDebounced();
        SetChinese(session, "第二版");

        Assert.True(session.RetrySave());
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.Equal("第二版", ReadSubject(DayA, "chinese"));

        var versionAfterSave = session.SaveStatus.Version;
        await Task.Delay(1200);

        Assert.Equal(versionAfterSave, session.SaveStatus.Version);
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.Equal("第二版", ReadSubject(DayA, "chinese"));
    }

    [AvaloniaFact]
    public async Task FailedSave_SetsFailedState_AndExplicitConfirmAfterDirectoryDisappearsSucceeds()
    {
        using var session = CreateSession(DayA);
        SetChinese(session, "失败后重试");

        // 在日期文件本该所在的位置放一个同名目录，TryWrite 的移动会稳定失败。
        var blockedPath = session.Store.DayPath(DayA);
        Directory.CreateDirectory(blockedPath);
        try
        {
            Assert.False(session.RetrySave());
            Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
            Assert.Equal(DayA, session.SaveStatus.Date);
            Assert.NotNull(session.SaveStatus.Error);
            Assert.NotNull(session.LastError);
            Assert.Null(session.LastSavedAt);
            Assert.False(File.Exists(blockedPath));
        }
        finally
        {
            Directory.Delete(blockedPath);
        }

        Assert.False(session.RetrySave());
        Assert.True(session.HasConflict);
        Assert.False(await session.ConfirmConflictRecoveryAsync());
        Assert.True(await session.ConfirmConflictRecoveryAsync(), session.LastError);
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.Equal(DayA, session.SaveStatus.Date);
        Assert.Null(session.SaveStatus.Error);
        Assert.Null(session.LastError);
        Assert.NotNull(session.LastSavedAt);
        Assert.Equal("失败后重试", ReadSubject(DayA, "chinese"));
    }

    [AvaloniaFact]
    public async Task GoToDay_DoesNotSwitch_WhenOldDayCannotBeSaved()
    {
        using var session = CreateSession(DayA);
        SetChinese(session, "宁可留下重试");

        var blockedPath = session.Store.DayPath(DayA);
        Directory.CreateDirectory(blockedPath);
        try
        {
            Assert.False(session.GoToDay(DayB));
            Assert.Equal(DayA, session.CurrentDate);
            Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
            Assert.Equal(DayA, session.SaveStatus.Date);
            Assert.NotNull(session.LastError);
        }
        finally
        {
            Directory.Delete(blockedPath);
        }

        Assert.False(session.RetrySave());
        Assert.False(await session.ConfirmConflictRecoveryAsync());
        Assert.True(await session.ConfirmConflictRecoveryAsync(), session.LastError);
        Assert.Equal("宁可留下重试", ReadSubject(DayA, "chinese"));
        Assert.True(session.GoToDay(DayB));
        Assert.Equal(DayB, session.CurrentDate);
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
        Assert.False(File.Exists(session.Store.DayPath(DayB)));
    }

    [AvaloniaFact]
    public void GoToDay_ResetsSavedStatus_SoOldSavedTimeDoesNotLeakIntoNewDate()
    {
        using var session = CreateSession(DayA);
        session.UpdateSettings(settings => settings.ClassName = "一年级（1）班");
        session.Save();
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.NotNull(session.LastSavedAt);

        Assert.True(session.GoToDay(DayB));

        Assert.Equal(DayB, session.CurrentDate);
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
        Assert.Equal(DayB, session.SaveStatus.Date);
        Assert.Null(session.SaveStatus.SavedAt);
        Assert.Null(session.LastSavedAt);
    }

    [AvaloniaFact]
    public async Task GoToDay_FlushesSettingsChangedJustBeforeSwitch_AndKeepsNewLastDate()
    {
        using var session = CreateSession(DayA);
        session.UpdateSettings(settings => settings.ClassName = "切日前改动");
        Assert.Equal(HomeworkSavePhase.Pending, session.SaveStatus.Phase);

        Assert.True(session.GoToDay(DayB));
        await Task.Delay(1200);

        var settings = new HomeworkStore(root).LoadSettings();
        Assert.Equal("切日前改动", settings.ClassName);
        Assert.Equal(HomeworkDay.Format(DayB), settings.LastDate);
        Assert.False(File.Exists(new HomeworkStore(root).DayPath(DayB)));
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
    }

    [AvaloniaFact]
    public async Task RapidDateSwitchWithDebouncedEdits_PreservesEveryDay_WithoutStaleWrites()
    {
        var dates = new[]
        {
            new DateOnly(2026, 10, 1),
            new DateOnly(2026, 10, 2),
            new DateOnly(2026, 10, 3),
            new DateOnly(2026, 10, 4),
            new DateOnly(2026, 10, 5),
        };
        using var session = CreateSession(dates[0]);

        for (var i = 0; i < dates.Length - 1; i++)
        {
            SetChinese(session, "day-" + i);
            session.SaveDebounced();
            Assert.True(session.GoToDay(dates[i + 1]));
        }

        var versionAfterLoop = session.SaveStatus.Version;
        await Task.Delay(1200);

        for (var i = 0; i < dates.Length - 1; i++)
        {
            Assert.Equal("day-" + i, ReadSubject(dates[i], "chinese"));
        }

        Assert.False(File.Exists(new HomeworkStore(root).DayPath(dates[^1])));
        Assert.Equal(versionAfterLoop, session.SaveStatus.Version);
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
        Assert.Equal(dates[^1], session.CurrentDate);
    }

    private HomeworkBoardSession CreateSession(DateOnly start, TimeSpan? debounceDelay = null)
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings
        {
            RememberLastDate = true,
            LastDate = HomeworkDay.Format(start),
        };
        Assert.True(store.TrySaveSettings(settings, out var error), error);

        var session = debounceDelay is { } delay
            ? new HomeworkBoardSession(store, logger, delay)
            : new HomeworkBoardSession(store, logger);
        session.Load();
        return session;
    }

    private static void SetChinese(HomeworkBoardSession session, string text)
    {
        var entry = session.Day.Entry("chinese")!;
        entry.Runs = [new RichRun { Text = text }];
    }

    private string ReadSubject(DateOnly date, string subjectId)
    {
        var store = new HomeworkStore(root);
        var day = store.LoadDay(date, new BoardSettings());
        return day.Entry(subjectId)?.PlainText ?? string.Empty;
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }

    private sealed class TestLogger : IExtensionLogger
    {
        public void Information(string message)
        {
        }

        public void Warning(string message)
        {
        }

        public void Error(string message, Exception? exception = null)
        {
        }
    }
}
