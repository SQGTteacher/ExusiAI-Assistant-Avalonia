using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Layout;

/// <summary>一行实际排版结果：Start/Length 是原文（各 run 拼起来）的 UTF-16 索引。</summary>
public readonly record struct BoardTextLine(int Start, int Length, double Height);

/// <summary>一次真实文本测量的结果：宽高与逐行起止，供分页只能按行边界切片。</summary>
public sealed record BoardTextMetrics(double Width, double Height, IReadOnlyList<BoardTextLine> Lines)
{
    public static BoardTextMetrics Empty { get; } = new(0, 0, []);
}

/// <summary>
/// 排版求解器依赖的文本测量接口。生产实现用 Avalonia 的 TextBlock/TextLayout，
/// 测试可以给确定性假实现，也可以用 headless 的真实实现。
/// </summary>
public interface IBoardTextMeasurer
{
    /// <summary>按与全屏看板相同的字体/富文本规则测量一个块。</summary>
    BoardTextMetrics Measure(IReadOnlyList<RichRun> runs, double fontSize, double maxWidth);

    /// <summary>测量纯文本（单行基准等）。</summary>
    BoardTextMetrics MeasurePlain(string text, double fontSize, double maxWidth);

    /// <summary>测量科目标签（与渲染一致的 SemiBold 字重）。</summary>
    BoardTextMetrics MeasureLabel(string text, double fontSize, double maxWidth);
}
