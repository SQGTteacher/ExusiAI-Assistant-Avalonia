using System.Text.Json;
using Avalonia.Headless.XUnit;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>B7/B1：外部字节、本地草稿与确认恢复的真实磁盘测试；所有数据都在独立临时根。</summary>
public sealed class HomeworkConflictRecoveryTests : IDisposable
{
    private static readonly DateOnly Day = new(2026, 12, 22);
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-conflict-" + Guid.NewGuid().ToString("N"));
    private readonly TestLogger logger = new();
    private readonly List<string> extras = [];

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        foreach (var path in extras) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private HomeworkBoardSession CreateSession()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(Day) };
        Assert.True(store.TrySaveSettings(settings, out var error), error);
        var session = new HomeworkBoardSession(store, logger);
        Assert.True(session.Load());
        return session;
    }

    private void SetDraft(HomeworkBoardSession session, string text, bool bold = false, string? color = null)
    {
        session.Day.Entry("chinese")!.Runs = [new RichRun { Text = text, Bold = bold, Color = color, Highlight = "#10405A", Scale = 1.25 }];
    }

    private string WriteExternal(string text)
    {
        var store = new HomeworkStore(root);
        var day = store.LoadDay(Day, new BoardSettings());
        day.Entry("chinese")!.Runs = [new RichRun { Text = text, Bold = true, Color = "#E96048", Highlight = "#5A3A10", Scale = 1.6 }];
        Assert.True(store.TrySaveDay(day, out var error), error);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(store.DayPath(Day))));
    }

    private static string Hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    [AvaloniaFact]
    public async Task Conflict_IsReadOnlyCompare_SaveIndependentDraftReadback_CancelOrFailureKeepsDraftAndDoesNotConfirm()
    {
        using var session = CreateSession();
        SetDraft(session, "已落盘旧草稿");
        await session.SaveAsync();
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        var externalHash = WriteExternal("外部程序写入版本");
        var originalExternal = File.ReadAllBytes(session.Store.DayPath(Day));
        SetDraft(session, "尚未落盘的本地草稿", bold: true, color: "#5CA0F0");
        await session.SaveAsync();

        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
        Assert.True(session.HasConflict);
        var info = Assert.IsType<HomeworkStore.ConflictInfo>(session.Conflict);
        Assert.Equal("file", info.DiskKind);
        Assert.Contains("chinese", info.DiskText);
        Assert.NotNull(info.PreservedCopyPath);
        Assert.True(File.Exists(info.PreservedCopyPath));
        Assert.Equal(externalHash, Hash(info.PreservedCopyPath!));
        Assert.Equal(externalHash, Hash(session.Store.DayPath(Day)));
        Assert.Contains("尚未落盘的本地草稿", session.LocalDraftPreview);
        Assert.Contains("粗体", session.LocalDraftPreview);
        Assert.Contains("#5CA0F0", session.LocalDraftPreview);
        Assert.Contains("字号倍率 1.25", session.LocalDraftPreview);

        // 强制重试普通保存也不能覆盖或解除保护。
        Assert.False(await session.RetrySaveAsync());
        Assert.Equal(externalHash, Hash(session.Store.DayPath(Day)));
        Assert.True(session.HasConflict);

        var destination = Path.Combine(root, "drafts-test", "完整草稿.json");
        var saved = await session.SaveLocalDraftCopyAsync(destination);
        Assert.True(saved.Saved, saved.Error);
        Assert.Equal(Path.GetFullPath(destination), saved.Path);
        using var document = JsonDocument.Parse(File.ReadAllBytes(destination));
        var draftJson = document.RootElement;
        Assert.Equal("2026-12-22", draftJson.GetProperty("Date").GetString());
        var entry = draftJson.GetProperty("Entries").EnumerateArray().Single(e => e.GetProperty("SubjectId").GetString() == "chinese");
        var run = Assert.Single(entry.GetProperty("Runs").EnumerateArray().ToArray());
        Assert.Equal("尚未落盘的本地草稿", run.GetProperty("Text").GetString());
        Assert.True(run.GetProperty("Bold").GetBoolean());
        Assert.Equal("#5CA0F0", run.GetProperty("Color").GetString());
        Assert.Equal("#10405A", run.GetProperty("Highlight").GetString());
        Assert.Equal(1.25, run.GetProperty("Scale").GetDouble());

        // 另存并不解除冲突，也不修改外部原件或内存草稿。
        Assert.True(session.HasConflict);
        Assert.Equal(externalHash, Hash(session.Store.DayPath(Day)));
        Assert.Contains("尚未落盘的本地草稿", session.LocalDraftPreview);
        var existingHash = Hash(destination);
        var again = await session.SaveLocalDraftCopyAsync(destination);
        Assert.False(again.Saved);
        Assert.Equal(existingHash, Hash(destination));
        Assert.True(session.HasConflict);
        Assert.Contains("尚未落盘的本地草稿", session.LocalDraftPreview);

        // 对已经冲突的磁盘版再次确认（仍为同一首次现场）才恢复。
        Assert.True(await session.ConfirmConflictRecoveryAsync(), session.LastError + " / " + session.SaveStatus.Error);
        Assert.False(session.HasConflict);
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        var readBack = new HomeworkStore(root).LoadDay(Day, new BoardSettings());
        Assert.Equal("尚未落盘的本地草稿", readBack.Entry("chinese")!.PlainText);
        Assert.True(readBack.Entry("chinese")!.Runs[0].Bold);
        Assert.True(File.Exists(info.PreservedCopyPath));
        Assert.Equal(externalHash, Hash(info.PreservedCopyPath!));
    }

    [AvaloniaFact]
    public async Task Confirm_RechecksBytes_WhenDiskChangesAgainUpdatesCompareAndOnlySecondExplicitConfirmWrites()
    {
        using var session = CreateSession();
        SetDraft(session, "第一版已落盘");
        await session.SaveAsync();
        WriteExternal("第一次外部版本");
        SetDraft(session, "确认前保留的本地草稿");
        await session.SaveAsync();
        Assert.True(session.HasConflict);
        var firstBaseline = Assert.IsType<HomeworkStore.ConflictInfo>(session.Conflict);
        var changedHash = WriteExternal("确认时又变成第三版");

        Assert.False(await session.ConfirmConflictRecoveryAsync());
        Assert.True(session.HasConflict);
        Assert.Equal(changedHash, Hash(session.Store.DayPath(Day)));
        Assert.Contains("再次变化", session.LastError);
        Assert.Contains("确认前保留的本地草稿", session.LocalDraftPreview);
        var changed = Assert.IsType<HomeworkStore.ConflictInfo>(session.Conflict);
        Assert.Contains("chinese", changed.DiskText);
        Assert.NotEqual(firstBaseline.PreservedCopyPath, changed.PreservedCopyPath);
        Assert.True(File.Exists(changed.PreservedCopyPath));
        Assert.Equal(changedHash, Hash(changed.PreservedCopyPath!));

        Assert.True(await session.ConfirmConflictRecoveryAsync(), session.LastError);
        Assert.False(session.HasConflict);
        Assert.Equal("确认前保留的本地草稿", new HomeworkStore(root).LoadDay(Day, new BoardSettings()).Entry("chinese")!.PlainText);
    }

    [AvaloniaFact]
    public async Task ExplicitReload_DiscardsOnlyChosenDraftAndReadsExternalWithoutWritingDisk()
    {
        using var session = CreateSession();
        SetDraft(session, "初始共享版");
        await session.SaveAsync();
        var externalHash = WriteExternal("用户选择重新载入的外部版");
        SetDraft(session, "会被明确放弃的本地草稿");
        await session.SaveAsync();
        Assert.True(session.HasConflict);

        Assert.True(await session.ReloadAfterConflictAsync(), session.LastError);
        Assert.False(session.HasConflict);
        Assert.Equal(externalHash, Hash(session.Store.DayPath(Day)));
        Assert.Equal("用户选择重新载入的外部版", session.Day.Entry("chinese")!.PlainText);
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
        Assert.DoesNotContain("会被明确放弃的本地草稿", session.LocalDraftPreview);
        // 外部版被明确接受后，新编辑走正常保存，不被旧草稿修订污染。
        SetDraft(session, "重载后的新编辑");
        await session.SaveAsync();
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.Equal("重载后的新编辑", new HomeworkStore(root).LoadDay(Day, new BoardSettings()).Entry("chinese")!.PlainText);
    }

    [AvaloniaFact]
    public async Task EmptyExternal_IsEmptyNotSilentSuccess_RetainsDraft_RefusesReloadAndConfirmsOnlyExplicitly()
    {
        using var session = CreateSession();
        SetDraft(session, "已有正式版本");
        await session.SaveAsync();
        File.WriteAllBytes(session.Store.DayPath(Day), Array.Empty<byte>());
        SetDraft(session, "空外部文件下的草稿");
        await session.SaveAsync();
        Assert.True(session.HasConflict);
        var info = session.Conflict!;
        Assert.Equal("empty", info.DiskKind);
        Assert.Equal(string.Empty, info.DiskText);
        Assert.Null(info.PreservedCopyPath);
        Assert.Contains("为空", info.PreservationError);
        Assert.Contains("外部现场", session.SaveStatus.Error);
        Assert.Equal(0L, new FileInfo(session.Store.DayPath(Day)).Length);
        Assert.Contains("空外部文件下的草稿", session.LocalDraftPreview);
        Assert.False(await session.RetrySaveAsync());
        Assert.Equal(0L, new FileInfo(session.Store.DayPath(Day)).Length);
        Assert.False(await session.ReloadAfterConflictAsync());
        Assert.True(session.HasConflict);
        Assert.Contains("空外部文件下的草稿", session.LocalDraftPreview);
        Assert.True(await session.ConfirmConflictRecoveryAsync(), session.LastError);
        Assert.Equal("空外部文件下的草稿", new HomeworkStore(root).LoadDay(Day, new BoardSettings()).Entry("chinese")!.PlainText);
    }

    [AvaloniaFact]
    public async Task DeletedExternal_IsMissingNotRecreatedSilently_ExplicitConfirmOrReloadModesRemainDistinct()
    {
        using var session = CreateSession();
        SetDraft(session, "删除前正式版本");
        await session.SaveAsync();
        File.Delete(session.Store.DayPath(Day));
        SetDraft(session, "删除外部后内存草稿");
        await session.SaveAsync();
        Assert.True(session.HasConflict);
        Assert.Equal("missing", session.Conflict!.DiskKind);
        Assert.False(File.Exists(session.Store.DayPath(Day)));
        Assert.Contains("删除外部后内存草稿", session.LocalDraftPreview);
        // 先测显式确认会重建为草稿，而不是让重试偷偷重建。
        Assert.False(await session.RetrySaveAsync());
        Assert.False(File.Exists(session.Store.DayPath(Day)));
        Assert.True(await session.ConfirmConflictRecoveryAsync(), session.LastError);
        Assert.Equal("删除外部后内存草稿", new HomeworkStore(root).LoadDay(Day, new BoardSettings()).Entry("chinese")!.PlainText);
    }

    [AvaloniaFact]
    public async Task DirectoryAtTarget_IsClassifiedAndProtectsDraft_ConfirmationDoesNotDeleteDirectory()
    {
        using var session = CreateSession();
        SetDraft(session, "目录冲突前正式版本");
        await session.SaveAsync();
        var path = session.Store.DayPath(Day);
        File.Delete(path);
        Directory.CreateDirectory(path);
        SetDraft(session, "目录冲突中的内存草稿");
        await session.SaveAsync();
        Assert.True(session.HasConflict);
        Assert.Equal("directory", session.Conflict!.DiskKind);
        Assert.True(Directory.Exists(path));
        Assert.Contains("目录", session.SaveStatus.Error);
        Assert.Contains("目录冲突中的内存草稿", session.LocalDraftPreview);
        Assert.False(await session.ConfirmConflictRecoveryAsync());
        Assert.True(Directory.Exists(path));
        Assert.True(session.HasConflict);
        Assert.Contains("目录冲突中的内存草稿", session.LocalDraftPreview);
        var saved = await session.SaveLocalDraftCopyAsync(Path.Combine(root, "from-directory-conflict.json"));
        Assert.True(saved.Saved, saved.Error);
        using var savedJson = JsonDocument.Parse(File.ReadAllBytes(saved.Path!));
        var savedEntry = savedJson.RootElement.GetProperty("Entries").EnumerateArray().Single(e => e.GetProperty("SubjectId").GetString() == "chinese");
        Assert.Equal("目录冲突中的内存草稿", savedEntry.GetProperty("Runs").EnumerateArray().Single().GetProperty("Text").GetString());
    }

    [AvaloniaFact]
    public async Task DraftCopy_DirectoryDestination_ReportsFailureAndKeepsDraftWithoutChangingConflict()
    {
        using var session = CreateSession();
        SetDraft(session, "正式版");
        await session.SaveAsync();
        WriteExternal("另一个版本");
        SetDraft(session, "失败后还在这里的草稿");
        await session.SaveAsync();
        Assert.True(session.HasConflict);
        var diskHash = Hash(session.Store.DayPath(Day));
        var directory = Path.Combine(root, "not-a-file");
        Directory.CreateDirectory(directory);
        var result = await session.SaveLocalDraftCopyAsync(directory);
        Assert.False(result.Saved);
        Assert.Contains("目录", result.Error);
        Assert.True(Directory.Exists(directory));
        Assert.True(session.HasConflict);
        Assert.Equal(diskHash, Hash(session.Store.DayPath(Day)));
        Assert.Contains("失败后还在这里的草稿", session.LocalDraftPreview);
    }

    private sealed class TestLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
