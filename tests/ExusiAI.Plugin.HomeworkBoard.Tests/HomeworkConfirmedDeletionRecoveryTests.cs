using System.Diagnostics;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>r81 阻断一：明确接受删除必须保全并移出自动恢复范围的旧备份；意外缺失仍自动修复。</summary>
public sealed class HomeworkConfirmedDeletionRecoveryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-confirmed-delete-" + Guid.NewGuid().ToString("N"));
    private readonly DateOnly target = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
    private readonly TestLogger logger = new();
    public void Dispose() { try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private HomeworkBoardSession CreateSession()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(target) };
        Assert.True(store.TrySaveSettings(settings, out var error), error);
        var session = new HomeworkBoardSession(store, logger);
        Assert.True(session.Load(), session.LastError);
        return session;
    }

    private static void SetDraft(HomeworkBoardSession session, string text, bool bold = false, string color = "#5CA0F0")
        => session.Day.Entry("chinese")!.Runs = [new RichRun { Text = text, Bold = bold, Color = color, Highlight = "#10405A", Scale = 1.25 }];

    private async Task MakeMissingConflictWithLocalDraft(HomeworkBoardSession session, string draft, bool deleteBackup = false, byte[]? replaceBackup = null)
    {
        SetDraft(session, "已落盘A");
        await session.SaveAsync();
        var path = session.Store.DayPath(target);
        var backup = path + ".bak";
        Assert.True(File.Exists(backup));
        SetDraft(session, "已落盘B", bold: true, color: "#E96048");
        await session.SaveAsync();
        Assert.True(File.Exists(backup));
        File.Delete(path);
        if (deleteBackup && File.Exists(backup)) File.Delete(backup);
        if (replaceBackup is not null) File.WriteAllBytes(backup, replaceBackup);
        SetDraft(session, draft, bold: false, color: "#5CA0F0");
        await session.SaveAsync();
        Assert.Equal("missing", session.Conflict?.DiskKind);
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_FullLifecycle_ArchivesOldBackupOutsideAutoRecoveryAndAllowsFreshVersion()
    {
        using var session = CreateSession();
        var path = session.Store.DayPath(target);
        var backup = path + ".bak";
        SetDraft(session, "已落盘A");
        await session.SaveAsync();
        var backupBytes = File.ReadAllBytes(backup);
        SetDraft(session, "已落盘B", bold: true, color: "#E96048");
        await session.SaveAsync();
        File.Delete(path);
        SetDraft(session, "本地草稿C_确认后应放弃", bold: true, color: "#5CA0F0");
        await session.SaveAsync();
        Assert.Equal("missing", session.Conflict?.DiskKind);
        session.Store.BeforeWriteForTests = candidate =>
        {
            if (string.Equals(candidate, session.Store.SettingsPath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("fixture remembered setting write failure");
        };
        session.UpdateSettings(s => { s.RememberLastDate = true; s.ClassName = "确认删除后保留的未保存设置班"; });
        await session.SaveAsync();
        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);

        Assert.False(await session.ReloadAfterConflictAsync());
        Assert.True(session.HasConflict);
        Assert.Equal("missing", session.Conflict?.DiskKind);
        Assert.False(File.Exists(path));
        Assert.Contains("本地草稿C", session.LocalDraftPreview);
        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);

        Assert.False(session.HasConflict);
        Assert.Equal(string.Empty, session.Day.Entry("chinese")!.PlainText);
        Assert.False(File.Exists(path), "明确确认清空后主档不得因旧备份重新出现");
        Assert.False(File.Exists(backup), "旧备份应已离开自动恢复 .bak 路径");
        var archived = Directory.GetFiles(Path.Combine(root, "recovery-archive"), "*", SearchOption.AllDirectories);
        var archivedPath = Assert.Single(archived);
        Assert.Equal(backupBytes, File.ReadAllBytes(archivedPath));
        Assert.Equal(archivedPath, session.LastArchivedBackupPath);
        Assert.EndsWith(".bak", session.LastArchivedBackupPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("确认删除后保留的未保存设置班", session.Settings.ClassName);
        Assert.True(session.Settings.RememberLastDate);
        var failureDeadline = DateTime.UtcNow.AddSeconds(3);
        while (session.SaveStatus.Phase != HomeworkSavePhase.Failed && DateTime.UtcNow < failureDeadline)
            await Task.Delay(25);
        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
        Assert.Contains("fixture remembered setting write failure", session.SaveStatus.Error);
        Assert.Contains("fixture remembered setting write failure", session.LastError);
        session.Store.BeforeWriteForTests = null;
        await session.SaveAsync();
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);

        var other = target.AddDays(-2);
        Assert.True(session.GoToDay(other), session.LastError);
        Assert.True(session.GoToDay(target), session.LastError);
        Assert.Equal(string.Empty, session.Day.Entry("chinese")!.PlainText);
        Assert.False(File.Exists(path));
        using (var reopened = new HomeworkBoardSession(new HomeworkStore(root), logger))
        {
            Assert.True(reopened.Load(), reopened.LastError);
            Assert.Equal(target, reopened.CurrentDate);
            Assert.Equal(string.Empty, reopened.Day.Entry("chinese")!.PlainText);
        }
        Assert.False(File.Exists(path));
        Assert.Equal(backupBytes, File.ReadAllBytes(archivedPath));

        SetDraft(session, "确认删除后的新版本D", bold: true, color: "#1F9D55");
        await session.SaveAsync();
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.True(File.Exists(path));
        Assert.Equal("确认删除后的新版本D", new HomeworkStore(root).ReadDay(target, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
        Assert.True(backupBytes.AsSpan().SequenceEqual(File.ReadAllBytes(archivedPath)), "新版本重建不得覆盖或移动旧备份归档");
        Assert.Single(Directory.GetFiles(Path.Combine(root, "recovery-archive"), "*", SearchOption.AllDirectories));
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_NoBackup_ClearsWithoutCreatingArchiveOrResurrecting()
    {
        using var session = CreateSession();
        var path = session.Store.DayPath(target);
        await MakeMissingConflictWithLocalDraft(session, "无备份时应放弃的草稿C", deleteBackup: true);

        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);

        Assert.False(session.HasConflict);
        Assert.Equal(string.Empty, session.Day.Entry("chinese")!.PlainText);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".bak"));
        Assert.Null(session.LastArchivedBackupPath);
        var archiveRoot = Path.Combine(root, "recovery-archive");
        Assert.True(!Directory.Exists(archiveRoot) || Directory.GetFiles(archiveRoot, "*", SearchOption.AllDirectories).Length == 0);
        Assert.Equal(string.Empty, new HomeworkStore(root).ReadDay(target, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
        SetDraft(session, "无备份确认后的新正文");
        await session.SaveAsync();
        Assert.Equal("无备份确认后的新正文", new HomeworkStore(root).ReadDay(target, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_CorruptBackup_ArchivesExactOriginalBytesAndNeverRestores()
    {
        using var session = CreateSession();
        var path = session.Store.DayPath(target);
        var corrupt = new byte[] { 0xFF, 0xFE, 0x00, 0x7B, 0x81, 0x20 };
        await MakeMissingConflictWithLocalDraft(session, "损坏备份也不得直接删唯一原件", replaceBackup: corrupt);

        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);

        Assert.Equal(string.Empty, session.Day.Entry("chinese")!.PlainText);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".bak"));
        var archivedPath = Assert.Single(Directory.GetFiles(Path.Combine(root, "recovery-archive"), "*", SearchOption.AllDirectories));
        Assert.Equal(corrupt, File.ReadAllBytes(archivedPath));
        Assert.Equal(archivedPath, session.LastArchivedBackupPath);
        Assert.Equal(string.Empty, new HomeworkStore(root).ReadDay(target, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_ArchiveFailure_KeepsConflictDraftAndBackupUntilRetrySucceeds()
    {
        using var session = CreateSession();
        var path = session.Store.DayPath(target);
        await MakeMissingConflictWithLocalDraft(session, "归档失败后仍须保留的本地草稿C");
        var backupBytes = File.ReadAllBytes(path + ".bak");
        var blocker = Path.Combine(root, "recovery-archive");
        File.WriteAllText(blocker, "自有临时根内故意阻止归档目录创建");

        var failed = await session.ReloadAfterConflictAsync(acceptExternalDeletion: true);

        Assert.False(failed);
        Assert.True(session.HasConflict);
        Assert.Equal("missing", session.Conflict?.DiskKind);
        Assert.Contains("本地草稿C", session.LocalDraftPreview);
        Assert.Equal(backupBytes, File.ReadAllBytes(path + ".bak"));
        Assert.False(File.Exists(path));
        File.Delete(blocker);
        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);
        Assert.False(session.HasConflict);
        Assert.Equal(string.Empty, session.Day.Entry("chinese")!.PlainText);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".bak"));
        var archived = Assert.Single(Directory.GetFiles(Path.Combine(root, "recovery-archive"), "*", SearchOption.AllDirectories));
        Assert.Equal(backupBytes, File.ReadAllBytes(archived));
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_BackupChangesDuringRead_RejectsHandoffThenRequiresFreshAuthorization()
    {
        using var session = CreateSession();
        var path = session.Store.DayPath(target);
        await MakeMissingConflictWithLocalDraft(session, "确认期间备份被替换，必须保留新草稿C");
        var changedBytes = new byte[] { 0x7B, 0x22, 0x53, 0x63, 0x68, 0x65, 0x6D, 0x61, 0x22, 0x3A, 0x39, 0x7D };
        session.Store.AfterReloadConflictReadForTests = () => File.WriteAllBytes(path + ".bak", changedBytes);

        var rejected = await session.ReloadAfterConflictAsync(acceptExternalDeletion: true);

        Assert.False(rejected);
        Assert.True(session.HasConflict);
        Assert.Equal("missing", session.Conflict?.DiskKind);
        Assert.Contains("新草稿C", session.LocalDraftPreview);
        Assert.Equal(changedBytes, File.ReadAllBytes(path + ".bak"));
        Assert.False(File.Exists(path));
        Assert.False(Directory.Exists(Path.Combine(root, "recovery-archive")));
        session.Store.AfterReloadConflictReadForTests = null;
        Assert.False(await session.ReloadAfterConflictAsync());
        Assert.True(session.HasConflict);
        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);
        Assert.False(session.HasConflict);
        Assert.Equal(string.Empty, session.Day.Entry("chinese")!.PlainText);
        var archived = Assert.Single(Directory.GetFiles(Path.Combine(root, "recovery-archive"), "*", SearchOption.AllDirectories));
        Assert.Equal(changedBytes, File.ReadAllBytes(archived));
    }

    [Fact]
    public void AccidentalMissingMain_WithValidBackup_StillAutoRecovers()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings();
        var day = HomeworkDay.Create(target, settings.ClassName, settings.VisibleSubjects, settings.Template);
        day.Entry("chinese")!.Runs = [new RichRun { Text = "意外丢失前的备份A", Bold = true, Color = "#E96048" }];
        Assert.True(store.TrySaveDay(day, out var error), error);
        day.Entry("chinese")!.Runs = [new RichRun { Text = "意外丢失前最新B" }];
        Assert.True(store.TrySaveDay(day, out error), error);
        var path = store.DayPath(target);
        var originalBackup = File.ReadAllBytes(path + ".bak");
        File.Delete(path);

        var result = new HomeworkStore(root).ReadDay(target, settings);

        Assert.Equal(HomeworkReadStatus.Valid, result.Status);
        Assert.True(result.Repaired);
        Assert.True(result.FromBackup);
        Assert.Equal("意外丢失前的备份A", result.Value!.Entry("chinese")!.PlainText);
        Assert.Equal(originalBackup, File.ReadAllBytes(path));
        Assert.False(Directory.Exists(Path.Combine(root, "recovery-archive")));
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_ArchiveMovesThenHandoffInterrupted_RetryCompletesSameArchiveOnce()
    {
        using var session = CreateSession();
        var path = session.Store.DayPath(target);
        await MakeMissingConflictWithLocalDraft(session, "归档移出后交接中断仍须保留的草稿C");
        var backupBytes = File.ReadAllBytes(path + ".bak");
        string? archivedSeen = null;
        session.Store.AfterConfirmDeletionArchiveMoveForTests = archived =>
        {
            archivedSeen = archived;
            throw new IOException("fixture archive handoff interrupted after move");
        };

        var interrupted = await session.ReloadAfterConflictAsync(acceptExternalDeletion: true);

        Assert.False(interrupted);
        Assert.NotNull(archivedSeen);
        Assert.True(session.HasConflict, "旧备份虽已归档，但未完成交接前不得解除草稿保护");
        Assert.Contains("归档", session.LastError);
        Assert.Contains("中断", session.LastError);
        Assert.Contains("草稿C", session.LocalDraftPreview);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".bak"));
        Assert.Equal(archivedSeen, session.Store.LastArchivedBackupPath);
        Assert.Null(session.LastArchivedBackupPath);
        var only = Assert.Single(Directory.GetFiles(Path.Combine(root, "recovery-archive"), "*", SearchOption.AllDirectories));
        Assert.Equal(archivedSeen, only);
        Assert.Equal(backupBytes, File.ReadAllBytes(only));
        session.Store.AfterConfirmDeletionArchiveMoveForTests = null;

        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);

        Assert.False(session.HasConflict);
        Assert.Equal(string.Empty, session.Day.Entry("chinese")!.PlainText);
        Assert.Equal(only, session.LastArchivedBackupPath);
        Assert.Equal(only, Assert.Single(Directory.GetFiles(Path.Combine(root, "recovery-archive"), "*", SearchOption.AllDirectories)));
        Assert.Equal(backupBytes, File.ReadAllBytes(only));
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".bak"));
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_BackupChangesJustBeforeArchiveMove_RejectsWithoutMovingThenFreshAuthorizationArchivesNewOriginal()
    {
        using var session = CreateSession();
        var path = session.Store.DayPath(target);
        await MakeMissingConflictWithLocalDraft(session, "归档移动前备份变化仍须保留草稿C");
        var changedBytes = new byte[] { 0x7B, 0x22, 0x53, 0x63, 0x68, 0x65, 0x6D, 0x61, 0x22, 0x3A, 0x31, 0x30, 0x7D };
        session.Store.BeforeConfirmDeletionArchiveMoveForTests = backupPath => File.WriteAllBytes(backupPath, changedBytes);

        var rejected = await session.ReloadAfterConflictAsync(acceptExternalDeletion: true);

        Assert.False(rejected);
        Assert.True(session.HasConflict);
        Assert.Contains("草稿C", session.LocalDraftPreview);
        Assert.Equal(changedBytes, File.ReadAllBytes(path + ".bak"));
        Assert.False(Directory.Exists(Path.Combine(root, "recovery-archive")));
        Assert.False(File.Exists(path));
        session.Store.BeforeConfirmDeletionArchiveMoveForTests = null;
        Assert.False(await session.ReloadAfterConflictAsync());
        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);
        Assert.False(session.HasConflict);
        Assert.Equal(string.Empty, session.Day.Entry("chinese")!.PlainText);
        var archived = Assert.Single(Directory.GetFiles(Path.Combine(root, "recovery-archive"), "*", SearchOption.AllDirectories));
        Assert.Equal(changedBytes, File.ReadAllBytes(archived));
    }

    private async Task<(HomeworkBoardSession Session, string Path, string Backup, byte[] Original, string Archive)> InterruptArchiveAfterMove(string draft)
    {
        var session = CreateSession();
        var path = session.Store.DayPath(target);
        var backup = path + ".bak";
        await MakeMissingConflictWithLocalDraft(session, draft);
        var original = File.ReadAllBytes(backup);
        string? archive = null;
        session.Store.AfterConfirmDeletionArchiveMoveForTests = destination =>
        {
            archive = destination;
            throw new IOException("fixture archive handoff interrupted after move");
        };
        Assert.False(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true));
        Assert.NotNull(archive);
        Assert.Equal(original, File.ReadAllBytes(archive));
        session.Store.AfterConfirmDeletionArchiveMoveForTests = null;
        return (session, path, backup, original, archive);
    }

    private static void AssertDraftProtected(HomeworkBoardSession session, string path, string expectedDraft)
    {
        Assert.True(session.HasConflict);
        Assert.Equal("missing", session.Conflict?.DiskKind);
        Assert.Contains(expectedDraft, session.LocalDraftPreview);
        Assert.NotNull(session.Conflict);
        Assert.False(session.Store.TrySaveDay(session.Day, out var blocked), "冲突未解除前必须继续拒绝保存草稿");
        Assert.Contains("保留现有备份", blocked);
        Assert.False(File.Exists(path));
        Assert.Null(session.LastArchivedBackupPath);
    }

    private static byte[] ThirdVersionBytes(DateOnly target, string text)
    {
        var day = HomeworkDay.Create(target, new BoardSettings().ClassName, new BoardSettings().VisibleSubjects, new BoardSettings().Template);
        day.Entry("chinese")!.Runs = [new RichRun { Text = text }];
        return JsonSerializer.SerializeToUtf8Bytes(day, new JsonSerializerOptions { WriteIndented = true });
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_ArchiveLostAfterMove_RetryRejectsUntilExactOriginalRestored()
    {
        var fixture = await InterruptArchiveAfterMove("丢失归档后仍须保留的草稿C");
        using var session = fixture.Session;
        File.Delete(fixture.Archive);

        Assert.False(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true));

        AssertDraftProtected(session, fixture.Path, "草稿C");
        Assert.Contains("归档", session.LastError);
        Assert.False(File.Exists(fixture.Archive));
        Assert.Null(session.Store.LastArchivedBackupPath);
        File.WriteAllBytes(fixture.Archive, fixture.Original);
        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);
        Assert.False(session.HasConflict);
        Assert.Equal(string.Empty, session.Day.Entry("chinese")!.PlainText);
        Assert.Equal(fixture.Archive, Assert.Single(Directory.GetFiles(session.Store.RecoveryArchiveDirectory, "*", SearchOption.AllDirectories)));
        Assert.Equal(fixture.Original, File.ReadAllBytes(fixture.Archive));
        Assert.False(File.Exists(fixture.Backup));
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_ArchiveSameLengthBytesChanged_RetryRejectsAndLeavesChangedFileUntouched()
    {
        var fixture = await InterruptArchiveAfterMove("归档内容变化后仍须保留的草稿C");
        using var session = fixture.Session;
        var changed = fixture.Original.ToArray();
        changed[0] ^= 0x01;
        File.WriteAllBytes(fixture.Archive, changed);

        Assert.False(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true));

        AssertDraftProtected(session, fixture.Path, "草稿C");
        Assert.Contains("归档", session.LastError);
        Assert.Equal(changed, File.ReadAllBytes(fixture.Archive));
        Assert.False(File.Exists(fixture.Backup));
        Assert.Null(session.Store.LastArchivedBackupPath);
        File.WriteAllBytes(fixture.Archive, fixture.Original);
        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);
        Assert.False(session.HasConflict);
        Assert.Equal(fixture.Original, File.ReadAllBytes(fixture.Archive));
        Assert.Single(Directory.GetFiles(session.Store.RecoveryArchiveDirectory, "*", SearchOption.AllDirectories));
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_ArchiveLockedDuringRetry_RejectsThenSucceedsAfterUnlock()
    {
        var fixture = await InterruptArchiveAfterMove("归档被占用时仍须保留的草稿C");
        using var session = fixture.Session;
        using (var held = new FileStream(fixture.Archive, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true));
            AssertDraftProtected(session, fixture.Path, "草稿C");
            Assert.Contains("归档", session.LastError);
        }
        Assert.Equal(fixture.Original, File.ReadAllBytes(fixture.Archive));
        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);
        Assert.False(session.HasConflict);
        Assert.Equal(fixture.Archive, Assert.Single(Directory.GetFiles(session.Store.RecoveryArchiveDirectory, "*", SearchOption.AllDirectories)));
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_ArchiveBecomesDirectoryOrJunction_RetryRejectsAndPreservesTarget()
    {
        var fixture = await InterruptArchiveAfterMove("归档变为目录或链接后仍须保留的草稿C");
        using var session = fixture.Session;
        File.Delete(fixture.Archive);
        Directory.CreateDirectory(fixture.Archive);
        var marker = Path.Combine(fixture.Archive, "sentinel.txt");
        File.WriteAllText(marker, "目录占用哨兵");
        Assert.False(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true));
        AssertDraftProtected(session, fixture.Path, "草稿C");
        Assert.Contains("归档", session.LastError);
        Assert.True(File.Exists(marker));
        Directory.Delete(fixture.Archive, recursive: true);

        var decoy = Path.Combine(session.Store.Root, "archive-junction-target");
        Directory.CreateDirectory(decoy);
        var decoyFile = Path.Combine(decoy, "original.json.bak");
        File.WriteAllBytes(decoyFile, fixture.Original);
        var start = new ProcessStartInfo("cmd.exe", "/d /c mklink /J \"" + fixture.Archive + "\" \"" + decoy + "\"") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        using (var process = Process.Start(start)!)
        {
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, stderr);
        }
        Assert.False(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true));
        AssertDraftProtected(session, fixture.Path, "草稿C");
        Assert.Contains("归档", session.LastError);
        Assert.Equal(fixture.Original, File.ReadAllBytes(decoyFile));
        Directory.Delete(fixture.Archive);
        Assert.True(Directory.Exists(decoy));
        File.WriteAllBytes(fixture.Archive, fixture.Original);
        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);
        Assert.False(session.HasConflict);
        Assert.Equal(fixture.Archive, Assert.Single(Directory.GetFiles(session.Store.RecoveryArchiveDirectory, "*", SearchOption.AllDirectories)));
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_MainReappearsAfterArchiveMove_DoesNotClearUntilFreshComparison()
    {
        using var session = CreateSession();
        var path = session.Store.DayPath(target);
        var backup = path + ".bak";
        await MakeMissingConflictWithLocalDraft(session, "主档重新出现时仍须保留的草稿C");
        var original = File.ReadAllBytes(backup);
        var third = ThirdVersionBytes(target, "归档后出现的外部第三版D");
        string? archive = null;
        session.Store.AfterConfirmDeletionArchiveMoveForTests = destination =>
        {
            archive = destination;
            File.WriteAllBytes(path, third);
        };

        Assert.False(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true));

        Assert.NotNull(archive);
        Assert.True(session.HasConflict);
        Assert.Equal("file", session.Conflict?.DiskKind);
        Assert.Contains("草稿C", session.LocalDraftPreview);
        Assert.Equal(third, File.ReadAllBytes(path));
        Assert.Equal(original, File.ReadAllBytes(archive));
        Assert.False(File.Exists(backup));
        Assert.Null(session.LastArchivedBackupPath);
        Assert.Contains("重新", session.LastError);
        session.Store.AfterConfirmDeletionArchiveMoveForTests = null;
        Assert.True(await session.ReloadAfterConflictAsync(), session.LastError);
        Assert.False(session.HasConflict);
        Assert.Equal("归档后出现的外部第三版D", session.Day.Entry("chinese")!.PlainText);
        Assert.Equal(original, File.ReadAllBytes(archive));
    }

    [AvaloniaFact]
    public async Task ConfirmedDeletion_BackupRebuiltAfterArchiveMove_RequiresNewAuthorizationAndArchivesSeparately()
    {
        using var session = CreateSession();
        var path = session.Store.DayPath(target);
        var backup = path + ".bak";
        await MakeMissingConflictWithLocalDraft(session, "备份重建时仍须保留的草稿C");
        var original = File.ReadAllBytes(backup);
        var rebuilt = ThirdVersionBytes(target, "归档后重建的新备份B2");
        string? firstArchive = null;
        session.Store.AfterConfirmDeletionArchiveMoveForTests = destination =>
        {
            firstArchive = destination;
            File.WriteAllBytes(backup, rebuilt);
        };

        Assert.False(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true));

        Assert.NotNull(firstArchive);
        Assert.True(session.HasConflict);
        Assert.Equal("missing", session.Conflict?.DiskKind);
        Assert.Contains("草稿C", session.LocalDraftPreview);
        Assert.Equal(rebuilt, File.ReadAllBytes(backup));
        Assert.Equal(original, File.ReadAllBytes(firstArchive));
        Assert.Null(session.LastArchivedBackupPath);
        session.Store.AfterConfirmDeletionArchiveMoveForTests = null;
        Assert.False(await session.ReloadAfterConflictAsync());
        Assert.True(session.HasConflict);
        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);
        Assert.False(session.HasConflict);
        Assert.False(File.Exists(backup));
        var archives = Directory.GetFiles(session.Store.RecoveryArchiveDirectory, "*", SearchOption.AllDirectories);
        Assert.Equal(2, archives.Length);
        Assert.Contains(archives, file => File.ReadAllBytes(file).AsSpan().SequenceEqual(original));
        Assert.Contains(archives, file => File.ReadAllBytes(file).SequenceEqual(rebuilt));
        Assert.NotEqual(firstArchive, session.LastArchivedBackupPath);
    }

    [AvaloniaFact]
    public async Task CompatibilityReload_DefaultMissingRequiresExplicitDeletionConfirmation()
    {
        using var session = CreateSession();
        var path = session.Store.DayPath(target);
        var backup = path + ".bak";
        await MakeMissingConflictWithLocalDraft(session, "兼容入口默认不得接受的草稿C");
        var original = File.ReadAllBytes(backup);

        Assert.False(session.Store.TryReloadDayAfterConflict(target, out var value, out var error));

        Assert.Null(value);
        Assert.Contains("确认", error);
        AssertDraftProtected(session, path, "草稿C");
        Assert.Equal(original, File.ReadAllBytes(backup));
        Assert.False(Directory.Exists(session.Store.RecoveryArchiveDirectory));
        Assert.True(session.Store.TryReloadDayAfterConflict(target, acceptExternalDeletion: true, out var accepted, out var confirmedError), confirmedError);
        Assert.Null(accepted);
        Assert.Null(confirmedError);
        Assert.Null(session.Store.GetConflictInfo(target));
        Assert.False(File.Exists(backup));
        var archived = Assert.Single(Directory.GetFiles(session.Store.RecoveryArchiveDirectory, "*", SearchOption.AllDirectories));
        Assert.Equal(original, File.ReadAllBytes(archived));
    }
    private sealed class TestLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
