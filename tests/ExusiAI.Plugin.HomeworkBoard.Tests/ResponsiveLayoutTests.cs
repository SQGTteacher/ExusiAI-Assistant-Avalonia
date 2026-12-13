using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>
/// 大屏比例自适应回归：准 4K 教学一体机、16:10 白板、21:9 超宽屏、4:3 老投影。
/// </summary>
public sealed class ResponsiveLayoutTests
{
    private static readonly string[] SubjectIds = ["chinese", "math", "english", "physics", "chemistry", "biology"];

    private static double RoughMeasure(string text, double fontSize, double availableWidth)
    {
        var perLine = Math.Max(1, (int)(availableWidth / (fontSize * 0.62)));
        var lines = Math.Max(1, (text.Length + perLine - 1) / perLine);
        return lines * fontSize * 1.55;
    }

    private static List<BoardItem> Items()
    {
        var list = new List<BoardItem>(SubjectIds.Length);
        foreach (var id in SubjectIds)
        {
            list.Add(new BoardItem(id, "完成后订正小卷"));
        }

        return list;
    }

    [Theory]
    [InlineData(1920, 1080, 1920)]
    [InlineData(3840, 2160, 3840)]
    [InlineData(2560, 1600, 2560)]
    [InlineData(1024, 768, 1024)]
    public void EffectiveWidth_KeepsStandardRatios(double width, double height, double expected)
    {
        Assert.Equal(expected, LayoutSolver.EffectiveWidth(width, height), 3);
    }

    [Theory]
    [InlineData(3440, 1440, 2560)]
    [InlineData(5120, 1440, 2560)]
    public void EffectiveWidth_ClampsUltraWide(double width, double height, double expected)
    {
        Assert.Equal(expected, LayoutSolver.EffectiveWidth(width, height), 3);
    }

    [Fact]
    public void EffectiveWidth_PassesThroughInvalidInput()
    {
        Assert.Equal(0, LayoutSolver.EffectiveWidth(0, 1080), 3);
        Assert.Equal(1920, LayoutSolver.EffectiveWidth(1920, 0), 3);
        Assert.True(double.IsNaN(LayoutSolver.EffectiveWidth(double.NaN, 1080)));
    }

    [Theory]
    [InlineData(1920, 1080, 1.0)]
    [InlineData(3840, 2160, 2.0)]
    [InlineData(2560, 1600, 1.3333)]
    [InlineData(1024, 768, 0.5333)]
    public void FontScaleFor_TracksSmallerDimension(double width, double height, double expected)
    {
        Assert.Equal(expected, LayoutSolver.FontScaleFor(width, height), 3);
    }

    [Fact]
    public void Solve_FourK_RendersSixReadableRows()
    {
        var plan = LayoutSolver.Solve(
            Items(), 3840, 2160, LayoutTemplates.SixRowsTwoColumns,
            34 * LayoutSolver.FontScaleFor(3840, 2160), true, RoughMeasure);

        Assert.Equal(6, plan.Rows.Count);
        Assert.All(plan.Rows, row => Assert.True(row.Height > 0 && row.FontSize >= 10));
        Assert.True(plan.Rows[0].FontSize > 60);
    }

    [Fact]
    public void Solve_UltraWide_ClampsToSixteenNine()
    {
        var width = LayoutSolver.EffectiveWidth(3440, 1440);
        var plan = LayoutSolver.Solve(
            Items(), width, 1440, LayoutTemplates.SixRowsTwoColumns,
            34 * LayoutSolver.FontScaleFor(3440, 1440), true, RoughMeasure);

        Assert.Equal(2560, plan.Width, 3);
        Assert.Equal(6, plan.Rows.Count);
    }

    [Fact]
    public void Solve_FourThree_KeepsRowsPositive()
    {
        var width = LayoutSolver.EffectiveWidth(1024, 768);
        var plan = LayoutSolver.Solve(
            Items(), width, 768, LayoutTemplates.SixRowsTwoColumns,
            34 * LayoutSolver.FontScaleFor(1024, 768), true, RoughMeasure);

        Assert.Equal(1024, plan.Width, 3);
        Assert.Equal(6, plan.Rows.Count);
    }
}
