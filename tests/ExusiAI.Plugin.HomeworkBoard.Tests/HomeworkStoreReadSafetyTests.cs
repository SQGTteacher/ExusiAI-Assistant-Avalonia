using System.Security.Cryptography;
using Avalonia.Headless.XUnit;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>P0-3：读取状态不能与缺档混淆，恢复必须保留原件，切日/重载不能把损坏占位写回去。</summary>
public sealed class HomeworkStoreReadSafetyTests : IDisposable
{
    private static readonly DateOnly Day = new(2026, 12, 13);
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-p03-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static HomeworkDay MakeDay(string text)
    {
        var settings = new BoardSettings();
        var day = HomeworkDay.Create(Day, settings.ClassName, settings.VisibleSubjects, settings.Template);
        day.Entry("chinese")!.Runs = [new RichRun { Text = text }];
        return day;
    }

    [Fact]
    public void TemporarilyUnavailable_DoesNotFallbackOrOverwriteNewerMain()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        Assert.True(store.TrySaveDay(MakeDay("较早备份"), out _));
        Assert.True(store.TrySaveDay(MakeDay("当前主档较新"), out _));
        var path = store.DayPath(Day);
        var backup = path + ".bak";
        var mainHash = Sha(path);
        var backupHash = Sha(backup);

        using (var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = store.ReadDay(Day, settings);
            Assert.Equal(HomeworkReadStatus.TemporarilyUnavailable, result.Status);
            Assert.Null(result.Value);
            Assert.False(result.IsWritable);
            Assert.False(result.FromBackup);
            Assert.False(result.Repaired);
            Assert.False(string.IsNullOrWhiteSpace(result.Error));
            Assert.Empty(Directory.GetFiles(store.DaysDirectory, "*.bad"));

            var incoming = store.LoadDay(Day, settings);
            incoming.Entry("chinese")!.Runs = [new RichRun { Text = "不得覆盖较新主档" }];
            Assert.False(store.TrySaveDay(incoming, out var saveError));
            Assert.Contains("写", saveError);
        }

        Assert.Equal(mainHash, Sha(path));
        Assert.Equal(backupHash, Sha(backup));
        var recovered = store.ReadDay(Day, settings);
        Assert.Equal(HomeworkReadStatus.Valid, recovered.Status);
        Assert.True(recovered.IsWritable);
        Assert.Equal("当前主档较新", recovered.Value!.Entry("chinese")!.PlainText);
        var current = recovered.Value;
        current.Entry("chinese")!.Runs[0].Text = "解锁后显式保存";
        Assert.True(store.TrySaveDay(current, out var error), error);
        Assert.Equal("解锁后显式保存", store.ReadDay(Day, settings).Value!.Entry("chinese")!.PlainText);
    }

    [Fact]
    public void CorruptMain_ValidBackup_PreservesOriginalBytes_AndKeepsGoodBackup()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        Assert.True(store.TrySaveDay(MakeDay("唯一有效备份"), out _));
        var path = store.DayPath(Day);
        var backup = path + ".bak";
        var original = System.Text.Encoding.UTF8.GetBytes("{ broken original bytes");
        File.WriteAllBytes(path, original);
        var backupHash = Sha(backup);

        var result = store.ReadDay(Day, settings);

        Assert.Equal(HomeworkReadStatus.Valid, result.Status);
        Assert.True(result.FromBackup);
        Assert.True(result.Repaired);
        Assert.NotNull(result.PreservedOriginalPath);
        Assert.Equal(original, File.ReadAllBytes(result.PreservedOriginalPath!));
        Assert.Contains(".recovery-", result.PreservedOriginalPath!);
        Assert.Equal(backupHash, Sha(backup));
        Assert.Equal("唯一有效备份", store.ReadDay(Day, settings).Value!.Entry("chinese")!.PlainText);
        Assert.True(store.TrySaveDay(result.Value!, out var error), error);
        Assert.Equal("唯一有效备份", store.ReadDay(Day, settings).Value!.Entry("chinese")!.PlainText);
    }

    [Fact]
    public void BothCopiesBad_ReturnsCorrupt_BlocksWrites_AndNeverReplacesOriginal()
    {
        var store = new HomeworkStore(root);
        Directory.CreateDirectory(store.DaysDirectory);
        var path = store.DayPath(Day);
        var backup = path + ".bak";
        File.WriteAllText(path, "{ bad main");
        File.WriteAllText(backup, "[not a day object]");
        var mainHash = Sha(path);
        var backupHash = Sha(backup);

        var result = store.ReadDay(Day, new BoardSettings());

        Assert.Equal(HomeworkReadStatus.Corrupt, result.Status);
        Assert.Null(result.Value);
        Assert.False(result.IsWritable);
        Assert.Equal(mainHash, Sha(path));
        Assert.Equal(backupHash, Sha(backup));
        var legacyPlaceholder = store.LoadDay(Day, new BoardSettings());
        legacyPlaceholder.Entry("chinese")!.Runs.Add(new RichRun { Text = "不能写回坏档" });
        Assert.False(store.TrySaveDay(legacyPlaceholder, out var error));
        Assert.NotNull(error);
        Assert.Equal(mainHash, Sha(path));
        Assert.Equal(backupHash, Sha(backup));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void EmptyMain_IsCorruptNotMissing_AndNotWritable()
    {
        var store = new HomeworkStore(root);
        Directory.CreateDirectory(store.DaysDirectory);
        var path = store.DayPath(Day);
        File.WriteAllBytes(path, []);
        var result = store.ReadDay(Day, new BoardSettings());
        Assert.Equal(HomeworkReadStatus.Corrupt, result.Status);
        Assert.False(result.IsWritable);
        Assert.Contains("空", result.Error);
        Assert.Empty(File.ReadAllBytes(path));
        Assert.False(store.TrySaveDay(MakeDay("不得新建"), out _));
        Assert.Empty(File.ReadAllBytes(path));
    }

    [Fact]
    public void InvalidStructures_AreRejectedWithoutChangingBytes()
    {
        var store = new HomeworkStore(root);
        Directory.CreateDirectory(store.DaysDirectory);
        var path = store.DayPath(Day);
        var cases = new (string Name, string Json)[]
        {
            ("null-entry", """{"SchemaVersion":1,"Date":"2026-12-13","Entries":[null]}"""),
            ("duplicate-subject", """{"SchemaVersion":1,"Date":"2026-12-13","Entries":[{"SubjectId":"chinese","Runs":[]},{"SubjectId":"chinese","Runs":[]}]}"""),
            ("cross-day", """{"SchemaVersion":1,"Date":"2026-12-14","Entries":[]}"""),
            ("null-runs", """{"SchemaVersion":1,"Date":"2026-12-13","Entries":[{"SubjectId":"chinese","Runs":null}]}"""),
            ("null-run", """{"SchemaVersion":1,"Date":"2026-12-13","Entries":[{"SubjectId":"chinese","Runs":[null]}]}"""),
            ("null-text", """{"SchemaVersion":1,"Date":"2026-12-13","Entries":[{"SubjectId":"chinese","Runs":[{"Text":null}]}]}"""),
            ("negative-scale", """{"SchemaVersion":1,"Date":"2026-12-13","Entries":[{"SubjectId":"chinese","Runs":[{"Text":"x","Scale":-1}]}]}"""),
            ("blank-subject", """{"SchemaVersion":1,"Date":"2026-12-13","Entries":[{"SubjectId":" ","Runs":[]}]}"""),
        };
        foreach (var item in cases)
        {
            File.WriteAllText(path, item.Json);
            File.Delete(path + ".bak");
            var hash = Sha(path);
            var result = store.ReadDay(Day, new BoardSettings());
            Assert.True(result.Status == HomeworkReadStatus.Corrupt, item.Name + " -> " + result.Status);
            Assert.Null(result.Value);
            Assert.False(result.IsWritable);
            Assert.Equal(hash, Sha(path));
            Assert.False(store.TrySaveDay(MakeDay("覆盖尝试"), out _), item.Name);
            Assert.Equal(hash, Sha(path));
        }
    }

    [Fact]
    public void UnsupportedSchema_IsNotDowngradedEvenWithOlderValidBackup()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        Assert.True(store.TrySaveDay(MakeDay("旧版备份"), out _));
        var path = store.DayPath(Day);
        var unsupported = """{"SchemaVersion":99,"Date":"2026-12-13","Entries":[]}""";
        File.WriteAllText(path, unsupported);
        var hash = Sha(path);
        var backupHash = Sha(path + ".bak");

        var result = store.ReadDay(Day, settings);

        Assert.Equal(HomeworkReadStatus.UnsupportedSchema, result.Status);
        Assert.False(result.IsWritable);
        Assert.Equal(hash, Sha(path));
        Assert.Equal(backupHash, Sha(path + ".bak"));
        Assert.DoesNotContain(Directory.GetFiles(store.DaysDirectory), file => file.EndsWith(".bad"));
        Assert.False(store.TrySaveDay(MakeDay("不能降级"), out _));
        Assert.Equal(hash, Sha(path));
    }

    [Fact]
    public void CorruptSettings_AreNotDefaultsAndCannotBeOverwritten()
    {
        var store = new HomeworkStore(root);
        Directory.CreateDirectory(root);
        File.WriteAllText(store.SettingsPath, "{ invalid settings");
        var hash = Sha(store.SettingsPath);
        var result = store.ReadSettings();
        Assert.Equal(HomeworkReadStatus.Corrupt, result.Status);
        Assert.Null(result.Value);
        Assert.False(result.IsWritable);
        var defaults = new BoardSettings { ClassName = "不应覆盖设置" };
        Assert.False(store.TrySaveSettings(defaults, out var error));
        Assert.NotNull(error);
        Assert.Equal(hash, Sha(store.SettingsPath));
    }

    [Fact]
    public void Dedupe_DeletedTargetNeedsExplicitConfirm_AndRefusesExternallyModifiedTarget()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var day = MakeDay("已落盘快照");
        Assert.True(store.TrySaveDay(day, out _));
        var path = store.DayPath(Day);
        var firstHash = Sha(path);
        Assert.True(store.TrySaveDay(day, out _));
        Assert.Equal(1, store.SkippedWrites);

        File.Delete(path);
        Assert.False(store.TrySaveDay(day, out var rewriteError));
        Assert.False(File.Exists(path));
        Assert.Contains("移除", rewriteError);
        var conflict = Assert.IsType<HomeworkStore.ConflictInfo>(store.GetConflictInfo(Day));
        Assert.Equal("missing", conflict.DiskKind);
        Assert.True(store.TryConfirmConflictRecovery(Day, day, out var confirmError), confirmError);
        Assert.True(File.Exists(path));
        Assert.Equal(firstHash, Sha(path)); // 显式确认写入的就是同一内存快照，不制造未请求的内容变化。
        Assert.Equal("已落盘快照", store.LoadDay(Day, settings).Entry("chinese")!.PlainText);

        var external = System.Text.Encoding.UTF8.GetBytes("{ external modification but valid json placeholder");
        File.WriteAllBytes(path, external);
        day.Entry("chinese")!.Runs[0].Text = "本会话旧内容不得覆盖外部";
        Assert.False(store.TrySaveDay(day, out var conflictError));
        Assert.Contains("其他程序", conflictError);
        Assert.Equal(external, File.ReadAllBytes(path));

        // 显式重载更新身份后，只有重新读取的内容才能再保存。
        File.WriteAllText(path, """{"SchemaVersion":1,"Date":"2026-12-13","Entries":[{"SubjectId":"chinese","Runs":[{"Text":"外部新内容"}]}]}""");
        var reloaded = store.ReadDay(Day, settings);
        Assert.Equal(HomeworkReadStatus.Valid, reloaded.Status);
        Assert.Equal("外部新内容", reloaded.Value!.Entry("chinese")!.PlainText);
        reloaded.Value.Entry("chinese")!.Runs[0].Text = "确认重载后的保存";
        Assert.True(store.TrySaveDay(reloaded.Value, out var saveError), saveError);
        Assert.Equal("确认重载后的保存", store.ReadDay(Day, settings).Value!.Entry("chinese")!.PlainText);
    }

    [AvaloniaFact]
    public void Session_CorruptDay_IsReadonly_ThenReloadAfterExternalRepairRestoresEditing()
    {
        Directory.CreateDirectory(root);
        var store = new HomeworkStore(root);
        var settings = new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(Day) };
        Assert.True(store.TrySaveSettings(settings, out var settingsError), settingsError);
        Directory.CreateDirectory(store.DaysDirectory);
        var path = store.DayPath(Day);
        File.WriteAllText(path, "{ broken");
        var badHash = Sha(path);
        using var session = new HomeworkBoardSession(store, new SilentLogger());
        Assert.True(session.Load());

        Assert.Equal(HomeworkReadStatus.Corrupt, session.DayLoadStatus);
        Assert.False(session.IsDayWritable);
        Assert.False(session.IsContentWritable);
        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
        Assert.NotNull(session.LastError);
        Assert.Empty(session.Day.Entry("chinese")!.Runs);

        var template = session.Settings.Template;
        session.SetTemplate(template == LayoutTemplates.SixRowsTwoColumns ? LayoutTemplates.TwoRowsThreeColumns : LayoutTemplates.SixRowsTwoColumns);
        session.UpdateSettings(s => s.ClassName = "不得改损坏日");
        session.SaveDebounced();
        Assert.False(session.RetrySave());
        Assert.Equal(template, session.Settings.Template);
        Assert.Equal(badHash, Sha(path));

        var source = new HomeworkStore(Path.Combine(root, "external-repair"));
        Assert.True(source.TrySaveDay(MakeDay("外部修复后的正文"), out var repairError), repairError);
        File.Copy(source.DayPath(Day), path, overwrite: true);
        Assert.True(session.Load());
        Assert.Equal(HomeworkReadStatus.Valid, session.DayLoadStatus);
        Assert.True(session.IsDayWritable);
        Assert.True(session.IsContentWritable);
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
        Assert.Null(session.LastError);
        Assert.Equal("外部修复后的正文", session.Day.Entry("chinese")!.PlainText);
        session.UpdateSettings(s => s.ClassName = "恢复后可以编辑");
        Assert.True(session.RetrySave());
        Assert.Equal("外部修复后的正文", new HomeworkStore(root).ReadDay(Day, session.Settings).Value!.Entry("chinese")!.PlainText);
    }

    private sealed class SilentLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
