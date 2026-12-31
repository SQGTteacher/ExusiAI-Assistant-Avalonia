using System.Security.Cryptography;
using System.Text.Json;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class HomeworkStoreTests : IDisposable
{
    private readonly string root;

    public HomeworkStoreTests()
    {
        root = Path.Combine(Path.GetTempPath(), "exusiai-homework-tests", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
        catch (IOException)
        {
            // 测试清理失败不影响结论。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static readonly DateOnly SampleDate = new(2026, 3, 14);

    [Fact]
    public void SavesAndLoadsRichText()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings { ClassName = "高一（3）班" };
        var day = store.LoadDay(SampleDate, settings);
        day.Entry("chinese")!.Runs.Add(new RichRun { Text = "背诵《劝学》", Bold = true, Color = "#E96060" });

        Assert.True(store.TrySaveDay(day, out var error), error);
        Assert.Null(error);

        var reloaded = store.LoadDay(SampleDate, settings);
        var entry = reloaded.Entry("chinese")!;

        Assert.Equal("背诵《劝学》", entry.PlainText);
        Assert.True(entry.Runs[0].Bold);
        Assert.Equal("#E96060", entry.Runs[0].Color);
    }

    [Fact]
    public void MissingDayReturnsEmptyScaffold()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();

        var day = store.LoadDay(SampleDate, settings);

        Assert.Equal("2026-03-14", day.Date);
        Assert.Equal(SubjectCatalog.VisibleCount, day.Entries.Count);
        Assert.All(day.Entries, entry => Assert.Empty(entry.Runs));
    }

    [Fact]
    public void CorruptedFileFallsBackToBackup()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var day = store.LoadDay(SampleDate, settings);
        day.Entry("math")!.Runs.Add(new RichRun { Text = "第一次内容" });
        Assert.True(store.TrySaveDay(day, out _));

        day.Entry("math")!.Runs[0].Text = "第二次内容";
        Assert.True(store.TrySaveDay(day, out _));

        File.WriteAllText(store.DayPath(SampleDate), "{ 这不是合法 JSON");

        var loaded = store.LoadDay(SampleDate, settings);
        Assert.Equal("第一次内容", loaded.Entry("math")!.PlainText);
    }

    [Fact]
    public void UnreadableFileWithoutBackupReturnsEmptyDay()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var path = store.DayPath(SampleDate);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not json at all");

        var day = store.LoadDay(SampleDate, settings);

        Assert.Equal(SubjectCatalog.VisibleCount, day.Entries.Count);
    }

    [Fact]
    public void InvalidDateIsRejected()
    {
        var store = new HomeworkStore(root);
        var day = new HomeworkDay { Date = "2026/03/14" };

        Assert.False(store.TrySaveDay(day, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void SettingsRoundTripAndNormalize()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        settings.EnabledSubjects = ["chinese", "math", "english", "physics", "chemistry", "biology", "history", "politics"];
        settings.FontScale = 5.0;
        settings.Template = "不存在的模板";

        Assert.True(store.TrySaveSettings(settings, out var saveError), saveError);

        var loaded = store.LoadSettings();
        Assert.Equal(SubjectCatalog.VisibleCount, loaded.EnabledSubjects.Count);
        Assert.InRange(loaded.FontScale, 0.6, 1.6);
        Assert.Equal(LayoutTemplates.SixRowsTwoColumns, loaded.Template);
    }

    [Fact]
    public void PruneRemovesOldDays()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var old = DateOnly.FromDateTime(DateTime.Today).AddDays(-400);
        var recent = DateOnly.FromDateTime(DateTime.Today).AddDays(-2);

        store.TrySaveDay(store.LoadDay(old, settings), out _);
        store.TrySaveDay(store.LoadDay(recent, settings), out _);

        var removed = store.Prune();

        Assert.True(removed >= 1);
        Assert.False(File.Exists(store.DayPath(old)));
        Assert.True(File.Exists(store.DayPath(recent)));
    }

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void PruneAlwaysProtectsCurrentLoadedDateEvenWhenOlderThanRetention()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var current = DateOnly.FromDateTime(DateTime.Today).AddDays(-181);
        Assert.True(store.TrySaveDay(store.LoadDay(current, settings), out var saveError), saveError);
        var main = store.DayPath(current);
        var backup = main + ".bak";
        var mainHash = HashFile(main);
        var backupHash = HashFile(backup);

        var removed = store.Prune(protectedDate: current);

        Assert.Equal(0, removed);
        Assert.True(File.Exists(main));
        Assert.True(File.Exists(backup));
        Assert.Equal(mainHash, HashFile(main));
        Assert.Equal(backupHash, HashFile(backup));
        Assert.Contains("skippedCurrent=1", store.LastPruneSummary);
        Assert.DoesNotContain("\n", store.LastPruneSummary);
    }

    [Fact]
    public void PruneKeepsUniqueBackupWhenMainCannotBeDeleted()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var old = DateOnly.FromDateTime(DateTime.Today).AddDays(-400);
        Assert.True(store.TrySaveDay(store.LoadDay(old, settings), out var saveError), saveError);
        var main = store.DayPath(old);
        var backup = main + ".bak";
        Assert.True(File.Exists(backup));
        var mainHash = HashFile(main);
        var backupHash = HashFile(backup);

        using (var held = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var removed = store.Prune();
            Assert.Equal(0, removed);
            Assert.True(File.Exists(main));
            Assert.True(File.Exists(backup));
            Assert.Equal(mainHash, HashFile(main));
            Assert.Equal(backupHash, HashFile(backup));
            Assert.Contains("skippedLocked=1", store.LastPruneSummary);
        }
    }

    [Fact]
    public void PruneSkipsFutureSchemaAndCorruptOldDaysWithoutTouchingEitherCopy()
    {
        Directory.CreateDirectory(Path.Combine(root, "days"));
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var futureDate = DateOnly.FromDateTime(DateTime.Today).AddDays(-400);
        var corruptDate = DateOnly.FromDateTime(DateTime.Today).AddDays(-401);
        var future = store.LoadDay(futureDate, settings);
        future.SchemaVersion = HomeworkDay.CurrentSchemaVersion + 1;
        var futureMain = store.DayPath(futureDate);
        var futureBackup = futureMain + ".bak";
        File.WriteAllText(futureMain, JsonSerializer.Serialize(future));
        File.WriteAllText(futureBackup, JsonSerializer.Serialize(future));
        var corruptMain = store.DayPath(corruptDate);
        var corruptBackup = corruptMain + ".bak";
        File.WriteAllText(corruptMain, "{ broken old main");
        File.WriteAllText(corruptBackup, "{ broken old backup");
        var hashes = new[] { futureMain, futureBackup, corruptMain, corruptBackup }.ToDictionary(path => path, HashFile);

        var removed = store.Prune();

        Assert.Equal(0, removed);
        foreach (var pair in hashes)
        {
            Assert.True(File.Exists(pair.Key), pair.Key);
            Assert.Equal(pair.Value, HashFile(pair.Key));
        }
        Assert.Contains("skippedInvalid=2", store.LastPruneSummary);
        Assert.DoesNotContain("未来版本", store.LastPruneSummary);
        Assert.DoesNotContain("broken", store.LastPruneSummary);
    }

    [Fact]
    public void ExternalChangeBetweenCheckAndPublishPreservesConflictAndNeverOverwritesSilently()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        Assert.True(store.TrySaveDay(store.LoadDay(SampleDate, settings), out var firstError), firstError);
        var day = store.ReadDay(SampleDate, settings).Value!;
        day.Entry("chinese")!.Runs = [new RichRun { Text = "本机准备写入的新内容" }];
        var path = store.DayPath(SampleDate);
        string externalText = string.Empty;
        store.BeforeWriteForTests = _ =>
        {
            // 模拟无法被同根互斥覆盖的外部编辑器：正好在检查通过之后、发布之前改写目标。
            var modified = File.ReadAllText(path) + "  "; // 仍是合法 JSON，但字节已属外部版本
            File.WriteAllText(path, modified);
            externalText = modified;
        };

        var saved = store.TrySaveDay(day, out var conflictError);

        Assert.False(saved);
        Assert.Contains("其他程序", conflictError);
        Assert.Contains("保留", conflictError);
        Assert.Equal(externalText, File.ReadAllText(path));
        Assert.NotNull(store.LastConflictPath);
        Assert.Equal(externalText, File.ReadAllText(store.LastConflictPath!));
        Assert.NotEqual(path, store.LastConflictPath);
        var beforeRetry = HashFile(path);
        store.BeforeWriteForTests = null;
        Assert.False(store.TrySaveDay(day, out _));
        Assert.Equal(beforeRetry, HashFile(path));
        Assert.True(File.Exists(store.LastConflictPath!));
    }

    [Fact]
    public void ReadBackFailureAfterPublishReturnsPendingNotConflictAndNextSaveDoesNotMisidentifyOwnBytes()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        Assert.True(store.TrySaveDay(store.LoadDay(SampleDate, settings), out var firstError), firstError);
        var day = store.ReadDay(SampleDate, settings).Value!;
        day.Entry("chinese")!.Runs = [new RichRun { Text = "已正式发布但暂未回读" }];
        var path = store.DayPath(SampleDate);
        store.AfterPublishBeforeVerifyForTests = _ => throw new IOException("模拟杀软占用导致回读暂不可用");

        var saved = store.TrySaveDay(day, out var pendingError);

        Assert.False(saved);
        Assert.StartsWith("已发布待校验", pendingError);
        Assert.Contains("已发布待校验", pendingError);
        Assert.Equal("已正式发布但暂未回读", store.ReadDay(SampleDate, settings).Value!.Entry("chinese")!.PlainText);
        Assert.Null(store.LastConflictPath);

        store.AfterPublishBeforeVerifyForTests = null;
        var conflictsBefore = Directory.GetFiles(store.DaysDirectory, "*.conflict-*.json").Length;
        Assert.True(store.TrySaveDay(day, out var retryError), retryError);
        Assert.Null(retryError);
        Assert.Equal(conflictsBefore, Directory.GetFiles(store.DaysDirectory, "*.conflict-*.json").Length);
        Assert.Null(store.LastConflictPath);
        Assert.True(store.SkippedWrites >= 1);
        Assert.Equal("已正式发布但暂未回读", store.ReadDay(SampleDate, settings).Value!.Entry("chinese")!.PlainText);
    }
}
