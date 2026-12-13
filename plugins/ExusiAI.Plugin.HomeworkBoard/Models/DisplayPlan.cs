namespace ExusiAI.Plugin.HomeworkBoard.Models;

/// <summary>排版求解出的单行/单格安排。</summary>
public sealed record PlannedRow(
    int Index,
    string SubjectId,
    double Height,
    double FontSize,
    bool Truncated);

/// <summary>
/// 一次排版求解的完整结果。内容与窗口尺寸不变时不重新求解，
/// 展示窗口只在数据或尺寸变化时重建一次控件树。
/// </summary>
public sealed record DisplayPlan(
    string Template,
    double Width,
    double Height,
    double HeaderHeight,
    double ContentTop,
    double ContentHeight,
    double LabelRatio,
    double Gap,
    double BaseFontSize,
    bool Truncated,
    IReadOnlyList<PlannedRow> Rows);
