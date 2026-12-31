using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>多页离屏导出：不显示窗口、逐页按序写盘、文件规则可直接排序，且报告/取消/错误都可观察。</summary>
public sealed class BoardExportTests
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static int PlannedPageCount(BoardTestSession fixture, Size size)
    {
        var probe = new BoardView(fixture.Session);
        try
        {
            probe.SetExportMode(true);
            return probe.PrepareForExport(size).PageCount;
        }
        finally
        {
            probe.Detach();
        }
    }

    /// <summary>解出 PNG 的像素：是否被真正画出来（不透明像素）以及非白墨量（用于确认第 1 页不是续页）。</summary>
    private static (int Opaque, int Ink) PixelStats(string path)
    {
        using var source = new Bitmap(path);
        using var target = new WriteableBitmap(source.PixelSize, source.Dpi, null, AlphaFormat.Unpremul);
        using var locked = target.Lock();
        source.CopyPixels(locked, AlphaFormat.Unpremul);
        var buffer = new byte[locked.RowBytes * locked.Size.Height];
        Marshal.Copy(locked.Address, buffer, 0, buffer.Length);
        var opaque = 0;
        var ink = 0;
        for (var y = 0; y < locked.Size.Height; y++)
        {
            for (var x = 0; x < locked.Size.Width; x++)
            {
                var i = y * locked.RowBytes + x * 4;
                if (buffer[i + 3] == 0)
                {
                    continue;
                }

                opaque++;
                if (buffer[i] < 245 || buffer[i + 1] < 245 || buffer[i + 2] < 245)
                {
                    ink++;
                }
            }
        }

        return (opaque, ink);
    }

    private static (int Width, int Height) PngSize(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length >= 24);
        Assert.Equal(PngSignature, bytes.AsSpan(0, 8).ToArray());
        return (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)), BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)));
    }

    [AvaloniaFact]
    public async Task MultiPageExport_WritesEveryPageInNaturalOrder_WithoutOpeningWindow()
    {
        using var fixture = new BoardTestSession(LayoutTemplates.SixRowsTwoColumns);
        fixture.SetText("chinese", new string('作', 800));
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        Assert.False(host.IsOpen);

        var size = new Size(1200, 800);
        var pageCount = PlannedPageCount(fixture, size);
        Assert.True(pageCount > 1);

        var result = await host.ExportImageAsync(size, 1.0);

        Assert.False(host.IsOpen);
        Assert.False(result.Cancelled);
        Assert.Empty(result.Errors);
        Assert.True(result.Succeeded, result.StatusText);
        Assert.Equal(pageCount, result.PageCount);
        Assert.Equal(pageCount, result.Files.Count);

        var batchDirectory = result.BatchDirectory;
        Assert.NotNull(batchDirectory);
        Assert.True(Directory.Exists(batchDirectory));
        Assert.StartsWith(Path.Combine(fixture.Root, "exports", HomeworkDay.Format(fixture.Session.CurrentDate)), batchDirectory);
        var basePath = Path.Combine(batchDirectory, "export-" + HomeworkDay.Format(fixture.Session.CurrentDate));
        var expectedPaths = Enumerable.Range(0, pageCount)
            .Select(index => HomeworkBoardWindowHost.ExportPagePath(basePath, index, pageCount))
            .ToList();
        Assert.Equal(expectedPaths, result.Files);
        Assert.Equal(result.Files.OrderBy(path => path, StringComparer.Ordinal).ToList(), result.Files);
        Assert.Equal("-01.png", result.Files[0][^7..]);
        Assert.Equal("-" + pageCount.ToString("D2") + ".png", result.Files[^1][^7..]);
        Assert.Contains("共 " + pageCount + " 页", result.StatusText);

        var hashes = new HashSet<string>();
        foreach (var file in result.Files)
        {
            Assert.True(File.Exists(file), file);
            Assert.True(new FileInfo(file).Length > PngSignature.Length);
            var (width, height) = PngSize(file);
            Assert.Equal(1200, width);
            Assert.Equal(800, height);
            Assert.True(hashes.Add(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))));
        }

        Assert.Equal(pageCount, hashes.Count);

        // 不能只是「有 PNG 文件」：之前离屏 BoardView 没有模板导致两张都是全透明空白图。
        var stats = result.Files.Select(PixelStats).ToList();
        Assert.All(stats, s => Assert.Equal(1200 * 800, s.Opaque));
        Assert.All(stats, s => Assert.True(s.Ink > 0));
        Assert.True(stats[0].Ink > stats[^1].Ink,
            "第 1 页应有六个科目，墨量应大于续页：" + string.Join(",", stats.Select(s => s.Ink)));
    }

    [Fact]
    public void ExportPagePath_KeepsSinglePageName_AndNumbersMultiPageInSortableOrder()
    {
        var basePath = Path.Combine(Path.GetTempPath(), "board", "export-2026-12-20.png");
        Assert.Equal(basePath, HomeworkBoardWindowHost.ExportPagePath(basePath, 0, 1));

        var paths = Enumerable.Range(0, 12)
            .Select(index => HomeworkBoardWindowHost.ExportPagePath(basePath, index, 12))
            .ToList();
        Assert.Equal(Path.Combine(Path.GetTempPath(), "board", "export-2026-12-20-01.png"), paths[0]);
        Assert.Equal(Path.Combine(Path.GetTempPath(), "board", "export-2026-12-20-12.png"), paths[^1]);
        Assert.Equal(paths.OrderBy(path => path, StringComparer.Ordinal).ToList(), paths);
        Assert.Equal(12, paths.Distinct().Count());
    }

    [AvaloniaFact]
    public async Task PreCancelledExport_ReturnsCancelled_WithoutWritingAnyFile()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", new string('作', 800));
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await host.ExportImageAsync(new Size(1200, 800), 1.0, cts.Token);

        Assert.True(result.Cancelled);
        Assert.False(result.Succeeded);
        Assert.True(result.PageCount > 0);
        Assert.Empty(result.Files);
        Assert.Empty(result.Errors);
        Assert.Contains("已取消", result.StatusText);
        Assert.False(host.IsOpen);
        var exports = Path.Combine(fixture.Root, "exports");
        Assert.True(!Directory.Exists(exports) || Directory.GetFiles(exports).Length == 0);
    }

    [AvaloniaFact]
    public async Task PerPageExportFailure_IsReported_AndStopsSubsequentPages()
    {
        using var fixture = new BoardTestSession(LayoutTemplates.SixRowsTwoColumns);
        fixture.SetText("chinese", "短作业");
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        var size = new Size(1500, 1000);
        var pageCount = PlannedPageCount(fixture, size);
        Assert.Equal(1, pageCount);

        host.ExportHooks = new BoardExportHooks(AfterSave: (_, _) => throw new IOException("模拟磁盘写满"));
        var result = await host.ExportImageAsync(size, 1.0);

        Assert.False(result.Succeeded);
        Assert.False(result.Cancelled);
        Assert.Equal(BoardExportOutcome.Failed, result.Outcome);
        Assert.Equal(1, result.PageCount);
        Assert.Empty(result.Files);
        var error = Assert.Single(result.Errors);
        Assert.StartsWith("第 1 页：", error);
        Assert.Contains("模拟磁盘写满", error);
        Assert.StartsWith("导出失败", result.StatusText);
        Assert.Null(result.BatchDirectory);
        Assert.False(host.IsOpen);
        var exports = Path.Combine(fixture.Root, "exports");
        Assert.True(!Directory.Exists(exports) || !Directory.EnumerateFileSystemEntries(exports, "*", SearchOption.AllDirectories)
            .Any(path => Path.GetFileName(path).StartsWith("batch-", StringComparison.Ordinal)));
    }

    [AvaloniaFact]
    public async Task SinglePageExport_KeepsLegacyFileName_AndHonorsScale()
    {
        using var fixture = new BoardTestSession(LayoutTemplates.SixRowsTwoColumns);
        fixture.SetText("chinese", "完成练习册第12页");
        fixture.SetText("math", "订正小卷");
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        var size = new Size(1500, 1000);
        Assert.Equal(1, PlannedPageCount(fixture, size));

        var result = await host.ExportImageAsync(size, 1.5);

        Assert.True(result.Succeeded, result.StatusText);
        Assert.Equal(1, result.PageCount);
        var file = Assert.Single(result.Files);
        Assert.NotNull(result.BatchDirectory);
        Assert.Equal(Path.Combine(result.BatchDirectory, "export-" + HomeworkDay.Format(fixture.Session.CurrentDate) + ".png"), file);
        Assert.False(File.Exists(fixture.Store.ExportPath(fixture.Session.CurrentDate)));
        var (width, height) = PngSize(file);
        Assert.Equal(2250, width);
        Assert.Equal(1500, height);
        Assert.StartsWith("已导出图片：", result.StatusText);
        Assert.False(host.IsOpen);
    }

    [AvaloniaFact]
    public async Task PublicExport_WorksWithoutAnyWindowOrScreen()
    {
        using var fixture = new BoardTestSession(LayoutTemplates.SixRowsTwoColumns);
        fixture.SetText("chinese", "短作业");
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        Assert.False(host.IsOpen);

        var result = await host.ExportImageAsync();

        Assert.True(result.Succeeded, result.StatusText);
        Assert.True(result.PageCount >= 1);
        Assert.Equal(result.PageCount, result.Files.Count);
        Assert.All(result.Files, file => Assert.True(File.Exists(file)));
        Assert.False(host.IsOpen);
    }

    [Fact]
    public void ExportResult_StatusText_CoversCancelledAndFailureStates()
    {
        var cancelled = new BoardExportResult(3, ["a"], [], true);
        Assert.False(cancelled.Succeeded);
        Assert.Contains("已取消", cancelled.StatusText);
        Assert.Contains("未发布", cancelled.StatusText);

        var failed = new BoardExportResult(3, ["a"], ["第 2 页：磁盘已满"], false);
        Assert.False(failed.Succeeded);
        Assert.Contains("导出失败", failed.StatusText);
        Assert.Contains("第 2 页：磁盘已满", failed.StatusText);

        var ok = new BoardExportResult(2, ["a", "b"], [], false);
        Assert.True(ok.Succeeded);
        Assert.Contains("2 张", ok.StatusText);
    }
}
