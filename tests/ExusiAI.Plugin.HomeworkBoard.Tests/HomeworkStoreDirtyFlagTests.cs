using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class HomeworkStoreDirtyFlagTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-dirty-" + Guid.NewGuid().ToString("N"));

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
            // 临时目录清理失败不影响测试结论
        }
    }

    [Fact]
    public void SecondIdenticalSave_SkipsDiskWrite()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var day = HomeworkDay.Create(new DateOnly(2026, 12, 12), settings.ClassName, settings.VisibleSubjects, settings.Template);

        Assert.True(store.TrySaveDay(day, out var firstError));
        Assert.Null(firstError);

        var path = store.DayPath(new DateOnly(2026, 12, 12));
        Assert.True(File.Exists(path));
        var stamp = File.GetLastWriteTimeUtc(path);

        Thread.Sleep(30);
        var again = store.LoadDay(new DateOnly(2026, 12, 12), settings);
        again.UpdatedAt = day.UpdatedAt;
        Assert.True(store.TrySaveDay(again, out var secondError));
        Assert.Null(secondError);

        Assert.Equal(1, store.SkippedWrites);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void ChangedContent_StillWrites()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var day = HomeworkDay.Create(new DateOnly(2026, 12, 13), settings.ClassName, settings.VisibleSubjects, settings.Template);

        Assert.True(store.TrySaveDay(day, out _));
        var first = File.ReadAllText(store.DayPath(new DateOnly(2026, 12, 13)));

        day.ClassName = "三年二班";
        Assert.True(store.TrySaveDay(day, out _));
        var second = File.ReadAllText(store.DayPath(new DateOnly(2026, 12, 13)));

        Assert.NotEqual(first, second);
        Assert.Equal(0, store.SkippedWrites);
    }
}
