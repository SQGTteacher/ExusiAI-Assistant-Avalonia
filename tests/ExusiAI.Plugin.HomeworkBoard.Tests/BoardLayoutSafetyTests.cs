using Avalonia.Headless.XUnit;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class BoardLayoutSafetyTests
{
    private const double Width = 1500;
    private const double Height = 1000;
    private static readonly AvaloniaBoardTextMeasurer Measurer = new();
    private static double BaseFont => 78 * LayoutSolver.FontScaleFor(Width, Height);

    private sealed class CountingMeasurer : IBoardTextMeasurer
    {
        private readonly AvaloniaBoardTextMeasurer inner = new();
        public long MeasuredUnits { get; private set; }
        public BoardTextMetrics Measure(IReadOnlyList<RichRun> runs, double fontSize, double maxWidth)
        {
            MeasuredUnits += runs.Sum(run => (long)(run.Text?.Length ?? 0));
            return inner.Measure(runs, fontSize, maxWidth);
        }
        public BoardTextMetrics MeasurePlain(string text, double fontSize, double maxWidth)
        {
            MeasuredUnits += text.Length;
            return inner.MeasurePlain(text, fontSize, maxWidth);
        }
        public BoardTextMetrics MeasureLabel(string text, double fontSize, double maxWidth)
        {
            MeasuredUnits += text.Length;
            return inner.MeasureLabel(text, fontSize, maxWidth);
        }
    }

    private sealed class TallGraphemeMeasurer : IBoardTextMeasurer
    {
        public int ContentCalls { get; private set; }
        public BoardTextMetrics Measure(IReadOnlyList<RichRun> runs, double fontSize, double maxWidth)
        {
            ContentCalls++;
            var length = runs.Sum(run => run.Text?.Length ?? 0);
            return new BoardTextMetrics(maxWidth, 10_000, [new BoardTextLine(0, length, 10_000)]);
        }
        public BoardTextMetrics MeasurePlain(string text, double fontSize, double maxWidth) =>
            new(maxWidth, fontSize * 1.4, [new BoardTextLine(0, text.Length, fontSize * 1.4)]);
        public BoardTextMetrics MeasureLabel(string text, double fontSize, double maxWidth) =>
            new(maxWidth, fontSize * 1.4, [new BoardTextLine(0, text.Length, fontSize * 1.4)]);
    }

    [AvaloniaFact]
    public void SingleOversizedGrapheme_IsUnpresentable_NotForcedIntoAClippedPage()
    {
        var measurer = new TallGraphemeMeasurer();
        var plan = LayoutSolver.Solve(BoardTestFixtures.Six("超大字素"), Width, Height, LayoutTemplates.SixRowsTwoColumns,
            BaseFont, true, measurer);

        Assert.Equal(BoardLayoutStatus.Unpresentable, plan.Status);
        Assert.False(plan.IsComplete);
        Assert.True(plan.Truncated);
        Assert.Empty(plan.Pages);
        Assert.Equal(0, plan.PageCount);
        Assert.False(string.IsNullOrEmpty(plan.IncompleteReason));
        Assert.True(measurer.ContentCalls > 0);
    }

    [AvaloniaFact]
    public void RealSizeBelowOldClamp_IsNotSilentlyLaidOutAt320x240()
    {
        var items = BoardTestFixtures.Six("短作业", "短作业", "短作业", "短作业", "短作业", "短作业");
        var narrow = LayoutSolver.Solve(items, 250, 230, LayoutTemplates.SixRowsTwoColumns, 78, true, Measurer);
        Assert.Equal(BoardLayoutStatus.Unpresentable, narrow.Status);
        Assert.Equal(250, narrow.Width);
        Assert.Equal(230, narrow.Height);
        Assert.Empty(narrow.Pages);
        var invalid = LayoutSolver.Solve(items, double.NaN, 800, LayoutTemplates.SixRowsTwoColumns, 78, true, Measurer);
        Assert.Equal(BoardLayoutStatus.Unpresentable, invalid.Status);
        Assert.Empty(invalid.Pages);
    }

    [AvaloniaFact]
    public void PageLimit_MarksIncompleteOnlyWhenContentActuallyRemains()
    {
        var items = BoardTestFixtures.Six(new string('作', 800));
        var full = LayoutSolver.Solve(items, Width, Height, LayoutTemplates.SixRowsTwoColumns, BaseFont, true, Measurer);
        Assert.True(full.IsComplete && full.PageCount > 1);
        var exact = LayoutSolver.Solve(items, Width, Height, LayoutTemplates.SixRowsTwoColumns, BaseFont, true, Measurer,
            true, new LayoutLimits(MaxPages: full.PageCount));
        Assert.Equal(BoardLayoutStatus.Complete, exact.Status);
        Assert.Equal(full.PageCount, exact.PageCount);
        var shortLimit = LayoutSolver.Solve(items, Width, Height, LayoutTemplates.SixRowsTwoColumns, BaseFont, true, Measurer,
            true, new LayoutLimits(MaxPages: full.PageCount - 1));
        Assert.Equal(BoardLayoutStatus.LimitExceeded, shortLimit.Status);
        Assert.Empty(shortLimit.Pages);
        Assert.Contains("上限", shortLimit.IncompleteReason);
    }

    [AvaloniaFact]
    public void MeasurementBudget_IsChargedBeforeMeasuringAndFailsClosed()
    {
        var measurer = new CountingMeasurer();
        var text = new string('长', 200);
        var plan = LayoutSolver.Solve(BoardTestFixtures.Six(text), Width, Height, LayoutTemplates.SixRowsTwoColumns, BaseFont,
            true, measurer, true, new LayoutLimits(MaxMeasuredUnits: 20));

        Assert.Equal(BoardLayoutStatus.LimitExceeded, plan.Status);
        Assert.Empty(plan.Pages);
        Assert.True(measurer.MeasuredUnits <= 20, "已计量 " + measurer.MeasuredUnits);
        Assert.True(plan.Truncated);
    }

    [Fact]
    public void HorizontalGesture_PagesRegardlessOfSwipeDate_AndNeverFallsThroughAtPageEdges()
    {
        var date = new DateOnly(2026, 12, 20);
        Assert.Equal(BoardNavigationAction.NextPage, BoardNavigation.ResolveHorizontal(3, 0, 1, false, date));
        Assert.Equal(BoardNavigationAction.PreviousPage, BoardNavigation.ResolveHorizontal(3, 2, -1, false, date));
        Assert.Equal(BoardNavigationAction.None, BoardNavigation.ResolveHorizontal(3, 2, 1, true, date));
        Assert.Equal(BoardNavigationAction.None, BoardNavigation.ResolveHorizontal(3, 0, -1, true, date));
        Assert.Equal(BoardNavigationAction.None, BoardNavigation.ResolveHorizontal(1, 0, 1, false, date));
        Assert.Equal(BoardNavigationAction.NextDate, BoardNavigation.ResolveHorizontal(1, 0, 1, true, date));
        Assert.Equal(BoardNavigationAction.PreviousDate, BoardNavigation.ResolveHorizontal(1, 0, -1, true, date));
        Assert.Equal(BoardNavigationAction.None, BoardNavigation.ResolveHorizontal(1, 0, 1, true, DateOnly.MaxValue));
        Assert.Equal(BoardNavigationAction.None, BoardNavigation.ResolveHorizontal(1, 0, -1, true, DateOnly.MinValue));
    }

    [AvaloniaFact]
    public void SessionMoveDays_AtDateBoundaries_ReturnsFalseWithoutThrowing()
    {
        var root = Path.Combine(Path.GetTempPath(), "hb-date-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var store = new HomeworkStore(root);
        var settings = new BoardSettings { RememberLastDate = true, LastDate = "0001-01-01" };
        Assert.True(store.TrySaveSettings(settings, out var error), error);
        using var session = new HomeworkBoardSession(store, new SilentLogger());
        session.Load();
        try
        {
            Assert.Equal(DateOnly.MinValue, session.CurrentDate);
            Assert.False(session.MoveDays(-1));
            Assert.Equal(DateOnly.MinValue, session.CurrentDate);
            Assert.True(session.GoToDay(DateOnly.MaxValue));
            Assert.False(session.MoveDays(1));
            Assert.Equal(DateOnly.MaxValue, session.CurrentDate);
            Assert.True(session.MoveDays(-1));
            Assert.Equal(DateOnly.MaxValue.AddDays(-1), session.CurrentDate);
        }
        finally
        {
            session.Dispose();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class SilentLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
