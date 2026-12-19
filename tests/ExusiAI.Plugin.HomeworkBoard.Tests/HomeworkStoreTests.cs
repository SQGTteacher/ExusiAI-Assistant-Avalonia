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

        Assert.True(store.TrySaveSettings(settings, out _));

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
}
