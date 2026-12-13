using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class LayoutSolverTests
{
    private const double Width = 1920;
    private const double Height = 1080;
    private static readonly string[] SubjectIds = ["chinese", "math", "english", "physics", "chemistry", "biology"];

    /// <summary>确定性的近似测高：每行可容纳字数 = 可用宽度 / (字号 * 0.62)。</summary>
    private static double RoughMeasure(string text, double fontSize, double availableWidth)
    {
        var perLine = Math.Max(1, (int)(availableWidth / (fontSize * 0.62)));
        var lines = Math.Max(1, (text.Length + perLine - 1) / perLine);
        return lines * fontSize * 1.55;
    }

    private static List<BoardItem> Items(params string[] texts)
    {
        var list = new List<BoardItem>(texts.Length);
        for (var i = 0; i < texts.Length; i++)
        {
            list.Add(new BoardItem(SubjectIds[i], texts[i]));
        }

        return list;
    }

    private static DisplayPlan Solve(IReadOnlyList<BoardItem> items, string template, double baseFont = 48) =>
        LayoutSolver.Solve(items, Width, Height, template, baseFont, true, RoughMeasure);

    [Fact]
    public void SixRowsTwoColumns_UsesAllSixRows()
    {
        var plan = Solve(Items("短", "短", "短", "短", "短", "短"), LayoutTemplates.SixRowsTwoColumns);

        Assert.Equal(6, plan.Rows.Count);
        Assert.False(plan.Truncated);
        Assert.Equal(LayoutTemplates.SixRowsTwoColumns, plan.Template);
        Assert.True(plan.HeaderHeight > 0);
    }

    [Fact]
    public void TwoRowsThreeColumns_KeepsSixCells()
    {
        var plan = Solve(Items("短", "短", "短", "短", "短", "短"), LayoutTemplates.TwoRowsThreeColumns);

        Assert.Equal(6, plan.Rows.Count);
        Assert.Equal(LayoutTemplates.TwoRowsThreeColumns, plan.Template);
        Assert.True(plan.LabelRatio > 0.22);
    }

    [Fact]
    public void RowsFillContentAreaWithoutOverflow()
    {
        var plan = Solve(Items("短", "中等长度的作业内容需要换行一次", "短", "短", "短", "短"), LayoutTemplates.SixRowsTwoColumns);
        var total = plan.Rows.Sum(row => row.Height) + LayoutSolver.Gap * (plan.Rows.Count - 1);

        Assert.InRange(total, plan.ContentHeight - 1, plan.ContentHeight + 1);
    }

    [Fact]
    public void LongerTextGetsTallerRow()
    {
        var longText = new string('作', 200);
        var plan = Solve(Items("短", longText, "短", "短", "短", "短"), LayoutTemplates.SixRowsTwoColumns);

        Assert.True(plan.Rows[1].Height > plan.Rows[0].Height);
    }

    [Fact]
    public void OverlongTextTriggersTruncation()
    {
        var longText = new string('作', 4000);
        var plan = Solve(Items(longText, longText, longText, longText, longText, longText),
            LayoutTemplates.SixRowsTwoColumns);

        Assert.True(plan.Truncated);
        Assert.Equal(LayoutSolver.MinFontRatio, plan.Rows[0].FontSize / 48, 3);
    }

    [Fact]
    public void EmptyItemsProduceEmptyPlan()
    {
        var plan = Solve([], LayoutTemplates.SixRowsTwoColumns);

        Assert.Empty(plan.Rows);
        Assert.False(plan.Truncated);
    }

    [Fact]
    public void MoreThanSixItemsAreClamped()
    {
        var items = Enumerable.Range(0, 9).Select(i => new BoardItem("chinese", "第" + i)).ToList();
        var plan = Solve(items, LayoutTemplates.SixRowsTwoColumns);

        Assert.Equal(SubjectCatalog.VisibleCount, plan.Rows.Count);
    }

    [Fact]
    public void HeaderCanBeHidden()
    {
        var plan = LayoutSolver.Solve(Items("短", "短", "短", "短", "短", "短"), Width, Height,
            LayoutTemplates.SixRowsTwoColumns, 48, false, RoughMeasure);

        Assert.Equal(0, plan.HeaderHeight);
        Assert.True(plan.ContentTop < LayoutSolver.Solve(Items("短", "短", "短", "短", "短", "短"), Width, Height,
            LayoutTemplates.SixRowsTwoColumns, 48, true, RoughMeasure).ContentTop);
    }
}
