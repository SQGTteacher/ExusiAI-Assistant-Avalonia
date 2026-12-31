using System.Globalization;
using Avalonia;
using Avalonia.Media.Imaging;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>导出资源预算。位图字节按 BGRA 每像素 4 字节估算，校验解码也受同一峰值约束。</summary>
internal sealed record BoardExportLimits(
    int MaxPages = 200,
    int MaxDimension = 16384,
    long MaxPixelCount = 40_000_000,
    long MaxBitmapBytes = 192L * 1024 * 1024);

/// <summary>仅测试用故障点；默认全部为空，不改变生产导出路径。</summary>
internal sealed record BoardExportHooks(
    Func<int, CancellationToken, Task>? BeforePage = null,
    Func<int, CancellationToken, Task>? AfterYield = null,
    Action<int, string>? AfterSave = null,
    Action<string, string>? Publish = null);

/// <summary>
/// 一次导出的私有暂存目录。完整生成并逐页解码校验后，仅靠一次同卷目录重命名发布；
/// 任何异常/取消只清理本批次的暂存目录，已有批次既不被覆盖也不被删除。
/// </summary>
internal sealed class BoardExportBatch : IDisposable
{
    private readonly BoardExportHooks? hooks;
    private readonly string dateText;
    private bool published;

    private BoardExportBatch(string root, DateOnly date, BoardExportHooks? hooks)
    {
        this.hooks = hooks;
        dateText = HomeworkDay.Format(date);
        ParentDirectory = Path.Combine(root, "exports", dateText);
        Directory.CreateDirectory(ParentDirectory);
        var token = Guid.NewGuid().ToString("N");
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        FinalDirectory = Path.Combine(ParentDirectory, "batch-" + dateText + "-" + stamp + "-" + token[..8]);
        StageDirectory = Path.Combine(ParentDirectory, ".staging-" + token);
        Directory.CreateDirectory(StageDirectory);
    }

    public string ParentDirectory { get; }

    public string StageDirectory { get; }

    public string FinalDirectory { get; }

    public static BoardExportBatch Create(string dataRoot, DateOnly date, BoardExportHooks? hooks = null) =>
        new(dataRoot, date, hooks);

    public string PagePath(int pageIndex, int pageCount)
    {
        var basePath = Path.Combine(StageDirectory, "export-" + dateText + ".png");
        return HomeworkBoardWindowHost.ExportPagePath(basePath, pageIndex, pageCount);
    }

    public string FinalPagePath(int pageIndex, int pageCount)
    {
        var basePath = Path.Combine(FinalDirectory, "export-" + dateText + ".png");
        return HomeworkBoardWindowHost.ExportPagePath(basePath, pageIndex, pageCount);
    }

    public void VerifyPage(string path, int expectedWidth, int expectedHeight)
    {
        using var bitmap = new Bitmap(path);
        if (bitmap.PixelSize != new PixelSize(expectedWidth, expectedHeight))
        {
            throw new InvalidDataException("PNG 解码尺寸与请求不一致。");
        }
    }

    public IReadOnlyList<string> Publish(int pageCount)
    {
        var publish = hooks?.Publish ?? Directory.Move;
        publish(StageDirectory, FinalDirectory);
        if (!Directory.Exists(FinalDirectory) || Directory.Exists(StageDirectory))
        {
            throw new IOException("发布后未观察到完整批次目录。");
        }

        var files = new List<string>(pageCount);
        for (var i = 0; i < pageCount; i++)
        {
            files.Add(FinalPagePath(i, pageCount));
        }

        if (files.Any(path => !File.Exists(path)))
        {
            throw new IOException("发布后的批次缺少页面文件。");
        }

        published = true;
        return files;
    }

    public void Dispose()
    {
        if (published || !Directory.Exists(StageDirectory))
        {
            return;
        }

        try
        {
            Directory.Delete(StageDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
