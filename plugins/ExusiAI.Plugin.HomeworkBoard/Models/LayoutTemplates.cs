namespace ExusiAI.Plugin.HomeworkBoard.Models;

/// <summary>两种展示模板的稳定标识。</summary>
public static class LayoutTemplates
{
    /// <summary>六行两列：外层 6 等分行，每行左窄科目名 + 右宽作业内容。</summary>
    public const string SixRowsTwoColumns = "six-rows-two-columns";

    /// <summary>二行三列：2x3 大分区，每个分区内部仍是左窄右宽。</summary>
    public const string TwoRowsThreeColumns = "two-rows-three-columns";

    public static IReadOnlyList<string> All { get; } = [SixRowsTwoColumns, TwoRowsThreeColumns];

    public static bool IsKnown(string? id) => id is SixRowsTwoColumns or TwoRowsThreeColumns;

    public static string Normalize(string? id) => IsKnown(id) ? id! : SixRowsTwoColumns;

    /// <summary>科目名列占该单元格宽度的比例。</summary>
    public static double LabelRatio(string template) =>
        template == TwoRowsThreeColumns ? 0.28 : 0.175;
}
