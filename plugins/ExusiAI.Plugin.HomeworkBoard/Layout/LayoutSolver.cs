using System.Globalization;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Layout;

/// <summary>一条待排版内容：稳定的科目标识、显示名与富文本 runs。</summary>
public sealed record BoardItem(string SubjectId, string Label, IReadOnlyList<RichRun> Runs)
{
    public string Text => BoardTextSlicer.PlainText(Runs);
}

/// <summary>
/// 排版求解器：按真实 TextLayout 测量做候选字号搜索；在最小字号仍放不下时按真实行边界分页。
/// 纯函数、不依赖 Avalonia 控件，测量由 <see cref="IBoardTextMeasurer"/> 注入。
/// </summary>
public static class LayoutSolver
{
    /// <summary>四周安全边距占画布宽/高的比例。</summary>
    public const double SafetyMarginRatio = 0.0;

    /// <summary>页眉（班级 + 日期）占画布高度的比例。</summary>
    public const double HeaderRatio = 0.085;

    /// <summary>页眉的最小高度，解算与渲染必须共用。</summary>
    public const double HeaderMinHeight = 56.0;

    /// <summary>底部安全区固定高度：退出按钮与页码都只放在这里，绝不盖正文。</summary>
    public const double FooterHeight = 80.0;

    /// <summary>允许自动缩小的最小正文字号（DIP）。比它更小就不适合投影阅读，改为分页。</summary>
    public const double MinFontSize = 24.0;

    /// <summary>旧版纵向间距，保留为 0；横向列间距使用 <see cref="ColumnGap"/>。</summary>
    public const double Gap = 0.0;

    /// <summary>多列模板的列间距（DIP）：解算与渲染的唯一来源。</summary>
    public const double ColumnGap = 16.0;

    /// <summary>单元格内文本四周留白。</summary>
    public const double CellPadding = 22.0;

    /// <summary>单元格底边框线宽。</summary>
    public const double TableLine = 0.8;

    /// <summary>科目名标签：字体相对正文字号的倍率。</summary>
    public const double LabelScale = 1.12;

    /// <summary>科目名标签的最小字号；等于 24 时 12 字名仍可能折行，行高会计入。</summary>
    public const double LabelMinFontSize = 24.0;

    public const double LabelPaddingX = 8.0;
    public const double LabelPaddingY = 4.0;

    /// <summary>六行两列：标签列宽的最小/最大占比（按实测最长科目名取，余量夹在区间内）。</summary>
    public const double SixRowsLabelMinRatio = 0.10;
    public const double SixRowsLabelMaxRatio = 0.15;

    /// <summary>三行两列：标签列宽超过该占比即改为顶部科目条。</summary>
    public const double ThreeRowsLabelMaxRatio = 0.24;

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

    /// <summary>求解一页或多页。showHeader 为假时页眉不占位；底部安全区始终保留。</summary>
    public static DisplayPlan Solve(
        IReadOnlyList<BoardItem> items,
        double width,
        double height,
        string template,
        double baseFontSize,
        bool showHeader,
        IBoardTextMeasurer measurer,
        bool reserveFooter = true)
        => Solve(items, width, height, template, baseFontSize, showHeader, measurer, reserveFooter, new LayoutLimits());

    /// <summary>带显式预算的求解入口；预算耗尽只返回 LimitExceeded，不发布部分结果。</summary>
    public static DisplayPlan Solve(
        IReadOnlyList<BoardItem> items,
        double width,
        double height,
        string template,
        double baseFontSize,
        bool showHeader,
        IBoardTextMeasurer measurer,
        bool reserveFooter,
        LayoutLimits limits)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(measurer);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();

        template = LayoutTemplates.Normalize(template);
        baseFontSize = double.IsFinite(baseFontSize) && baseFontSize > 0 ? baseFontSize : 32;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
        {
            return Incomplete(template, 0, 0, 0, 0, 1, 0, 0, baseFontSize, BoardLayoutStatus.Unpresentable,
                "显示区域尺寸无效，无法完整显示看板。");
        }

        var marginX = width * SafetyMarginRatio;
        var marginY = height * SafetyMarginRatio;
        var headerHeight = showHeader ? Math.Max(HeaderMinHeight, height * HeaderRatio) : 0.0;
        var footerHeight = reserveFooter ? FooterHeight : 0.0;
        var contentTop = marginY + headerHeight;
        var contentHeight = height - contentTop - marginY - footerHeight;
        var contentWidth = width - 2 * marginX;
        var columns = LayoutTemplates.Columns(template);
        var rowCount = (Math.Min(items.Count, SubjectCatalog.VisibleCount) + columns - 1) / columns;
        var cellWidth = (contentWidth - (columns > 1 ? ColumnGap * (columns - 1) : 0)) / columns;
        if (contentHeight <= 0 || contentWidth <= 0 || cellWidth <= 2 * CellPadding)
        {
            return Incomplete(template, width, height, headerHeight, footerHeight, contentTop, Math.Max(0, contentHeight),
                0, baseFontSize, BoardLayoutStatus.Unpresentable, "显示区域不足以容纳正文与页眉页脚，请增大窗口或字号后再试。");
        }

        var count = Math.Min(items.Count, SubjectCatalog.VisibleCount);
        if (count == 0)
        {
            return new DisplayPlan(template, width, height, headerHeight, footerHeight, contentTop,
                contentHeight, 0, Gap, baseFontSize, false, []);
        }

        var limited = new List<BoardItem>(count);
        for (var i = 0; i < count; i++)
        {
            limited.Add(items[i]);
        }

        var geometry = new Geometry(columns, rowCount, cellWidth, contentWidth, contentHeight);
        var budget = new MeasureBudget(limits.MaxMeasuredUnits);

        try
        {
            Attempt? chosen = null;
            var chosenFont = baseFontSize;
            var baseAttempt = BuildAttempt(geometry, limited, baseFontSize, measurer, budget);
            if (baseAttempt.Fits)
            {
                chosen = baseAttempt;
            }
            else
            {
                var low = (int)Math.Ceiling(Math.Min(MinFontSize, baseFontSize));
                var high = (int)Math.Floor(baseFontSize);
                if (high >= low)
                {
                    int best = -1;
                    while (low <= high)
                    {
                        var mid = low + (high - low) / 2;
                        var attempt = mid == (int)baseFontSize ? baseAttempt : BuildAttempt(geometry, limited, mid, measurer, budget);
                        if (attempt.Fits)
                        {
                            best = mid;
                            low = mid + 1;
                        }
                        else
                        {
                            high = mid - 1;
                        }
                    }

                    if (best >= 0)
                    {
                        chosen = best == (int)baseFontSize ? baseAttempt : BuildAttempt(geometry, limited, best, measurer, budget);
                        chosenFont = best;
                    }
                }
            }

            if (chosen is not null)
            {
                var page = BuildSinglePage(geometry, limited, chosen, contentHeight);
                return new DisplayPlan(template, width, height, headerHeight, footerHeight, contentTop,
                    contentHeight, chosen.LabelRatio(contentWidth), Gap, baseFontSize, false, [page]);
            }

            var pageFont = Math.Min(baseFontSize, MinFontSize);
            var paginatedAttempt = BuildAttempt(geometry, limited, pageFont, measurer, budget);
            var pagination = Paginate(geometry, limited, pageFont, measurer, contentHeight, paginatedAttempt, limits, budget);
            if (pagination.Status != BoardLayoutStatus.Complete)
            {
                return Incomplete(template, width, height, headerHeight, footerHeight, contentTop, contentHeight,
                    paginatedAttempt.LabelRatio(contentWidth), baseFontSize, pagination.Status, pagination.Reason ?? "看板未能完整排版。");
            }

            return new DisplayPlan(template, width, height, headerHeight, footerHeight, contentTop,
                contentHeight, paginatedAttempt.LabelRatio(contentWidth), Gap, baseFontSize, false, pagination.Pages);
        }
        catch (MeasurementBudgetExceededException)
        {
            return Incomplete(template, width, height, headerHeight, footerHeight, contentTop, contentHeight, 0,
                baseFontSize, BoardLayoutStatus.LimitExceeded, "内容过长，已达到排版测量预算上限；未生成不完整的看板。");
        }
    }

    private static DisplayPlan Incomplete(string template, double width, double height, double headerHeight,
        double footerHeight, double contentTop, double contentHeight, double labelRatio, double baseFontSize,
        BoardLayoutStatus status, string reason) =>
        new(template, width, height, headerHeight, footerHeight, contentTop, contentHeight, labelRatio, Gap,
            baseFontSize, true, [])
        {
            Status = status,
            IncompleteReason = reason,
        };

    private sealed record Geometry(int Columns, int RowCount, double CellWidth, double ContentWidth, double ContentHeight);

    private sealed class Attempt
    {
        public required double FontSize { get; init; }
        public required bool TopLabels { get; init; }
        public required double LabelWidth { get; init; }
        public required double TextWidth { get; init; }
        public required double[] LabelFontSizes { get; init; }
        public required double[] LabelHeights { get; init; }
        public required double[] Required { get; init; }
        public required double[] RowRequired { get; init; }
        public required double TotalRequired { get; init; }
        public bool Fits => TotalRequired <= _contentHeight + 0.001;
        private double _contentHeight;

        public void SetBudget(double contentHeight) => _contentHeight = contentHeight;

        public double LabelRatio(double contentWidth) =>
            TopLabels || contentWidth <= 0 ? 0 : LabelWidth / contentWidth;
    }

    private static Attempt BuildAttempt(Geometry g, IReadOnlyList<BoardItem> items, double fontSize,
        IBoardTextMeasurer measurer, MeasureBudget budget)
    {
        var count = items.Count;
        var labelFonts = new double[count];
        for (var i = 0; i < count; i++)
        {
            labelFonts[i] = LabelFontFor(fontSize, items[i].Label);
        }

        var topLabels = g.Columns == 3;
        double labelWidth = 0;
        if (!topLabels)
        {
            var raw = 0.0;
            for (var i = 0; i < count; i++)
            {
                var label = items[i].Label ?? string.Empty;
                budget.Charge(label.Length);
                var measured = measurer.MeasureLabel(label, labelFonts[i], 1_000_000).Width;
                raw = Math.Max(raw, measured + 2 * LabelPaddingX);
            }

            if (g.Columns == 1)
            {
                labelWidth = Math.Clamp(raw, g.CellWidth * SixRowsLabelMinRatio, g.CellWidth * SixRowsLabelMaxRatio);
            }
            else if (raw <= g.CellWidth * ThreeRowsLabelMaxRatio)
            {
                labelWidth = raw;
            }
            else
            {
                topLabels = true;
            }
        }

        if (topLabels)
        {
            labelWidth = g.CellWidth;
        }

        var textWidth = topLabels
            ? g.CellWidth - 2 * CellPadding
            : g.CellWidth - labelWidth - 2 * CellPadding;
        textWidth = Math.Max(24, textWidth);

        budget.Charge(1);
        var singleLineHeight = measurer.MeasurePlain("国", fontSize, textWidth).Height;
        if (!(singleLineHeight > 0))
        {
            singleLineHeight = fontSize * 1.4;
        }

        var labelHeights = new double[count];
        for (var i = 0; i < count; i++)
        {
            var labelMaxWidth = Math.Max(1, (topLabels ? g.CellWidth : labelWidth) - 2 * LabelPaddingX);
            var label = items[i].Label ?? string.Empty;
            budget.Charge(label.Length);
            labelHeights[i] = measurer.MeasureLabel(label, labelFonts[i], labelMaxWidth).Height
                + 2 * LabelPaddingY;
        }

        var required = new double[count];
        var rowRequired = new double[g.RowCount];
        for (var i = 0; i < count; i++)
        {
            var textHeight = 0.0;
            if (items[i].Text.Length > 0)
            {
                budget.Charge(TextUnits(items[i].Runs));
                textHeight = measurer.Measure(items[i].Runs, fontSize, textWidth).Height;
            }

            textHeight = Math.Max(textHeight, singleLineHeight);
            var needed = textHeight + 2 * CellPadding + TableLine;
            needed = topLabels
                ? needed + labelHeights[i]
                : Math.Max(needed, labelHeights[i] + TableLine);
            required[i] = needed;
            var row = i / g.Columns;
            rowRequired[row] = Math.Max(rowRequired[row], needed);
        }

        var total = 0.0;
        for (var row = 0; row < g.RowCount; row++)
        {
            total += rowRequired[row];
        }

        var attempt = new Attempt
        {
            FontSize = fontSize,
            TopLabels = topLabels,
            LabelWidth = labelWidth,
            TextWidth = textWidth,
            LabelFontSizes = labelFonts,
            LabelHeights = labelHeights,
            Required = required,
            RowRequired = rowRequired,
            TotalRequired = total,
        };
        attempt.SetBudget(g.ContentHeight);
        return attempt;
    }

    /// <summary>按旧规则（1.12 倍、长名 4/len）给出标签首选字号；渲染续标签时还要再按宽度收。</summary>
    public static double LabelFontFor(double fontSize, string? label)
    {
        var value = Math.Max(LabelMinFontSize, fontSize * LabelScale);
        var length = label?.Length ?? 0;
        if (length > 4)
        {
            value = Math.Max(LabelMinFontSize, value * Math.Min(1, 4.0 / length));
        }

        return value;
    }

    private static DisplayPage BuildSinglePage(Geometry g, IReadOnlyList<BoardItem> items, Attempt attempt, double contentHeight)
    {
        var count = items.Count;
        var columns = g.Columns;
        var rows = g.RowCount;
        var sum = attempt.TotalRequired;
        var extra = Math.Max(0, contentHeight - sum);
        var heights = new double[rows];
        for (var row = 0; row < rows; row++)
        {
            heights[row] = attempt.RowRequired[row];
            if (sum > 0)
            {
                heights[row] += extra * attempt.RowRequired[row] / sum;
            }
        }

        var displayRows = new List<DisplayRow>(rows);
        for (var row = 0; row < rows; row++)
        {
            var cells = new List<PlannedCell>();
            for (var index = row * columns; index < Math.Min(count, (row + 1) * columns); index++)
            {
                var item = items[index];
                cells.Add(CreateCell(attempt, index, item, item.Runs, 0, item.Text.Length, false));
            }

            displayRows.Add(new DisplayRow(heights[row], cells));
        }

        return new DisplayPage(0, displayRows);
    }

    private static PlannedCell CreateCell(Attempt attempt, int index, BoardItem item, IReadOnlyList<RichRun> runs,
        int sourceStart, int sourceLength, bool continuation)
    {
        return new PlannedCell(
            index,
            item.SubjectId,
            item.Label ?? string.Empty,
            runs,
            sourceStart,
            sourceLength,
            continuation,
            attempt.TopLabels,
            attempt.LabelFontSizes[index],
            attempt.LabelWidth,
            attempt.LabelHeights[index],
            attempt.FontSize);
    }

    private sealed record PaginationResult(
        IReadOnlyList<DisplayPage> Pages,
        BoardLayoutStatus Status,
        string? Reason);

    private static PaginationResult Paginate(
        Geometry g, IReadOnlyList<BoardItem> items, double fontSize, IBoardTextMeasurer measurer, double contentHeight,
        Attempt attempt, LayoutLimits limits, MeasureBudget budget)
    {
        var count = items.Count;
        var columns = g.Columns;
        var remaining = new IReadOnlyList<RichRun>[count];
        var lengths = new int[count];
        var starts = new int[count];
        for (var i = 0; i < count; i++)
        {
            remaining[i] = items[i].Runs;
            lengths[i] = items[i].Text.Length;
        }

        var pages = new List<DisplayPage>();
        while (true)
        {
            var active = new List<int>();
            if (pages.Count == 0)
            {
                for (var i = 0; i < count; i++)
                {
                    active.Add(i);
                }
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    if (lengths[i] > 0)
                    {
                        active.Add(i);
                    }
                }
            }

            if (active.Count == 0)
            {
                break;
            }

            var activeRows = active.Select(index => index / columns).Distinct().OrderBy(row => row).ToList();
            var rowBase = contentHeight / activeRows.Count;
            var rowHeights = activeRows.ToDictionary(row => row, _ => rowBase);
            rowHeights[activeRows[^1]] += contentHeight - rowBase * activeRows.Count;

            var cellsByRow = new Dictionary<int, List<PlannedCell>>();
            var progress = false;
            foreach (var index in active)
            {
                var runs = remaining[index];
                var length = lengths[index];
                var take = 0;
                if (length > 0)
                {
                    var rowHeight = rowHeights[index / columns];
                    var available = rowHeight - 2 * CellPadding - TableLine;
                    if (attempt.TopLabels)
                    {
                        available -= attempt.LabelHeights[index];
                    }

                    budget.Charge(TextUnits(runs));
                    var metrics = measurer.Measure(runs, fontSize, attempt.TextWidth);
                    take = TakeFitting(metrics, length, available);
                    if (take <= 0)
                    {
                        return new PaginationResult([], BoardLayoutStatus.Unpresentable,
                            "最小字号下仍有字符高于该页可用正文高度，无法完整显示；请增大显示区域或减小字号。");
                    }
                }

                var fragment = length == 0
                    ? []
                    : BoardTextSlicer.Slice(runs, 0, take);
                var cell = CreateCell(attempt, index, items[index], fragment, starts[index], take, starts[index] > 0);
                if (!cellsByRow.TryGetValue(index / columns, out var cells))
                {
                    cells = [];
                    cellsByRow[index / columns] = cells;
                }

                cells.Add(cell);

                if (take > 0)
                {
                    starts[index] += take;
                    remaining[index] = BoardTextSlicer.Slice(runs, take, length - take);
                    lengths[index] = length - take;
                    progress = true;
                }
            }

            var displayRows = new List<DisplayRow>(activeRows.Count);
            foreach (var row in activeRows)
            {
                displayRows.Add(new DisplayRow(rowHeights[row], cellsByRow[row]));
            }

            pages.Add(new DisplayPage(pages.Count, displayRows));
            var hasRemaining = false;
            for (var i = 0; i < count; i++)
            {
                if (lengths[i] > 0)
                {
                    hasRemaining = true;
                    break;
                }
            }

            if (!hasRemaining)
            {
                break;
            }

            if (!progress)
            {
                return new PaginationResult([], BoardLayoutStatus.Unpresentable, "分页没有取得进展，已停止以避免输出不完整看板。");
            }

            if (pages.Count >= limits.MaxPages)
            {
                return new PaginationResult([], BoardLayoutStatus.LimitExceeded,
                    "内容超过 " + limits.MaxPages.ToString(CultureInfo.InvariantCulture) + " 页排版上限；未生成不完整的看板。");
            }
        }

        return new PaginationResult(pages, BoardLayoutStatus.Complete, null);
    }

    private static long TextUnits(IReadOnlyList<RichRun> runs)
    {
        long total = 0;
        for (var i = 0; i < runs.Count; i++)
        {
            total += runs[i].Text?.Length ?? 0;
        }

        return total;
    }

    private sealed class MeasureBudget(long total)
    {
        private long remaining = total;

        public void Charge(long units)
        {
            if (units < 0 || units > remaining)
            {
                throw new MeasurementBudgetExceededException();
            }

            remaining -= units;
        }
    }

    private sealed class MeasurementBudgetExceededException : Exception
    {
    }

    private static int TakeFitting(BoardTextMetrics metrics, int totalLength, double availableHeight)
    {
        if (totalLength <= 0)
        {
            return 0;
        }

        if (metrics.Height <= availableHeight + 0.001)
        {
            return totalLength;
        }

        var used = 0.0;
        var lineCount = 0;
        foreach (var line in metrics.Lines)
        {
            if (used + line.Height > availableHeight + 0.001)
            {
                break;
            }

            used += line.Height;
            lineCount++;
        }

        if (lineCount <= 0)
        {
            return 0;
        }

        if (lineCount >= metrics.Lines.Count)
        {
            return totalLength;
        }

        var next = metrics.Lines[lineCount].Start;
        if (next <= 0)
        {
            var last = metrics.Lines[lineCount - 1];
            next = last.Start + last.Length;
        }

        return Math.Min(totalLength, next);
    }
}
