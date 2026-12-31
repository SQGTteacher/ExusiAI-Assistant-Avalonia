using Avalonia.Headless.XUnit;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>r81 风险二：合法但缺省班名/部分科目的同日文件，常规加载、冲突重载与重启后的展示/编辑必须一致，且不重写磁盘原件。</summary>
public sealed class HomeworkConflictNormalizationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-conflict-normalize-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private static byte[] RawDay(DateOnly date, string text) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
    {
        SchemaVersion = 1,
        Date = HomeworkDay.Format(date),
        ClassName = "   ",
        Template = LayoutTemplates.SixRowsTwoColumns,
        UpdatedAt = "2026-01-01T00:00:00+00:00",
        Entries = new[]
        {
            new
            {
                SubjectId = "chinese", Visible = true,
                Runs = new[] { new { Text = text, Bold = true, Color = "#E96048", Highlight = "#5A3A10", Scale = 1.6 } },
            },
        },
    });

    [AvaloniaFact]
    public async Task SparseValidDisk_ConflictReloadMatchesRegularLoadAndRestart_PreservesRawBytesAndRichText_ThenEditsSave()
    {
        var date = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
        var settings = new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(date), ClassName = "保留设置中的默认班名" };
        var store = new HomeworkStore(root);
        Assert.True(store.TrySaveSettings(settings, out var error), error);
        var raw = RawDay(date, "磁盘合法不齐_粗体原文必须保留");
        var rawPath = store.DayPath(date);
        Directory.CreateDirectory(Path.GetDirectoryName(rawPath)!);
        File.WriteAllBytes(rawPath, raw);
        var regular = new HomeworkStore(root).ReadDay(date, settings);
        Assert.Equal(HomeworkReadStatus.Valid, regular.Status);
        Assert.Equal(settings.ClassName, regular.Value!.ClassName);
        Assert.Equal(6, regular.Value.Entries.Count);
        Assert.All(settings.VisibleSubjects, subject => Assert.NotNull(regular.Value.Entry(subject)));

        using var session = new HomeworkBoardSession(store, new QuietLogger());
        Assert.True(session.Load(), session.LastError);
        session.Day.Entry("chinese")!.Runs = [new RichRun { Text = "先写一份用于制造冲突的本地版本" }];
        await session.SaveAsync();
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        File.WriteAllBytes(rawPath, raw);
        session.Day.Entry("chinese")!.Runs = [new RichRun { Text = "磁盘变化后尚未落盘的本地草稿" }];
        await session.SaveAsync();
        Assert.True(session.HasConflict);
        Assert.Equal("file", session.Conflict?.DiskKind);

        Assert.True(await session.ReloadAfterConflictAsync(), session.LastError);

        Assert.False(session.HasConflict);
        Assert.Equal(settings.ClassName, session.Day.ClassName);
        Assert.Equal(6, session.Day.Entries.Count);
        Assert.All(settings.VisibleSubjects, subject => Assert.NotNull(session.Day.Entry(subject)));
        var preserved = Assert.Single(session.Day.Entry("chinese")!.Runs);
        Assert.Equal("磁盘合法不齐_粗体原文必须保留", preserved.Text);
        Assert.True(preserved.Bold);
        Assert.Equal("#E96048", preserved.Color);
        Assert.Equal("#5A3A10", preserved.Highlight);
        Assert.Equal(1.6, preserved.Scale);
        Assert.Equal(raw, File.ReadAllBytes(rawPath));

        using (var restarted = new HomeworkBoardSession(new HomeworkStore(root), new QuietLogger()))
        {
            Assert.True(restarted.Load(), restarted.LastError);
            Assert.Equal(settings.ClassName, restarted.Day.ClassName);
            Assert.Equal(6, restarted.Day.Entries.Count);
            Assert.Equal("磁盘合法不齐_粗体原文必须保留", restarted.Day.Entry("chinese")!.PlainText);
        }
        Assert.Equal(raw, File.ReadAllBytes(rawPath));

        session.Day.Entry("math")!.Runs = [new RichRun { Text = "冲突重载补齐后继续编辑并写入", Bold = true }];
        await session.SaveAsync();
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);

        var after = new HomeworkStore(root).ReadDay(date, settings);
        Assert.Equal(HomeworkReadStatus.Valid, after.Status);
        Assert.Equal(settings.ClassName, after.Value!.ClassName);
        Assert.Equal(6, after.Value.Entries.Count);
        Assert.Equal("磁盘合法不齐_粗体原文必须保留", after.Value.Entry("chinese")!.PlainText);
        Assert.Equal("冲突重载补齐后继续编辑并写入", after.Value.Entry("math")!.PlainText);
    }

    private sealed class QuietLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
