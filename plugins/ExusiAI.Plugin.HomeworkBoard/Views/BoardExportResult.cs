namespace ExusiAI.Plugin.HomeworkBoard.Views;

internal enum BoardExportOutcome
{
    Completed,
    Cancelled,
    Busy,
    LayoutIncomplete,
    Failed,
}

/// <summary>一次多页导出的结果：成功文件、逐页错误、是否被取消。UI 必须把张数/失败/取消显示出来。</summary>
internal sealed record BoardExportResult(
    int PageCount,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Errors,
    bool Cancelled)
{
    public BoardExportOutcome Outcome { get; init; } = BoardExportOutcome.Completed;

    /// <summary>已发布的唯一批次目录；取消或失败时没有成品，绝不指向暂存目录。</summary>
    public string? BatchDirectory { get; init; }

    public bool Succeeded => !Cancelled && Outcome == BoardExportOutcome.Completed
        && Errors.Count == 0 && Files.Count == PageCount;

    public string StatusText
    {
        get
        {
            if (Cancelled)
            {
                return "已取消导出：未发布任何文件，临时页已清理。";
            }

            if (Outcome == BoardExportOutcome.Busy)
            {
                return "导出未开始：" + string.Join("；", Errors);
            }

            if (Outcome == BoardExportOutcome.LayoutIncomplete)
            {
                return "未导出：看板未能完整排版（" + string.Join("；", Errors) + "）。";
            }

            if (Errors.Count > 0)
            {
                return "导出失败：" + string.Join("；", Errors) + "；未发布新批次，已有导出保持不变。";
            }

            if (PageCount > 1)
            {
                return "已导出 " + Files.Count + " 张图片（共 " + PageCount + " 页）到：" + BatchDirectory;
            }

            return Files.Count == 0 ? "没有可导出的页面。" : "已导出图片：" + Files[0];
        }
    }
}
