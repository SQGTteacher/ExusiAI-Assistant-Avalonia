using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>P0-3：主备均坏时不由占位自动覆盖，只有用户显式选定的有效副本能经保原件事务恢复。</summary>
public sealed class HomeworkExplicitRecoveryTests : IDisposable
{
    private static readonly DateOnly Date = new(2026, 12, 22);
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-explicit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static HomeworkDay Day(string text, DateOnly? date = null)
    {
        var value = date ?? Date;
        var day = HomeworkDay.Create(value, "测试班", new BoardSettings().VisibleSubjects, "six-rows-two-columns");
        day.Entry("chinese")!.Runs = [new RichRun { Text = text }];
        return day;
    }

    private static string ValidDayJson(string text, DateOnly? date = null) => JsonSerializer.Serialize(Day(text, date));

    private string Candidate(string name, string content)
    {
        var path = Path.Combine(root, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static void AssertCorruptPair(HomeworkStore store, string mainPath)
    {
        File.WriteAllText(mainPath, "{ 主档损坏", new UTF8Encoding(false));
        File.WriteAllText(mainPath + ".bak", "[] 备份也坏了", new UTF8Encoding(false));
    }

    [Fact]
    public void BothDayCopiesBad_ExplicitValidSameDay_RestoresAndPreservesBothOriginals_ThenNormalWriteWorks()
    {
        Directory.CreateDirectory(Path.Combine(root, "days"));
        var store = new HomeworkStore(root);
        var mainPath = store.DayPath(Date);
        AssertCorruptPair(store, mainPath);
        var originalMain = File.ReadAllBytes(mainPath);
        var originalBackup = File.ReadAllBytes(mainPath + ".bak");
        var source = Candidate("手动修好的-当天作业.json", ValidDayJson("显式恢复的作业正文"));
        Assert.Equal(HomeworkReadStatus.Corrupt, store.ReadDay(Date, new BoardSettings()).Status);

        var restored = store.TryRestoreDayFromFile(Date, source);

        Assert.True(restored.Restored, restored.Error);
        Assert.Null(restored.Error);
        Assert.Equal(1, store.ExplicitRestores);
        Assert.NotNull(restored.PreservedMainPath);
        Assert.NotNull(restored.PreservedBackupPath);
        Assert.Equal(originalMain, File.ReadAllBytes(restored.PreservedMainPath!));
        Assert.Equal(originalBackup, File.ReadAllBytes(restored.PreservedBackupPath!));
        Assert.NotEqual(mainPath, restored.PreservedMainPath);
        Assert.NotEqual(mainPath + ".bak", restored.PreservedBackupPath);
        Assert.False(File.Exists(mainPath + ".bak"), "损坏备份已移出，绝不能再被当作有效 .bak");
        var reread = store.ReadDay(Date, new BoardSettings());
        Assert.Equal(HomeworkReadStatus.Valid, reread.Status);
        Assert.Equal("显式恢复的作业正文", reread.Value!.Entry("chinese")!.PlainText);

        reread.Value.Entry("chinese")!.Runs = [new RichRun { Text = "恢复后继续正常保存" }];
        Assert.True(store.TrySaveDay(reread.Value, out var writeError), writeError);
        var final = new HomeworkStore(root).ReadDay(Date, new BoardSettings());
        Assert.Equal(HomeworkReadStatus.Valid, final.Status);
        Assert.Equal("恢复后继续正常保存", final.Value!.Entry("chinese")!.PlainText);
        Assert.Equal(restored.PreservedMainPath, Directory.GetFiles(Path.Combine(root, "days"), "*.explicit-recovery-*.bad").Single(p => p.Contains(Date.ToString("yyyy-MM-dd") + ".json.explicit", StringComparison.Ordinal) && p != restored.PreservedBackupPath));
    }

    [AvaloniaFact]
    public async Task BothSettingsCopiesBad_ExplicitRestoreThenSessionReloadUnlocksWriting()
    {
        Directory.CreateDirectory(root);
        var store = new HomeworkStore(root);
        AssertCorruptPair(store, store.SettingsPath);
        var mainBytes = File.ReadAllBytes(store.SettingsPath);
        var backupBytes = File.ReadAllBytes(store.SettingsPath + ".bak");
        var source = new BoardSettings { ClassName = "显式恢复的班级设置" };
        source.Normalize();
        var restored = store.TryRestoreSettingsFromFile(Candidate("设置的有效副本.json", JsonSerializer.Serialize(source)));

        Assert.True(restored.Restored, restored.Error);
        Assert.Equal(mainBytes, File.ReadAllBytes(restored.PreservedMainPath!));
        Assert.Equal(backupBytes, File.ReadAllBytes(restored.PreservedBackupPath!));
        var settings = store.ReadSettings();
        Assert.Equal(HomeworkReadStatus.Valid, settings.Status);
        Assert.Equal("显式恢复的班级设置", settings.Value!.ClassName);
        using var session = new HomeworkBoardSession(store, new SilentLogger(), TimeSpan.FromMilliseconds(80));
        Assert.True(session.Load(), session.LastError);
        Assert.True(session.IsContentWritable);
        Assert.True(session.IsSettingsWritable);
        session.UpdateSettings(s => s.ClassName = "恢复后可继续配置");
        Assert.True(await session.RetrySaveAsync(), session.LastError);
        Assert.Equal("恢复后可继续配置", new HomeworkStore(root).ReadSettings().Value!.ClassName);
    }

    [Fact]
    public void InvalidOrWrongTypeOrCrossDateSource_IsRejected_WithoutChangingAnyOriginalByte()
    {
        Directory.CreateDirectory(Path.Combine(root, "days"));
        var store = new HomeworkStore(root);
        var mainPath = store.DayPath(Date);
        AssertCorruptPair(store, mainPath);
        var originalMain = File.ReadAllBytes(mainPath);
        var originalBackup = File.ReadAllBytes(mainPath + ".bak");
        var settingsJson = JsonSerializer.Serialize(new BoardSettings());
        var higher = Day("未来版本"); higher.SchemaVersion = HomeworkDay.CurrentSchemaVersion + 1;
        var cases = new[]
        {
            Candidate("无效-JSON.json", "{不是有效 JSON"),
            Candidate("错误-类型设置.json", settingsJson),
            Candidate("错误-日期.json", ValidDayJson("别的日期", Date.AddDays(1))),
            Candidate("高版本.json", JsonSerializer.Serialize(higher)),
        };
        foreach (var source in cases)
        {
            var result = store.TryRestoreDayFromFile(Date, source);
            Assert.False(result.Restored, source);
            Assert.False(string.IsNullOrWhiteSpace(result.Error));
            Assert.Null(result.PreservedMainPath);
            Assert.Null(result.PreservedBackupPath);
            Assert.Equal(originalMain, File.ReadAllBytes(mainPath));
            Assert.Equal(originalBackup, File.ReadAllBytes(mainPath + ".bak"));
            Assert.Equal(0, store.ExplicitRestores);
        }
        Assert.Equal(HomeworkReadStatus.Corrupt, store.ReadDay(Date, new BoardSettings()).Status);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(root, "days")).Length); // 仍只有原主档与坏备份，没有新增候选或 quarantine。
    }

    [Fact]
    public void TemporarilyUnreadableBackup_BlocksEvenExplicitRestore_UntilReleased()
    {
        Directory.CreateDirectory(Path.Combine(root, "days"));
        var store = new HomeworkStore(root);
        var mainPath = store.DayPath(Date);
        AssertCorruptPair(store, mainPath);
        var originalBackup = File.ReadAllBytes(mainPath + ".bak");
        var source = Candidate("看似有效的副本.json", ValidDayJson("不能在备份状态不明时覆盖"));
        using (new FileStream(mainPath + ".bak", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var blocked = store.TryRestoreDayFromFile(Date, source);
            Assert.False(blocked.Restored);
            Assert.Contains("没有成功读取", blocked.Error);
            Assert.StartsWith("{ 主档损坏", File.ReadAllText(mainPath));
        }
        var result = store.ReadDay(Date, new BoardSettings());
        Assert.Equal(HomeworkReadStatus.Corrupt, result.Status);
        Assert.Equal(originalBackup, File.ReadAllBytes(mainPath + ".bak"));
    }

    [Fact]
    public void MissingMain_CorruptOnlyBackup_ExplicitRestorePreservesBackupOnly()
    {
        Directory.CreateDirectory(Path.Combine(root, "days"));
        var store = new HomeworkStore(root);
        var mainPath = store.DayPath(Date);
        File.WriteAllText(mainPath + ".bak", "损坏的唯一备份", new UTF8Encoding(false));
        var originalBackup = File.ReadAllBytes(mainPath + ".bak");
        var result = store.TryRestoreDayFromFile(Date, Candidate("有效恢复来源.json", ValidDayJson("从手动修复来源恢复")));

        Assert.True(result.Restored, result.Error);
        Assert.Null(result.PreservedMainPath);
        Assert.NotNull(result.PreservedBackupPath);
        Assert.Equal(originalBackup, File.ReadAllBytes(result.PreservedBackupPath!));
        Assert.Equal("从手动修复来源恢复", store.ReadDay(Date, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
    }

    [Fact]
    public void ExplicitRestoreRollback_ThirdVersionWrittenAfterFinalCandidateCheck_IsNeverDeleted()
    {
        Directory.CreateDirectory(Path.Combine(root, "days"));
        var store = new HomeworkStore(root);
        var mainPath = store.DayPath(Date);
        AssertCorruptPair(store, mainPath);
        var originalMain = File.ReadAllBytes(mainPath);
        const string thirdVersion = "外部第三版本：回滚不得删除我";
        store.AfterExplicitRestorePublishForTests = _ => throw new IOException("模拟落定后回读失败，触发真实回滚");
        store.BeforeExplicitRestoreRollbackDeleteForTests = path => File.WriteAllText(path, thirdVersion, new UTF8Encoding(false));
        try
        {
            var result = store.TryRestoreDayFromFile(Date, Candidate("有效恢复来源.json", ValidDayJson("不应保留的候选")));

            Assert.False(result.Restored);
            Assert.NotNull(result.Error);
            Assert.True(File.Exists(mainPath), "外部第三版本必须仍在原路径");
            Assert.Equal(thirdVersion, File.ReadAllText(mainPath));
            Assert.NotNull(result.PreservedMainPath);
            Assert.Equal(originalMain, File.ReadAllBytes(result.PreservedMainPath!));
            Assert.False(File.ReadAllText(mainPath).Contains("主档损坏", StringComparison.Ordinal), "不得用放回原件覆盖外部第三版本");
        }
        finally
        {
            store.AfterExplicitRestorePublishForTests = null;
            store.BeforeExplicitRestoreRollbackDeleteForTests = null;
        }
    }

    [Fact]
    public void ExplicitRestoreRollback_ReadbackFailureWithoutExternalWriter_RemovesOwnCandidateAndRestoresOriginal()
    {
        Directory.CreateDirectory(Path.Combine(root, "days"));
        var store = new HomeworkStore(root);
        var mainPath = store.DayPath(Date);
        AssertCorruptPair(store, mainPath);
        var originalMain = File.ReadAllBytes(mainPath);
        var originalBackup = File.ReadAllBytes(mainPath + ".bak");
        store.AfterExplicitRestorePublishForTests = _ => throw new IOException("模拟落定后回读失败，触发真实回滚");
        try
        {
            var result = store.TryRestoreDayFromFile(Date, Candidate("有效恢复来源.json", ValidDayJson("应回滚自己的候选")));

            Assert.False(result.Restored);
            Assert.NotNull(result.Error);
            Assert.Equal(originalMain, File.ReadAllBytes(mainPath));
            Assert.Equal(originalBackup, File.ReadAllBytes(mainPath + ".bak"));
            Assert.Null(result.PreservedMainPath);
            Assert.Null(result.PreservedBackupPath);
        }
        finally
        {
            store.AfterExplicitRestorePublishForTests = null;
        }
    }

    private static Window Show(Control content)
    {
        if (Application.Current is { } app && !app.Styles.OfType<FluentTheme>().Any()) app.Styles.Add(new FluentTheme());
        var window = new Window { Width = 1000, Height = 760, Content = content };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [AvaloniaFact]
    public void Editor_ExplicitRecoveryButton_OnlyForCorruptDay_AndDisappearsAfterChosenValidFileRestoresEditing()
    {
        Directory.CreateDirectory(root);
        var store = new HomeworkStore(root);
        Assert.True(store.TrySaveSettings(new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(Date) }, out var e), e);
        Directory.CreateDirectory(store.DaysDirectory);
        AssertCorruptPair(store, store.DayPath(Date));
        using var session = new HomeworkBoardSession(store, new SilentLogger(), TimeSpan.FromMilliseconds(80));
        Assert.True(session.Load());
        using var host = new HomeworkBoardWindowHost(session);
        var editor = new HomeworkEditorPage(session, host);
        var window = Show(editor);
        try
        {
            var recovery = editor.GetVisualDescendants().OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "从用户选择的有效文件显式恢复当天作业");
            Assert.True(recovery.IsVisible);
            var box = editor.GetVisualDescendants().OfType<TextBox>().Single(control => AutomationProperties.GetName(control) == "语文 作业内容");
            Assert.True(box.IsReadOnly);
            Assert.False(session.IsContentWritable);

            var result = store.TryRestoreDayFromFile(Date, Candidate("供UI选择的有效副本.json", ValidDayJson("经页面流程恢复后的作业")));
            Assert.True(result.Restored, result.Error);
            Assert.True(session.Load(), session.LastError);
            Dispatcher.UIThread.RunJobs();
            Assert.False(recovery.IsVisible, "恢复成功并解锁后不应继续显示显式恢复按钮");
            Assert.True(session.IsContentWritable);
            var unlocked = editor.GetVisualDescendants().OfType<TextBox>().Single(control => AutomationProperties.GetName(control) == "语文 作业内容");
            Assert.False(unlocked.IsReadOnly, "成功重载后新渲染的编辑框必须可编辑，不能沿用只读旧控件");
            Assert.Equal("经页面流程恢复后的作业", unlocked.Text);
            Assert.Equal("经页面流程恢复后的作业", session.Day.Entry("chinese")!.PlainText);
        }
        finally
        {
            window.Close();
            editor.Dispose();
        }
    }

    [AvaloniaFact]
    public void SettingsPage_ExplicitRecoveryButton_OnlyForCorruptSettings_AndDisappearsAfterRestore()
    {
        Directory.CreateDirectory(root);
        var store = new HomeworkStore(root);
        AssertCorruptPair(store, store.SettingsPath);
        using var session = new HomeworkBoardSession(store, new SilentLogger(), TimeSpan.FromMilliseconds(80));
        Assert.True(session.Load());
        using var page = new HomeworkSettingsPage(session);
        var window = Show(page);
        try
        {
            var recovery = page.GetVisualDescendants().OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "从用户选择的有效文件显式恢复设置");
            Assert.True(recovery.IsVisible);
            Assert.False(session.IsSettingsWritable);
            var valid = new BoardSettings { ClassName = "经设置页恢复" }; valid.Normalize();
            var result = store.TryRestoreSettingsFromFile(Candidate("供设置页恢复的有效副本.json", JsonSerializer.Serialize(valid)));
            Assert.True(result.Restored, result.Error);
            Assert.True(session.Load(), session.LastError);
            Dispatcher.UIThread.RunJobs();
            Assert.False(recovery.IsVisible);
            Assert.True(session.IsSettingsWritable);
            Assert.Equal("经设置页恢复", session.Settings.ClassName);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class SilentLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
