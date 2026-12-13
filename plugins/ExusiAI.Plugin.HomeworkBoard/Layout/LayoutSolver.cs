using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Layout;

/// <summary>一条待排版内容：科目标识与该科作业的纯文本。</summary>
public sealed record BoardItem(string SubjectId, string Text);

/// <summary>
/// 排版求解器：纯函数，不依赖 Avalonia，可直接单测。
/// 输入内容与可用尺寸，输出每行高度、字号与是否截断。
/// </summary>
public static class LayoutSolver
{
    /// <summary>四周安全边距占画布宽/高的比例。</summary>
    public const double SafetyMarginRatio = 0.0;

    /// <summary>页眉（班级 + 日期）占画布高度的比例。</summary>
    public const double HeaderRatio = 0.085;

    /// <summary>字号压缩下限；再小就不适合远距离阅读，转为截断。</summary>
    public const double MinFontRatio = 0.5;

    /// <summary>行/格之间的间距。</summary>
    public const double Gap = 0.0;

    /// <summary>单元格内文本四周留白。</summary>
    public const double CellPadding = 22.0;

    /// <summary>标准内容区宽高比（16:9），用于约束超宽屏。</summary>
    public const double StandardAspect = 16.0 / 9.0;

    /// <summary>超过标准比例多少倍就收紧内容宽度。</summary>
    public const double WideAspectTolerance = 1.12;

    /// <summary>
    /// 计算实际用于排版的内容宽度。超宽屏（21:9、32:9 或拼接屏）上如果按物理宽度铺满，
    /// 表格会被拉成又扁又长的一条，字也要跟着变小；这里按 16:9 收敛并居中。
    /// 16:9、16:10、4:3 等常见比例原样返回。
    /// </summary>
    public static double EffectiveWidth(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
        {
            return width;
        }

        var ratio = width / height;
        return ratio > StandardAspect * WideAspectTolerance ? height * StandardAspect : width;
    }

    /// <summary>基准字号缩放：同时看宽和高，避免超宽屏字号偏大、4:3 屏字号偏小。</summary>
    public static double FontScaleFor(double width, double height) =>
        Math.Min(width / 1920.0, height / 1080.0);

    /// <summary>文本测高委托：给定文本、字号与可用宽度，返回所需高度。</summary>
    public delegate double MeasureText(string text, double fontSize, double availableWidth);

    public static DisplayPlan Solve(
        IReadOnlyList<BoardItem> items,
        double width,
        double height,
        string template,
        double baseFontSize,
        bool showHeader,
        MeasureText measure)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(measure);

        template = LayoutTemplates.Normalize(template);
        var safeWidth = Math.Max(320, width);
        var safeHeight = Math.Max(240, height);
        baseFontSize = double.IsFinite(baseFontSize) && baseFontSize > 0 ? baseFontSize : 32;

        var marginX = safeWidth * SafetyMarginRatio;
        var marginY = safeHeight * SafetyMarginRatio;
        var headerHeight = showHeader ? safeHeight * HeaderRatio : 0;
        var contentTop = marginY + headerHeight;
        var contentHeight = Math.Max(80, safeHeight - contentTop - marginY);
        var contentWidth = Math.Max(160, safeWidth - 2 * marginX);

        var labelRatio = LayoutTemplates.LabelRatio(template);
        var columns = template == LayoutTemplates.TwoRowsThreeColumns ? 3 : 1;
        var cellWidth = columns == 1
            ? contentWidth
            : (contentWidth - Gap * (columns - 1)) / columns;
        var textWidth = Math.Max(80, cellWidth * (1 - labelRatio) - 2 * CellPadding);

        var count = Math.Min(items.Count, SubjectCatalog.VisibleCount);
        if (count == 0)
        {
            return new DisplayPlan(template, safeWidth, safeHeight, headerHeight, contentTop,
                contentHeight, labelRatio, Gap, baseFontSize, false, []);
        }

        var rowCount = (count + columns - 1) / columns;
        var required = new double[rowCount];
        var minRowHeight = baseFontSize * 1.6 + 2 * CellPadding;
        for (var index = 0; index < count; index++)
        {
            var row = index / columns;
            var text = items[index].Text ?? string.Empty;
            var measured = string.IsNullOrWhiteSpace(text)
                ? 0
                : measure(text, baseFontSize, textWidth) + 2 * CellPadding;
            required[row] = Math.Max(required[row], Math.Max(measured, minRowHeight));
        }

        var rawTotal = 0.0;
        for (var row = 0; row < rowCount; row++)
        {
            rawTotal += required[row];
        }

        var gaps = Gap * (rowCount - 1);
        var budget = Math.Max(40, contentHeight - gaps);
        var truncated = false;
        double scale;
        if (rawTotal <= budget)
        {
            scale = 1.0;
        }
        else
        {
            scale = budget / rawTotal;
            if (scale < MinFontRatio)
            {
                scale = MinFontRatio;
                truncated = true;
            }
        }

        var fontSize = Math.Max(10, baseFontSize * scale);
        var heights = new double[rowCount];
        var scaledTotal = 0.0;
        for (var row = 0; row < rowCount; row++)
        {
            heights[row] = required[row] * scale;
            scaledTotal += heights[row];
        }

        if (scaledTotal <= budget)
        {
            var extra = (budget - scaledTotal) / rowCount;
            for (var row = 0; row < rowCount; row++)
            {
                heights[row] += extra;
            }
        }
        else
        {
            // 已经压到字号下限仍然放不下：按比例压缩行高，由渲染层做单行截断。
            var shrink = budget / scaledTotal;
            for (var row = 0; row < rowCount; row++)
            {
                heights[row] *= shrink;
            }

            truncated = true;
        }

        var rows = new List<PlannedRow>(count);
        for (var index = 0; index < count; index++)
        {
            var row = index / columns;
            rows.Add(new PlannedRow(
                index,
                items[index].SubjectId,
                heights[row],
                fontSize,
                truncated));
        }

        return new DisplayPlan(template, safeWidth, safeHeight, headerHeight, contentTop,
            contentHeight, labelRatio, Gap, baseFontSize, truncated, rows);
    }
}
