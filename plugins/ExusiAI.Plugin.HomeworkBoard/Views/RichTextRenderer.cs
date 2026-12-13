using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>把富文本 run 列表渲染到 TextBlock；编辑页预览与全屏看板共用同一套渲染规则。</summary>
internal static class RichTextRenderer
{
    public static void Apply(TextBlock target, IReadOnlyList<RichRun> runs, double baseFontSize)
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

            if (!string.IsNullOrWhiteSpace(run.Color) && Color.TryParse(run.Color, out var color))
            {
                span.Foreground = new SolidColorBrush(color);
            }

            if (!string.IsNullOrWhiteSpace(run.Highlight) && Color.TryParse(run.Highlight, out var highlight))
            {
                span.Background = new SolidColorBrush(highlight);
            }

            if (run.Scale > 0 && Math.Abs(run.Scale - 1.0) > 0.001)
            {
                span.FontSize = baseFontSize * run.Scale;
            }

            inlines.Add(span);
        }
    }
}
