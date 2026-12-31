using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>
/// 大屏比例自适应回归：准 4K 教学一体机、16:10 白板、21:9 超宽屏、4:3 老投影。
/// 字号/分页的真实排版测试在 LayoutSolverTests / BoardLayoutAvaloniaTests。
/// </summary>
public sealed class ResponsiveLayoutTests
{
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
}
