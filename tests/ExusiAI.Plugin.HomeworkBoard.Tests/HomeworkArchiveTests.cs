using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class HomeworkArchiveTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "exusiai-homework-tests", Guid.NewGuid().ToString("N"));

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
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static HomeworkDay SaveDay(HomeworkStore store, DateOnly date, params (string Subject, string Text)[] entries)
    {
        var day = store.LoadDay(date, new BoardSettings());
        foreach (var entry in entries)
        {
            day.Entry(entry.Subject)!.Runs.Add(new RichRun { Text = entry.Text });
        }

        Assert.True(store.TrySaveDay(day, out var error), error);
        return day;
    }

    [Fact]
    public void ListArchivedDays_IsEmptyWhenNoArchiveDirectoryExists()
    {
        var store = new HomeworkStore(root);

        Assert.Empty(store.ListArchivedDays());
    }

    [Fact]
    public void ListArchivedDays_ReturnsSavedDatesNewestFirst()
    {
        var store = new HomeworkStore(root);
        var oldest = new DateOnly(2026, 3, 12);
        var middle = new DateOnly(2026, 3, 14);
        var newest = new DateOnly(2026, 4, 1);
        SaveDay(store, middle, ("chinese", "背诵"));
        SaveDay(store, oldest, ("math", "练习"));
        SaveDay(store, newest, ("english", "单词"));

        Assert.Equal([newest, middle, oldest], store.ListArchivedDays());
    }

    [Fact]
    public void ListArchivedDays_IgnoresBackupsAndUnrelatedFiles()
    {
        var store = new HomeworkStore(root);
        var date = new DateOnly(2026, 3, 14);
        SaveDay(store, date, ("chinese", "背诵"));
        File.WriteAllText(Path.Combine(store.DaysDirectory, "notes.json"), "not a day");
        File.WriteAllText(Path.Combine(store.DaysDirectory, "2026-02-30.json"), "{}");
        File.WriteAllText(Path.Combine(store.DaysDirectory, "2026-03-15.json.bak"), "{}");
        Directory.CreateDirectory(Path.Combine(store.DaysDirectory, "2026-03-16.json"));

        Assert.Equal([date], store.ListArchivedDays());
    }

    [Fact]
    public void ReadArchivedSummary_CountsFilledSubjectsAndBuildsOneLinePreview()
    {
        var store = new HomeworkStore(root);
        var date = new DateOnly(2026, 3, 14);
        var day = store.LoadDay(date, new BoardSettings());
        day.Entry("chinese")!.Runs.Add(new RichRun { Text = "  背诵\n《劝学》  " });
        day.Entry("math")!.Runs.Add(new RichRun { Text = "练习册第 12 页" });
        Assert.True(store.TrySaveDay(day, out var error), error);

        var summary = store.ReadArchivedSummary(date);

        Assert.NotNull(summary);
        Assert.Equal(date, summary!.Date);
        Assert.Equal(2, summary.FilledSubjects);
        Assert.Equal("背诵 《劝学》", summary.Preview);
        Assert.DoesNotContain('\n', summary.Preview);
    }

    [Fact]
    public void ReadArchivedSummary_TruncatesToTwentyFourCharacters()
    {
        var store = new HomeworkStore(root);
        var date = new DateOnly(2026, 3, 14);
        SaveDay(store, date, ("chinese", new string('作', 200)));

        var summary = store.ReadArchivedSummary(date);

        Assert.NotNull(summary);
        Assert.Equal(24, summary!.Preview.Length);
    }

    [Fact]
    public void ReadArchivedSummary_DoesNotModifyTheFile()
    {
        var store = new HomeworkStore(root);
        var date = new DateOnly(2026, 3, 14);
        SaveDay(store, date, ("chinese", "背诵"));
        var path = store.DayPath(date);
        var before = File.ReadAllBytes(path);
        var stamp = File.GetLastWriteTimeUtc(path);

        _ = store.ReadArchivedSummary(date);

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void ReadArchivedSummary_ReturnsNullForMissingOrCorruptFiles()
    {
        var store = new HomeworkStore(root);
        Assert.Null(store.ReadArchivedSummary(new DateOnly(2026, 3, 14)));

        var corrupt = new DateOnly(2026, 3, 15);
        Directory.CreateDirectory(store.DaysDirectory);
        File.WriteAllText(store.DayPath(corrupt), "{ not json");

        Assert.Null(store.ReadArchivedSummary(corrupt));
        Assert.True(File.Exists(store.DayPath(corrupt)));
        Assert.False(File.Exists(store.DayPath(corrupt) + ".bak"));
    }

    [Fact]
    public void ExportPath_IsUnderExportsDirectoryAndUsesIsoDate()
    {
        var store = new HomeworkStore(root);
        Assert.Equal(
            Path.Combine(root, "exports", "export-2026-03-14.png"),
            store.ExportPath(new DateOnly(2026, 3, 14)));
    }

    [Theory]
    [InlineData("{\"Date\":\"2026-03-14\",\"Entries\":null}")]
    [InlineData("{\"Date\":\"2026-03-14\",\"Entries\":[null]}")]
    [InlineData("{\"Date\":\"2026-03-14\",\"Entries\":[{\"SubjectId\":\"chinese\",\"Runs\":null}]}")]
    [InlineData("{\"Date\":\"2026-03-14\",\"Entries\":[{\"SubjectId\":\"chinese\",\"Runs\":[null]}]}")]
    [InlineData("{\"Date\":\"2026-03-14\",\"Entries\":[{\"SubjectId\":\"chinese\",\"Runs\":[{\"Text\":null}]}]}")]
    public void ReadArchivedSummary_ReturnsNullForStructurallyCorruptArchive(string json)
    {
        var store = new HomeworkStore(root);
        Directory.CreateDirectory(store.DaysDirectory);
        var date = new DateOnly(2026, 3, 14);
        File.WriteAllText(store.DayPath(date), json);

        Assert.Null(store.ReadArchivedSummary(date));
        Assert.False(File.Exists(store.DayPath(date) + ".bak"));
    }
}