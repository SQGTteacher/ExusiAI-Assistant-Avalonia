using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>
/// 生产测量实现：用与看板完全相同的 TextBlock 富文本规则排版，再读 TextLayout.TextLines。
/// 必须 UI 线程调用；只用于排版求解/分页，不参与绘制。
/// </summary>
internal sealed class AvaloniaBoardTextMeasurer : IBoardTextMeasurer
{
    /// <summary>正文测量的调用次数；测试用它确认切页复用了已求解的 DisplayPlan。</summary>
    internal int ContentMeasureCalls { get; private set; }

    public BoardTextMetrics Measure(IReadOnlyList<RichRun> runs, double fontSize, double maxWidth)
    {
        ContentMeasureCalls++;
        if (runs.Count == 0 || runs.All(run => string.IsNullOrEmpty(run.Text)))
        {
            return BoardTextMetrics.Empty;
        }

        var block = new TextBlock
        {
            FontFamily = BoardTypography.FontFamily,
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None,
        };
        RichTextRenderer.Apply(block, runs, fontSize);
        return MeasureBlock(block, maxWidth);
    }

    public BoardTextMetrics MeasurePlain(string text, double fontSize, double maxWidth)
    {
        if (string.IsNullOrEmpty(text))
        {
            return BoardTextMetrics.Empty;
        }

        var block = new TextBlock
        {
            FontFamily = BoardTypography.FontFamily,
            FontSize = fontSize,
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None,
        };
        return MeasureBlock(block, maxWidth);
    }

    public BoardTextMetrics MeasureLabel(string text, double fontSize, double maxWidth)
    {
        if (string.IsNullOrEmpty(text))
        {
            return BoardTextMetrics.Empty;
        }

        var block = new TextBlock
        {
            FontFamily = BoardTypography.FontFamily,
            FontSize = fontSize,
            FontWeight = FontWeight.SemiBold,
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None,
        };
        return MeasureBlock(block, maxWidth);
    }

    private static BoardTextMetrics MeasureBlock(TextBlock block, double maxWidth)
    {
        var width = Math.Max(1, maxWidth);
        block.Measure(new Size(width, double.PositiveInfinity));
        var layout = block.TextLayout;
        if (layout is null)
        {
            return new BoardTextMetrics(block.DesiredSize.Width, block.DesiredSize.Height, []);
        }

        var lines = new List<BoardTextLine>(layout.TextLines.Count);
        foreach (var line in layout.TextLines)
        {
            lines.Add(new BoardTextLine(line.FirstTextSourceIndex, line.Length, line.Height));
        }

        return new BoardTextMetrics(layout.Width, layout.Height, lines);
    }
}
