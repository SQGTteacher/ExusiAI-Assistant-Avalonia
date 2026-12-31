using ExusiAI.Plugin.HomeworkBoard.Layout;

namespace ExusiAI.Plugin.HomeworkBoard.Models;

/// <summary>一个单元格的最终排版结果。Runs 只包含本页的连续片段，不改已保存的源数据。</summary>
public sealed record PlannedCell(
    int SubjectIndex,
    string SubjectId,
    string Label,
    IReadOnlyList<RichRun> Runs,
    int SourceStart,
    int SourceLength,
    bool IsContinuation,
    bool LabelOnTop,
    double LabelFontSize,
    double LabelWidth,
    double LabelHeight,
    double FontSize)
{
    /// <summary>本页片段纯文本；全局守恒检查把所有页的它拼起来即可，续标/页码不在此处。</summary>
    public string Text => string.Concat(Runs.Select(run => run.Text));
}

/// <summary>屏幕上的一个表格行：同一行所有格共享 Height。</summary>
public sealed record DisplayRow(double Height, IReadOnlyList<PlannedCell> Cells);

/// <summary>一页：行已压缩为只含本页仍有内容的行，Cell.SubjectIndex 保留原科目槽位。</summary>
public sealed record DisplayPage(int Index, IReadOnlyList<DisplayRow> Rows);

/// <summary>一次求解的完整结果；Pages 为空表示没有可展示的科目。</summary>
public sealed record DisplayPlan(
    string Template,
    double Width,
    double Height,
    double HeaderHeight,
    double FooterHeight,
    double ContentTop,
    double ContentHeight,
    double LabelRatio,
    double Gap,
    double BaseFontSize,
    bool Truncated,
    IReadOnlyList<DisplayPage> Pages)
{
    public int PageCount => Pages.Count;

    public BoardLayoutStatus Status { get; init; } = BoardLayoutStatus.Complete;

    public string? IncompleteReason { get; init; }

    public bool IsComplete => Status == BoardLayoutStatus.Complete;
}
