using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>把富文本 run 列表渲染到 TextBlock；编辑页预览与全屏看板共用同一套渲染规则。</summary>
internal static class RichTextRenderer
{
    public static void Apply(TextBlock target, IReadOnlyList<RichRun> runs, double baseFontSize, bool whiteboard = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.FontSize = baseFontSize;
        if (target.Inlines is not { } inlines)
        {
            target.Text = string.Concat(runs.Select(run => run.Text));
            return;
        }

        inlines.Clear();
        foreach (var run in runs)
        {
            var span = new Run(run.Text ?? string.Empty);
            if (run.Bold)
            {
                span.FontWeight = FontWeight.Bold;
            }

            Color? color = null;
            if (!string.IsNullOrWhiteSpace(run.Color) && Color.TryParse(run.Color, out var parsedColor))
            {
                color = parsedColor;
            }

            Color? highlight = null;
            if (!string.IsNullOrWhiteSpace(run.Highlight) && Color.TryParse(run.Highlight, out var parsedHighlight))
            {
                highlight = parsedHighlight;
            }

            if (whiteboard)
            {
                // 编辑页是暗底，色板按暗底挑的；白底看板只改显示色，不改已保存的数据。
                if (highlight is { } background)
                {
                    highlight = BoardInkContrast.FitHighlight(background);
                }

                if (color is { } foreground)
                {
                    color = BoardInkContrast.FitForeground(foreground, highlight ?? Colors.White);
                }
            }

            if (color is { } foregroundColor)
            {
                span.Foreground = new SolidColorBrush(foregroundColor);
            }

            if (highlight is { } highlightColor)
            {
                span.Background = new SolidColorBrush(highlightColor);
            }

            if (run.Scale > 0 && Math.Abs(run.Scale - 1.0) > 0.001)
            {
                span.FontSize = baseFontSize * run.Scale;
            }

            inlines.Add(span);
        }
    }
}
