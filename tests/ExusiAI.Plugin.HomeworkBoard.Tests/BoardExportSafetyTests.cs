using System.Security.Cryptography;
using Avalonia;
using Avalonia.Headless.XUnit;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>多页导出的快照隔离、会话互斥、取消与唯一批次发布。</summary>
public sealed class BoardExportSafetyTests
{
    private static readonly Size Size = new(1200, 800);

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static int PlannedPages(BoardTestSession fixture, Size size)
    {
        var probe = new BoardView(fixture.Session);
        try { probe.SetExportMode(true); return probe.PrepareForExport(size).PageCount; }
        finally { probe.Detach(); }
    }

    private static string[] BatchDirectories(BoardTestSession fixture)
    {
        var exports = Path.Combine(fixture.Root, "exports");
        return Directory.Exists(exports)
            ? Directory.GetDirectories(exports, "batch-*", SearchOption.AllDirectories)
            : [];
    }

    private static string[] StagingDirectories(BoardTestSession fixture)
    {
        var exports = Path.Combine(fixture.Root, "exports");
        return Directory.Exists(exports)
            ? Directory.GetDirectories(exports, ".staging-*", SearchOption.AllDirectories)
            : [];
    }

    [AvaloniaFact]
    public async Task InFlightChanges_AfterYield_DoNotAlterPagesOrExistingBatches()
    {
        using var fixture = new BoardTestSession(LayoutTemplates.SixRowsTwoColumns);
        var original = new string('甲', 800);
        fixture.SetText("chinese", original);
        fixture.Session.UpdateSettings(s => s.ClassName = "原班级");
        fixture.Session.Save();
        var originalDate = fixture.Session.CurrentDate;
        var legacy = fixture.Store.ExportPath(originalDate);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllBytes(legacy, [1, 2, 3, 4]);
        using var baselineHost = new HomeworkBoardWindowHost(fixture.Session);
        var baseline = await baselineHost.ExportImageAsync(Size, 1.0);
        Assert.True(baseline.Succeeded, baseline.StatusText);
        Assert.True(baseline.PageCount > 1);
        var baselineHashes = baseline.Files.Select(Sha).ToArray();
        var legacyHash = Sha(legacy);

        var changed = false;
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        host.ExportHooks = new BoardExportHooks(AfterYield: (index, _) =>
        {
            if (index == 0 && !changed)
            {
                changed = true;
                fixture.SetText("chinese", new string('乙', 800));
                fixture.Session.UpdateSettings(s => { s.ClassName = "新班级"; s.Template = LayoutTemplates.TwoRowsThreeColumns; });
                Assert.True(fixture.Session.GoToDay(originalDate.AddDays(1)));
            }
            return Task.CompletedTask;
        });
        var result = await host.ExportImageAsync(Size, 1.0);

        Assert.True(changed);
        Assert.Equal(originalDate.AddDays(1), fixture.Session.CurrentDate);
        Assert.True(result.Succeeded, result.StatusText);
        Assert.Equal(baseline.PageCount, result.PageCount);
        Assert.NotEqual(baseline.BatchDirectory, result.BatchDirectory);
        Assert.StartsWith(Path.Combine(fixture.Root, "exports", HomeworkDay.Format(originalDate)), result.BatchDirectory);
        Assert.Equal(baselineHashes, result.Files.Select(Sha).ToArray());
        Assert.Equal(baselineHashes, baseline.Files.Select(Sha).ToArray());
        Assert.Equal(legacyHash, Sha(legacy));
        var stored = fixture.Store.LoadDay(originalDate, new BoardSettings());
        Assert.Equal(new string('乙', 800), stored.Entry("chinese")?.PlainText ?? string.Empty);
    }

    [AvaloniaFact]
    public async Task ConcurrentExport_AcrossHosts_IsBusy_UntilLeaseReleased()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", new string('作', 800));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstHost = new HomeworkBoardWindowHost(fixture.Session);
        using var secondHost = new HomeworkBoardWindowHost(fixture.Session);
        firstHost.ExportHooks = new BoardExportHooks(AfterYield: (index, _) => index == 0 ? gate.Task : Task.CompletedTask);
        var first = firstHost.ExportImageAsync(Size, 1.0);
        var busy = await secondHost.ExportImageAsync(new Size(1500, 1000), 1.0);
        Assert.Equal(BoardExportOutcome.Busy, busy.Outcome);
        Assert.False(busy.Succeeded);
        Assert.Empty(busy.Files);
        Assert.Contains("已有导出", string.Join("", busy.Errors));
        Assert.False(first.IsCompleted);
        gate.SetResult(true);
        var completed = await first;
        Assert.True(completed.Succeeded, completed.StatusText);
    }

    [AvaloniaFact]
    public async Task CancelAfterYield_AndCorruptPage_AndPublishFailure_KeepOldBatchIntact()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", new string('作', 800));
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        var first = await host.ExportImageAsync(Size, 1.0);
        Assert.True(first.Succeeded, first.StatusText);
        Assert.True(first.PageCount > 1);
        var oldHashes = first.Files.Select(Sha).ToArray();
        var oldBatches = BatchDirectories(fixture).Length;

        using (var cts = new CancellationTokenSource())
        {
            host.ExportHooks = new BoardExportHooks(AfterYield: (index, _) =>
            {
                if (index == 1) cts.Cancel();
                return Task.CompletedTask;
            });
            var cancelled = await host.ExportImageAsync(Size, 1.0, cts.Token);
            Assert.True(cancelled.Cancelled);
            Assert.False(cancelled.Succeeded);
            Assert.Equal(BoardExportOutcome.Cancelled, cancelled.Outcome);
            Assert.Empty(cancelled.Files);
            Assert.Null(cancelled.BatchDirectory);
        }

        host.ExportHooks = new BoardExportHooks(AfterSave: (index, path) =>
        {
            if (index == 1) File.WriteAllText(path, "not a png");
        });
        var corrupt = await host.ExportImageAsync(Size, 1.0);
        Assert.Equal(BoardExportOutcome.Failed, corrupt.Outcome);
        Assert.Empty(corrupt.Files);
        Assert.Contains("第 2 页", string.Join("", corrupt.Errors));

        host.ExportHooks = new BoardExportHooks(Publish: (_, _) => throw new IOException("模拟发布失败"));
        var publishFailed = await host.ExportImageAsync(Size, 1.0);
        Assert.Equal(BoardExportOutcome.Failed, publishFailed.Outcome);
        Assert.Empty(publishFailed.Files);
        Assert.Contains("发布导出批次", string.Join("", publishFailed.Errors));

        Assert.Equal(oldBatches, BatchDirectories(fixture).Length);
        Assert.Empty(StagingDirectories(fixture));
        Assert.Equal(oldHashes, first.Files.Select(Sha).ToArray());

        host.ExportHooks = null;
        var retry = await host.ExportImageAsync(Size, 1.0);
        Assert.True(retry.Succeeded, retry.StatusText);
        Assert.NotEqual(first.BatchDirectory, retry.BatchDirectory);
        Assert.Equal(oldHashes, first.Files.Select(Sha).ToArray());
    }

    [AvaloniaFact]
    public async Task ShorterReexport_SameDate_CreatesSeparateBatchWithoutStalePages()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", new string('作', 800));
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        var first = await host.ExportImageAsync(Size, 1.0);
        Assert.True(first.Succeeded && first.PageCount > 1);
        var oldHashes = first.Files.Select(Sha).ToArray();
        fixture.SetText("chinese", "短作业");
        var second = await host.ExportImageAsync(Size, 1.0);

        Assert.True(second.Succeeded, second.StatusText);
        Assert.Equal(1, second.PageCount);
        Assert.Single(second.Files);
        Assert.NotEqual(first.BatchDirectory, second.BatchDirectory);
        Assert.Equal(second.PageCount, Directory.GetFiles(second.BatchDirectory!).Length);
        Assert.Equal(oldHashes, first.Files.Select(Sha).ToArray());
    }

    [AvaloniaFact]
    public async Task BudgetRejectedOrIncompleteLayout_PublishesNothing()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", "短作业");
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        host.ExportLimits = new BoardExportLimits(MaxBitmapBytes: 1024);
        var budget = await host.ExportImageAsync(Size, 1.0);
        Assert.Equal(BoardExportOutcome.LayoutIncomplete, budget.Outcome);
        Assert.Empty(budget.Files);
        Assert.Contains("预算", string.Join("", budget.Errors));
        Assert.Empty(BatchDirectories(fixture));

        host.ExportLimits = new BoardExportLimits();
        var tiny = await host.ExportImageAsync(new Size(250, 230), 1.0);
        Assert.Equal(BoardExportOutcome.LayoutIncomplete, tiny.Outcome);
        Assert.Empty(tiny.Files);
        Assert.Null(tiny.BatchDirectory);
        Assert.Empty(BatchDirectories(fixture));
        Assert.Empty(StagingDirectories(fixture));
    }
}
