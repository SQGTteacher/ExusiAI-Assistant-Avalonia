namespace ExusiAI.Plugin.HomeworkBoard.Models;

/// <summary>三种展示模板的稳定标识。</summary>
public static class LayoutTemplates
{
    /// <summary>六行两列：外层 6 等分行，每行左窄科目名 + 右宽作业内容。</summary>
    public const string SixRowsTwoColumns = "six-rows-two-columns";

    /// <summary>二行三列：2x3 大分区，每个分区内部仍是左窄右宽。</summary>
    public const string TwoRowsThreeColumns = "two-rows-three-columns";

    /// <summary>三行两列：3x2 大分区，每个分区内部仍是左窄右宽。</summary>
    public const string ThreeRowsTwoColumns = "three-rows-two-columns";

    public static IReadOnlyList<string> All { get; } =
        [SixRowsTwoColumns, TwoRowsThreeColumns, ThreeRowsTwoColumns];

    public static bool IsKnown(string? id) =>
        id is SixRowsTwoColumns or TwoRowsThreeColumns or ThreeRowsTwoColumns;

    public static string Normalize(string? id) => IsKnown(id) ? id! : SixRowsTwoColumns;

    /// <summary>该模板横向排几列：六行表格 1 列，二行三列 3 列，三行两列 2 列。</summary>
    public static int Columns(string template) => template switch
    {
        TwoRowsThreeColumns => 3,
        ThreeRowsTwoColumns => 2,
        _ => 1,
    };

    /// <summary>科目名列占该单元格宽度的比例。</summary>
    public static double LabelRatio(string template) => template switch
    {
        TwoRowsThreeColumns => 0.28,
        ThreeRowsTwoColumns => 0.24,
        _ => 0.175,
    };
}
