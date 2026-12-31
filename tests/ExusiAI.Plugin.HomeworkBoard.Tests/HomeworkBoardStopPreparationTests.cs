using System.Security.Cryptography;
using Avalonia.Headless.XUnit;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>停机准备必须立即提交最后快照；失败/取消可编辑重试；提交后 Dispose 不再写盘。</summary>
public sealed class HomeworkBoardStopPreparationTests
{
    private static readonly DateOnly Day = new(2026, 12, 20);
    private sealed class SilentLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }

    private static (HomeworkBoardSession Session, string Root) Create(TimeSpan? delay = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "hb-stop-" + Guid.NewGuid().ToString("N"));
        var store = new HomeworkStore(root);
        var settings = new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(Day) };
        Assert.True(store.TrySaveSettings(settings, out var error), error);
        var session = delay is { } value
            ? new HomeworkBoardSession(store, new SilentLogger(), value)
            : new HomeworkBoardSession(store, new SilentLogger());
        session.Load();
        return (session, root);
    }

    private static void SetChinese(HomeworkBoardSession session, string text) =>
        session.Day.Entry("chinese")!.Runs = [new RichRun { Text = text }];

    private static string ReadChinese(string root, DateOnly date) =>
        new HomeworkStore(root).LoadDay(date, new BoardSettings()).Entry("chinese")?.PlainText ?? string.Empty;

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Cleanup(string root)
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [AvaloniaFact]
    public async Task ImmediatePrepare_BeforeDebounce_FlushesLastSnapshot_ThenCleanupNeverWritesAgain()
    {
        var (session, root) = Create();
        try
        {
            const string last = "500ms 内立即退出的最后版本";
            SetChinese(session, last);
            session.SaveDebounced();
            Assert.Equal(HomeworkSavePhase.Pending, session.SaveStatus.Phase);

            var result = await session.PrepareForStopAsync(CancellationToken.None);

            Assert.Equal(ExtensionStopPreparationStatus.Persisted, result.Status);
            Assert.True(result.IsDurable);
            Assert.True(session.IsStopFrozen);
            var path = session.Store.DayPath(Day);
            Assert.Equal(last, ReadChinese(root, Day));
            var committedHash = Sha(path);

            // 宿主尚未提交退出/重启时可以放弃准备，必须解冻并允许继续编辑（保存到更高修订）。
            session.CancelStopPreparation();
            Assert.False(session.IsStopFrozen);
            SetChinese(session, "取消退出后继续编辑的新版本");
            session.UpdateSettings(s => s.ClassName = "取消退出后恢复编辑的设置");
            session.SaveDebounced();
            session.Save();
            Assert.Equal("取消退出后继续编辑的新版本", ReadChinese(root, Day));
            Assert.NotEqual(committedHash, Sha(path));

            var second = await session.PrepareForStopAsync(CancellationToken.None);
            Assert.True(second.IsDurable);
            Assert.True(session.IsStopFrozen);
            var secondHash = Sha(path);
            Assert.Equal(ExtensionStopPreparationStatus.NoChanges, (await session.PrepareForStopAsync(CancellationToken.None)).Status);
            session.UpdateSettings(s => s.ClassName = "真正清理后不应保存的设置");
            session.SaveDebounced();
            session.Save();
            SetChinese(session, "冻结后仅改内存，Dispose 不得覆盖新版");
            session.Dispose();

            Assert.Equal(secondHash, Sha(path));
            Assert.Equal("取消退出后继续编辑的新版本", ReadChinese(root, Day));
        }
        finally { session.Dispose(); Cleanup(root); }
    }

    [AvaloniaFact]
    public async Task FailedPrepare_UnfreezesRetainsMemory_AndRetryCommits()
    {
        var (session, root) = Create();
        try
        {
            SetChinese(session, "第一次写入失败但仍在内存");
            session.SaveDebounced();
            var blocked = session.Store.DayPath(Day);
            Directory.CreateDirectory(blocked);
            ExtensionStopPreparationResult result;
            try
            {
                result = await session.PrepareForStopAsync(CancellationToken.None);
            }
            finally
            {
                Directory.Delete(blocked);
            }

            Assert.Equal(ExtensionStopPreparationStatus.Failed, result.Status);
            Assert.False(result.IsDurable);
            Assert.True(result.Retryable);
            Assert.False(session.IsStopFrozen);
            Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
            Assert.Equal("第一次写入失败但仍在内存", session.Day.Entry("chinese")?.PlainText);

            session.UpdateSettings(s => s.ClassName = "恢复编辑后的班级");
            SetChinese(session, "恢复编辑后的新版本");
            session.SaveDebounced();
            // r11：目录冲突解除后身份从“目录”变为“缺失”，必须显式重核两次确认，普通重试不自动重建。
            Assert.False(session.RetrySave());
            Assert.False(await session.ConfirmConflictRecoveryAsync());
            Assert.True(await session.ConfirmConflictRecoveryAsync(), session.LastError);
            Assert.Equal("恢复编辑后的新版本", ReadChinese(root, Day));
            Assert.Equal("恢复编辑后的班级", new HomeworkStore(root).LoadSettings().ClassName);
            var second = await session.PrepareForStopAsync(CancellationToken.None);
            Assert.True(second.IsDurable);
            Assert.True(session.IsStopFrozen);
        }
        finally { session.Dispose(); Cleanup(root); }
    }

    [AvaloniaFact]
    public async Task CancelledPrepare_TimesOutUnfreezes_AndCancelledDebounceCannotOverwriteNewerEdit()
    {
        var (session, root) = Create();
        try
        {
            SetChinese(session, "取消前尚未落盘");
            session.SaveDebounced();
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var result = await session.PrepareForStopAsync(cancelled.Token);
            Assert.Equal(ExtensionStopPreparationStatus.TimedOut, result.Status);
            Assert.False(result.IsDurable);
            Assert.False(session.IsStopFrozen);

            SetChinese(session, "恢复编辑后的新版本");
            session.Save();
            await Task.Delay(700);
            Assert.Equal("恢复编辑后的新版本", ReadChinese(root, Day));
            var retry = await session.PrepareForStopAsync(CancellationToken.None);
            Assert.Equal(ExtensionStopPreparationStatus.NoChanges, retry.Status);
            Assert.True(retry.IsDurable);
            Assert.True(session.IsStopFrozen);
        }
        finally { session.Dispose(); Cleanup(root); }
    }

    [AvaloniaFact]
    public async Task IndependentlyCanceledInFlightTransition_IsReportedAsFailureNotCallerTimeout()
    {
        var (session, root) = Create();
        try
        {
            // 在途过渡由会话自身TaskCompletionSource发布，正常只TrySetResult；这里真实替换成独立取消的Task，
            // 复现屏障等待到与调用方令牌无关的取消异常。没有调用方取消，却被归为“超时”会误报可重试原因。
            var transition = Task.FromCanceled<bool>(new CancellationToken(canceled: true));
            typeof(HomeworkBoardSession).GetField("activeTransition", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(session, transition);

            var result = await session.PrepareForStopAsync(CancellationToken.None);

            Assert.Equal(ExtensionStopPreparationStatus.Failed, result.Status);
            Assert.NotEqual(ExtensionStopPreparationStatus.TimedOut, result.Status);
            Assert.False(result.IsDurable);
            Assert.False(session.IsStopFrozen);
        }
        finally { session.Dispose(); Cleanup(root); }
    }

    [AvaloniaFact]
    public async Task StartupReadOnly_CorruptUnknownSchemaOrDirectory_AllowsNoChangesExitWithoutWritingBytes()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        foreach (var kind in new[] { "corrupt", "future", "directory" })
        {
            var root = Path.Combine(Path.GetTempPath(), "hb-readonly-" + kind + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "days"));
            var store = new HomeworkStore(root);
            var main = store.DayPath(today);
            var backup = main + ".bak";
            if (kind == "corrupt")
            {
                File.WriteAllText(main, "{ broken main; fictional only");
                File.WriteAllText(backup, "[broken backup]");
            }
            else if (kind == "future")
            {
                var json = "{\"SchemaVersion\":99,\"Date\":\"" + HomeworkDay.Format(today) + "\",\"Entries\":[]}";
                File.WriteAllText(main, json);
                File.WriteAllText(backup, json);
            }
            else
            {
                Directory.CreateDirectory(main);
                Directory.CreateDirectory(backup);
            }
            try
            {
                using var session = new HomeworkBoardSession(store, new SilentLogger());
                Assert.True(session.Load());
                Assert.False(session.IsContentWritable, kind);
                var beforeMain = kind == "directory" ? null : Sha(main);
                var beforeBackup = kind == "directory" ? null : Sha(backup);
                var statusBefore = session.SaveStatus.Phase;

                var prepared = await session.PrepareForStopAsync(CancellationToken.None);

                Assert.Equal(ExtensionStopPreparationStatus.NoChanges, prepared.Status);
                Assert.True(prepared.IsDurable);
                Assert.True(session.IsStopFrozen);
                Assert.Equal(statusBefore, session.SaveStatus.Phase);
                Assert.NotEqual(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
                Assert.Null(session.LastSavedAt);
                if (kind == "directory")
                {
                    Assert.True(Directory.Exists(main));
                    Assert.True(Directory.Exists(backup));
                }
                else
                {
                    Assert.Equal(beforeMain, Sha(main));
                    Assert.Equal(beforeBackup, Sha(backup));
                }
                Assert.Equal(ExtensionStopPreparationStatus.NoChanges, (await session.PrepareForStopAsync(CancellationToken.None)).Status);
                session.Dispose();
                if (kind != "directory")
                {
                    Assert.Equal(beforeMain, Sha(main));
                    Assert.Equal(beforeBackup, Sha(backup));
                }
                var reopenedStore = new HomeworkStore(root);
                using var reopened = new HomeworkBoardSession(reopenedStore, new SilentLogger());
                Assert.True(reopened.Load());
                Assert.False(reopened.IsContentWritable);
                Assert.Equal(ExtensionStopPreparationStatus.NoChanges, (await reopened.PrepareForStopAsync(CancellationToken.None)).Status);
            }
            finally { Cleanup(root); }
        }
    }

    [AvaloniaFact]
    public async Task DirtyDraftWhoseSaveFails_StillBlocksExit_RetainsMemoryAndSucceedsAfterFaultClears()
    {
        var (session, root) = Create();
        try
        {
            var path = session.Store.DayPath(Day);
            session.Store.BeforeWriteForTests = candidate =>
            {
                if (string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("模拟只读/占用期间的写失败");
            };
            SetChinese(session, "故障期间未保存的虚构草稿");
            session.SaveDebounced();
            var deadline = Environment.TickCount64 + 5000;
            while (session.SaveStatus.Phase != HomeworkSavePhase.Failed && Environment.TickCount64 < deadline) await Task.Delay(20);
            Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
            Assert.False(File.Exists(path));

            var blocked = await session.PrepareForStopAsync(CancellationToken.None);

            Assert.Equal(ExtensionStopPreparationStatus.Failed, blocked.Status);
            Assert.False(blocked.IsDurable);
            Assert.False(session.IsStopFrozen);
            Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
            Assert.Equal("故障期间未保存的虚构草稿", session.Day.Entry("chinese")!.PlainText);
            Assert.False(File.Exists(path));

            session.Store.BeforeWriteForTests = null;
            var retried = await session.PrepareForStopAsync(CancellationToken.None);
            Assert.Equal(ExtensionStopPreparationStatus.Persisted, retried.Status);
            Assert.True(session.IsStopFrozen);
            Assert.Equal("故障期间未保存的虚构草稿", ReadChinese(root, Day));
            Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        }
        finally { session.Dispose(); Cleanup(root); }
    }

    [AvaloniaFact]
    public async Task FreshSession_NoChanges_IsDurable_AndCommittedPrepareBlocksEdits()
    {
        var (session, root) = Create();
        try
        {
            var result = await session.PrepareForStopAsync(CancellationToken.None);
            Assert.Equal(ExtensionStopPreparationStatus.NoChanges, result.Status);
            Assert.True(result.IsDurable);
            Assert.True(session.IsStopFrozen);
            session.CancelStopPreparation();
            Assert.False(session.IsStopFrozen);
            session.UpdateSettings(s => s.ClassName = "取消退出后恢复可编辑");
            Assert.Equal("取消退出后恢复可编辑", session.Settings.ClassName);
        }
        finally { session.Dispose(); Cleanup(root); }
    }
}
