using System.Globalization;
using System.Text;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;
using ExusiAI.TestSupport;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>r81 阻断二：只在本轮随机自有根创建真实NTFS链接/模拟外部，不把外部目录挂入业务根；清理先摘除重解析点。</summary>
public sealed class HomeworkSymlinkOwnershipTests
{
    private static string DateText(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string DayJson(DateOnly date, string text) => System.Text.Json.JsonSerializer.Serialize(new
    {
        SchemaVersion = 1,
        Date = DateText(date),
        ClassName = "本轮自建模拟外部班",
        Template = "six-rows-two-columns",
        UpdatedAt = "2026-01-01T00:00:00+00:00",
        Entries = new[] { new { SubjectId = "chinese", Visible = true, Runs = new[] { new { Text = text, Bold = true, Color = "#E96048", Highlight = "#5A3A10", Scale = 1.6 } } } },
    });

    [NtfsFact]
    public void Prune_RealOwnedNtfsSymlinkMain_RejectsWholePairAndLeavesOwnedVictimAndBackupBytesUnchanged()
    {
        using var ws = OwnedTestWorkspace.Adopt("homework-linked-old");
        var oldDate = ws.OldDate;
        var date = DateText(oldDate);
        var victim = ws.Resolve("simulated-external/" + date + ".json");
        var foreignBackup = ws.Resolve("simulated-external/" + date + ".json.bak");
        var backup = ws.Resolve("days/" + date + ".json.bak");
        var main = ws.Resolve("days/" + date + ".json");
        Assert.True((File.GetAttributes(main) & FileAttributes.ReparsePoint) != 0, "父进程必须提供真实文件符号链接");
        var backupBytes = File.ReadAllBytes(backup);
        var victimBytes = File.ReadAllBytes(victim);
        var foreignBackupBytes = File.ReadAllBytes(foreignBackup);
        Assert.NotEqual(FileAttributes.Directory, File.GetAttributes(main) & FileAttributes.Directory);
        Assert.True((File.GetAttributes(main) & FileAttributes.ReparsePoint) != 0, "必须是本轮创建的真实NTFS文件符号链接，不是普通副本");

        var removed = new HomeworkStore(ws.Root).Prune();

        Assert.Equal(0, removed);
        Assert.True((File.GetAttributes(main) & FileAttributes.ReparsePoint) != 0, "拒绝清理必须保留链接自身");
        Assert.Equal(victim, new FileInfo(main).ResolveLinkTarget(false)!.FullName);
        Assert.Equal(victimBytes, File.ReadAllBytes(victim));
        Assert.Equal(foreignBackupBytes, File.ReadAllBytes(foreignBackup));
        Assert.Equal(backupBytes, File.ReadAllBytes(backup));
    }

    [NtfsFact]
    public void Prune_RealJunctionDaysToOwnedSimulatedExternal_DoesNotEnumerateDeleteExpiredMainOrValidBackup()
    {
        using var ws = OwnedTestWorkspace.Create("hb-junction");
        var oldDate = ws.OldDate;
        var earlier = oldDate.AddDays(-1);
        var external = ws.EnsureDirectory("simulated-external/unlisted-data");
        foreach (var date in new[] { oldDate, earlier })
        {
            var d = DateText(date);
            ws.WriteFile("simulated-external/unlisted-data/" + d + ".json", DayJson(date, "未列入任何清单的有效过期正文 " + d));
            ws.WriteFile("simulated-external/unlisted-data/" + d + ".json.bak", DayJson(date, "未列入任何清单的有效备份 " + d));
        }
        ws.WriteFile("simulated-external/unlisted-data/ordinary-valid-old.json", DayJson(oldDate, "不匹配日期命名的有效普通文件"));
        var before = OwnedTestWorkspace.CaptureOwnedTree(external);
        var junction = ws.CreateJunction("days", "simulated-external/unlisted-data");
        var store = new HomeworkStore(ws.Root);

        var removed = store.Prune();

        Assert.Equal(0, removed);
        Assert.Contains("days-reparse-root", store.LastPruneSummary);
        Assert.Equal(before, OwnedTestWorkspace.CaptureOwnedTree(external));
        Assert.True((File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0);
    }

    [NtfsFact]
    public void InterruptedOwnedHomeworkFixture_DisposesOnlyOwnedRootThroughSameReleaseAndDetachesOwnedJunction()
    {
        var ws = OwnedTestWorkspace.Create("hb-interrupt");
        var root = ws.Root;
        var external = ws.EnsureDirectory("simulated-external/owned-target");
        ws.WriteFile("simulated-external/owned-target/keep-while-running.json", "{\"sentinel\":true}");
        var junction = ws.CreateJunction("days", "simulated-external/owned-target");
        Assert.True((File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0);
        Action interrupt = () =>
        {
            try { throw new OperationCanceledException("模拟测试中断：释放必须走摘除junction再清理自有根的同一条路径"); }
            finally { ws.Dispose(); }
        };

        var caught = Record.Exception(interrupt);

        Assert.IsType<OperationCanceledException>(caught);
        Assert.False(Directory.Exists(root), "自有根应已安全释放");
        Assert.False(Directory.Exists(external), "模拟外部也在同一个自有根内，摘除链接后应由同一释放流程清理");
        Assert.True(ws.OwnsNothingForTests);
    }

    [NtfsFact]
    public void JunctionCreationFailureAfterPartialAttach_UsesSameReleaseAndLeavesNoOwnedRootOrTarget()
    {
        var ws = OwnedTestWorkspace.Create("hb-create-fail");
        var root = ws.Root;
        ws.EnsureDirectory("simulated-external/owned-target");

        var failure = Assert.Throws<IOException>(() => ws.CreateJunction("days", "simulated-external/owned-target", failAfterCreateForTest: true));

        Assert.Contains("simulated creation failure", failure.Message);
        Assert.False(Directory.Exists(root));
        Assert.True(ws.OwnsNothingForTests);
    }

    [NtfsFact]
    public void Prune_BrokenOwnedFileSymlink_IsRejectedWithoutRepairAndReleaseCanRemoveLink()
    {
        using var ws = OwnedTestWorkspace.Adopt("homework-linked-old");
        var date = DateText(ws.OldDate);
        var victim = ws.Resolve("simulated-external/" + date + ".json");
        var link = ws.Resolve("days/" + date + ".json");
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "必须是父进程预建的真实文件符号链接");
        File.Delete(victim);
        var backup = ws.Resolve("days/" + date + ".json.bak");
        var backupBytes = File.ReadAllBytes(backup);
        var store = new HomeworkStore(ws.Root);

        var removed = store.Prune();

        Assert.Equal(0, removed);
        Assert.True(File.Exists(backup));
        Assert.Equal(backupBytes, File.ReadAllBytes(backup));
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "断链自身仍在，清理不得悄悄修复或跟随");
    }

    [NtfsFact]
    public void Prune_LockedOwnedTarget_IsSkippedThenReadableAgainWithoutByteChange()
    {
        using var ws = OwnedTestWorkspace.Adopt("homework-linked-old");
        var date = DateText(ws.OldDate);
        var victim = ws.Resolve("simulated-external/" + date + ".json");
        var backup = ws.Resolve("days/" + date + ".json.bak");
        Assert.True((File.GetAttributes(ws.Resolve("days/" + date + ".json")) & FileAttributes.ReparsePoint) != 0);
        var bytes = File.ReadAllBytes(victim);
        using var hold = new FileStream(victim, FileMode.Open, FileAccess.Read, FileShare.None);
        var store = new HomeworkStore(ws.Root);
        var removed = store.Prune();
        Assert.Equal(0, removed);
        Assert.True(File.Exists(victim));
        hold.Dispose();
        Assert.Equal(bytes, File.ReadAllBytes(victim));
        Assert.Equal(bytes, File.ReadAllBytes(backup));
        Assert.Equal(bytes, File.ReadAllBytes(ws.Resolve("simulated-external/" + date + ".json.bak")));
    }

    [NtfsFact]
    public void TwoIndependentStoreInstances_SameOwnedRootCanReadSameDay_OwnershipIsNotDirectoryMutex()
    {
        using var ws = OwnedTestWorkspace.Create("hb-two");
        var day = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
        var first = new HomeworkStore(ws.Root);
        var second = new HomeworkStore(ws.Root);
        var savedDay = HomeworkDay.Create(day, "第一实例写入", new BoardSettings().VisibleSubjects, new BoardSettings().Template);
        Assert.True(first.TrySaveDay(savedDay, out var error), error);

        var readBySecond = second.ReadDay(day, new BoardSettings());

        Assert.Equal(HomeworkReadStatus.Valid, readBySecond.Status);
        Assert.Equal("第一实例写入", readBySecond.Value!.ClassName);
        Assert.NotSame(first, second);
        Assert.True(Directory.Exists(ws.Root));
    }

    [NtfsFact]
    public void InvalidRoot_RegularFileInsteadOfDirectory_PruneLeavesOwnedSentinelUntouched()
    {
        using var ws = OwnedTestWorkspace.Create("hb-invalid-root");
        var sentinel = ws.WriteFile("not-a-directory-root", "无效业务根下/旁的自有哨兵必须原样保留");
        var before = OwnedTestWorkspace.CaptureOwnedTree(ws.Root);
        var store = new HomeworkStore(sentinel);

        var removed = store.Prune();

        Assert.Equal(0, removed);
        Assert.Equal(before, OwnedTestWorkspace.CaptureOwnedTree(ws.Root));
    }
}
