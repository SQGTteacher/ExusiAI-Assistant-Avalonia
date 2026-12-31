using System.Text;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Layout;

/// <summary>富文本 run 列表的纯文本视图与按 UTF-16 索引切片（只用于行/字素边界）。</summary>
public static class BoardTextSlicer
{
    public static string PlainText(IReadOnlyList<RichRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0)
        {
            return string.Empty;
        }

        if (runs.Count == 1)
        {
            return runs[0].Text ?? string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var run in runs)
        {
            builder.Append(run.Text);
        }

        return builder.ToString();
    }

    /// <summary>切出 [start, start+length) 的格式连续片段；样式原样保留，不改原 run。</summary>
    public static IReadOnlyList<RichRun> Slice(IReadOnlyList<RichRun> runs, int start, int length)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (start < 0 || length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(start));
        }

        if (length == 0)
        {
            return [];
        }

        var end = start + length;
        var slice = new List<RichRun>();
        var position = 0;
        foreach (var run in runs)
        {
            var text = run.Text ?? string.Empty;
            var runEnd = position + text.Length;
            var from = Math.Max(start, position);
            var to = Math.Min(end, runEnd);
            if (to > from)
            {
                slice.Add(new RichRun
                {
                    Text = text.Substring(from - position, to - from),
                    Bold = run.Bold,
                    Color = run.Color,
                    Highlight = run.Highlight,
                    Scale = run.Scale,
                });
            }

            position = runEnd;
            if (position >= end)
            {
                break;
            }
        }

        return slice;
    }
}
