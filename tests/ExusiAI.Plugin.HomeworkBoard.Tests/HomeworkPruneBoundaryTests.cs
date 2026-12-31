using System.Text.Json;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>B5：旧日清理只删除身份明确且仍相同的有效主备对；任何备份异常整对保留。</summary>
public sealed class HomeworkPruneBoundaryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-prune-" + Guid.NewGuid().ToString("N"));
    private static readonly DateOnly Old = DateOnly.FromDateTime(DateTime.Today).AddDays(-400);
    private const string SecretBody = "绝密正文标记_prune_不可入日志";

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string PathOf(DateOnly date) => new HomeworkStore(root).DayPath(date);

    private static void SetSecret(HomeworkDay day) => day.Entry("chinese")!.Runs = [new RichRun { Text = SecretBody, Bold = true, Color = "#5CA0F0" }];

    private (HomeworkStore Store, string Main, string Backup, string MainHash, string BackupHash) CreatePair(DateOnly date)
    {
        var store = new HomeworkStore(root);
        var day = store.LoadDay(date, new BoardSettings());
        SetSecret(day);
        Assert.True(store.TrySaveDay(day, out var error), error);
        var main = store.DayPath(date);
        var backup = main + ".bak";
        Assert.True(File.Exists(main)); Assert.True(File.Exists(backup));
        return (store, main, backup, Hash(main), Hash(backup));
    }

    private static string Hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    public static IEnumerable<object[]> BadBackupKinds => [["future"], ["corrupt"], ["conflict-date"], ["locked"]];

    [Theory]
    [MemberData(nameof(BadBackupKinds))]
    public void Prune_BadOrLockedBackup_PreservesWholePairIncludingValidOldMain(string kind)
    {
        var pair = CreatePair(Old);
        var day = JsonSerializer.Deserialize<HomeworkDay>(File.ReadAllText(pair.Main))!;
        FileStream? held = null;
        try
        {
            switch (kind)
            {
                case "future": day.SchemaVersion++; File.WriteAllText(pair.Backup, JsonSerializer.Serialize(day)); break;
                case "corrupt": File.WriteAllText(pair.Backup, "{ damaged backup, never delete"); break;
                case "conflict-date": day.Date = HomeworkDay.Format(Old.AddDays(-1)); File.WriteAllText(pair.Backup, JsonSerializer.Serialize(day)); break;
                case "locked": held = new FileStream(pair.Backup, FileMode.Open, FileAccess.Read, FileShare.None); break;
            }
            var expectedBackup = kind == "locked" ? pair.BackupHash : Hash(pair.Backup);
            var removed = pair.Store.Prune();
            Assert.Equal(0, removed);
            Assert.True(File.Exists(pair.Main)); Assert.True(File.Exists(pair.Backup));
            Assert.Equal(pair.MainHash, Hash(pair.Main));
            if (kind == "locked") Assert.Equal(pair.BackupHash, expectedBackup);
            else Assert.Equal(expectedBackup, Hash(pair.Backup));
            Assert.Contains("pruned=", "pruned=" + removed);
            Assert.DoesNotContain(SecretBody, pair.Store.LastPruneSummary);
            Assert.DoesNotContain("\n", pair.Store.LastPruneSummary);
            held?.Dispose(); held = null;
            Assert.Equal(SecretBody, pair.Store.LoadDay(Old, new BoardSettings()).Entry("chinese")!.PlainText);
        }
        finally { held?.Dispose(); }
    }

    [Fact]
    public void Prune_ExternalMainThirdVersionAfterFinalHashBeforeDelete_PreservesWholePair()
    {
        var pair = CreatePair(Old);
        var externalDay = JsonSerializer.Deserialize<HomeworkDay>(File.ReadAllText(pair.Main))!;
        externalDay.Entry("chinese")!.Runs = [new RichRun { Text = "外部主档第三版本不可删除_prune_r67", Bold = false, Color = "#334455" }];
        var external = JsonSerializer.Serialize(externalDay);
        pair.Store.BeforePruneFinalDeleteForTests = path =>
        {
            if (path == pair.Main) File.WriteAllText(path, external);
        };

        var removed = pair.Store.Prune();

        Assert.Equal(0, removed);
        Assert.True(File.Exists(pair.Main));
        Assert.True(File.Exists(pair.Backup));
        Assert.Equal(external, File.ReadAllText(pair.Main));
        Assert.Equal(pair.BackupHash, Hash(pair.Backup));
        Assert.Contains("removed=0", pair.Store.LastPruneSummary);
        Assert.Contains("skippedInvalid=1", pair.Store.LastPruneSummary);
        Assert.Contains("backupsRemoved=0", pair.Store.LastPruneSummary);
        Assert.Contains("skippedBackup=0", pair.Store.LastPruneSummary);
        Assert.DoesNotContain("外部主档第三版本", pair.Store.LastPruneSummary);
    }

    [Fact]
    public void Prune_ExternalBackupThirdVersionAfterFinalHashBeforeDelete_IsPreserved()
    {
        var pair = CreatePair(Old);
        var externalDay = JsonSerializer.Deserialize<HomeworkDay>(File.ReadAllText(pair.Backup))!;
        externalDay.Entry("chinese")!.Runs = [new RichRun { Text = "外部第三版本不可删除_prune_r65", Bold = false, Color = "#112233" }];
        var external = JsonSerializer.Serialize(externalDay);
        pair.Store.BeforePruneFinalDeleteForTests = path =>
        {
            if (path == pair.Backup) File.WriteAllText(path, external);
        };

        var removed = pair.Store.Prune();

        Assert.Equal(1, removed);
        Assert.False(File.Exists(pair.Main));
        Assert.True(File.Exists(pair.Backup));
        Assert.Equal(external, File.ReadAllText(pair.Backup));
        Assert.Contains("backupsRemoved=0", pair.Store.LastPruneSummary);
        Assert.Contains("skippedBackup=1", pair.Store.LastPruneSummary);
    }

    [Fact]
    public void Prune_FinalIdentityCommit_BlocksExternalReplaceWriteAndDeleteUntilOriginalDeleted()
    {
        var pair = CreatePair(Old);
        var externalDay = JsonSerializer.Deserialize<HomeworkDay>(File.ReadAllText(pair.Main))!;
        externalDay.Entry("chinese")!.Runs = [new RichRun { Text = "锁定提交期外部第四版本_prune_r71", Bold = false, Color = "#445566" }];
        var external = JsonSerializer.Serialize(externalDay);
        var outcomes = new List<string>();
        var hookCalls = 0;
        pair.Store.DuringPruneLockedCommitForTests = path =>
        {
            if (path != pair.Main) return;
            hookCalls++;
            try { File.WriteAllText(path, external); outcomes.Add("write:allowed"); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { outcomes.Add("write:denied"); }
            try { File.Delete(path); outcomes.Add("delete:allowed"); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { outcomes.Add("delete:denied"); }
        };

        var removed = pair.Store.Prune();

        Assert.Equal(1, hookCalls);
        Assert.Equal(["write:denied", "delete:denied"], outcomes);
        Assert.Equal(1, removed);
        Assert.False(File.Exists(pair.Main)); Assert.False(File.Exists(pair.Backup));
        Assert.Contains("removed=1", pair.Store.LastPruneSummary);
        Assert.Contains("backupsRemoved=1", pair.Store.LastPruneSummary);
        Assert.Contains("skippedLocked=0", pair.Store.LastPruneSummary);
        Assert.DoesNotContain("锁定提交期外部第四版本", pair.Store.LastPruneSummary);
    }

    [Fact]
    public void Prune_HealthyOldPair_DeletesBothAndReportsOnlyCounts()
    {
        var pair = CreatePair(Old);
        var removed = pair.Store.Prune();
        Assert.Equal(1, removed);
        Assert.False(File.Exists(pair.Main)); Assert.False(File.Exists(pair.Backup));
        Assert.Contains("backupsRemoved=1", pair.Store.LastPruneSummary);
        Assert.DoesNotContain(SecretBody, pair.Store.LastPruneSummary);
    }

    [Fact]
    public void Prune_ExternalChangeBeforeMainDelete_RechecksIdentityAndKeepsWholePair()
    {
        var pair = CreatePair(Old);
        pair.Store.BeforePruneDeleteForTests = path =>
        {
            if (path == pair.Main) File.WriteAllText(path, "{ externally changed before prune delete");
        };
        var removed = pair.Store.Prune();
        Assert.Equal(0, removed);
        Assert.True(File.Exists(pair.Main)); Assert.True(File.Exists(pair.Backup));
        Assert.Equal(pair.BackupHash, Hash(pair.Backup));
        Assert.Contains("externally changed", File.ReadAllText(pair.Main));
        Assert.Contains("skippedInvalid=1", pair.Store.LastPruneSummary);
    }

    [Fact]
    public void Prune_BackupChangesBeforeItsDelete_IsPreservedNotBlindlyDeletedWithMain()
    {
        var pair = CreatePair(Old);
        var calls = 0;
        pair.Store.BeforePruneDeleteForTests = path =>
        {
            calls++;
            if (path == pair.Backup) File.WriteAllText(path, "{ backup changed after main delete");
        };
        var removed = pair.Store.Prune();
        Assert.Equal(1, removed);
        Assert.Equal(2, calls);
        Assert.False(File.Exists(pair.Main));
        Assert.True(File.Exists(pair.Backup));
        Assert.Contains("backup changed after main delete", File.ReadAllText(pair.Backup));
        Assert.Contains("skippedBackup=1", pair.Store.LastPruneSummary);
    }

    [Fact]
    public async Task RealPluginStart_PrunesOnlyHealthyOldPair_ProtectsCurrentBadLockedAndUniqueBackup_LogsNoContent()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var protectedOld = DateOnly.FromDateTime(DateTime.Today).AddDays(-420);
        settings.RememberLastDate = true; settings.LastDate = HomeworkDay.Format(protectedOld);
        Assert.True(store.TrySaveSettings(settings, out var settingError), settingError);
        Assert.True(store.TrySaveDay(store.LoadDay(protectedOld, settings), out var err), err);

        var normal = Old.AddDays(-1);
        var future = Old.AddDays(-2);
        var corrupt = Old.AddDays(-3);
        var locked = Old.AddDays(-4);
        Assert.True(store.TrySaveDay(store.LoadDay(normal, settings), out err), err);
        Assert.True(store.TrySaveDay(store.LoadDay(future, settings), out err), err);
        Assert.True(store.TrySaveDay(store.LoadDay(corrupt, settings), out err), err);
        Assert.True(store.TrySaveDay(store.LoadDay(locked, settings), out err), err);
        var futureMain = store.DayPath(future); var futureDay = JsonSerializer.Deserialize<HomeworkDay>(File.ReadAllText(futureMain))!;
        futureDay.SchemaVersion++; File.WriteAllText(futureMain + ".bak", JsonSerializer.Serialize(futureDay));
        File.WriteAllText(store.DayPath(corrupt) + ".bak", "{ broken old backup");
        var orphan = Path.Combine(store.DaysDirectory, HomeworkDay.Format(Old.AddDays(-5)) + ".json.bak");
        File.Copy(store.DayPath(protectedOld), orphan);

        var logger = new CaptureLogger();
        var context = new TestContext(logger);
        var plugin = new HomeworkBoardPlugin(root);
        await plugin.InitializeAsync(context, CancellationToken.None);
        try
        {
            using (var held = new FileStream(store.DayPath(locked), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await plugin.StartAsync(CancellationToken.None);
                Assert.False(File.Exists(store.DayPath(normal)));
                Assert.False(File.Exists(store.DayPath(normal) + ".bak"));
                Assert.True(File.Exists(store.DayPath(protectedOld))); Assert.True(File.Exists(store.DayPath(protectedOld) + ".bak"));
                Assert.True(File.Exists(futureMain)); Assert.True(File.Exists(futureMain + ".bak"));
                Assert.True(File.Exists(store.DayPath(corrupt))); Assert.True(File.Exists(store.DayPath(corrupt) + ".bak"));
                Assert.True(File.Exists(store.DayPath(locked))); Assert.True(File.Exists(store.DayPath(locked) + ".bak"));
                Assert.True(File.Exists(orphan));
            }
        }
        finally { await plugin.StopAsync(CancellationToken.None); }
        var all = string.Join("\n", logger.Messages);
        Assert.Contains("Homework board started.", all);
        Assert.True(all.Contains("pruneSummary=prune: examined=5, removed=1, backupsRemoved=1, skippedCurrent=1, skippedProtected=0, skippedInvalid=2, skippedLocked=1"), all);
        Assert.Contains("backupsRemoved=1", all);
        Assert.DoesNotContain(SecretBody, all);
        Assert.DoesNotContain("broken old backup", all);
        Assert.DoesNotContain("作业正文", all);
    }

    private sealed class CaptureLogger : IExtensionLogger
    {
        internal List<string> Messages { get; } = [];
        public void Information(string message) => Messages.Add(message);
        public void Warning(string message) => Messages.Add(message);
        public void Error(string message, Exception? exception = null) => Messages.Add(message);
    }

    private sealed class TestContext(IExtensionLogger logger) : IExtensionContext
    {
        public string PackageId => "test.homework.prune";
        public IExtensionLogger Logger => logger;
    }
}
