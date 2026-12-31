using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class BoardTextSlicerTests
{
    private static List<RichRun> Runs() =>
    [
        new() { Text = "甲乙", Bold = true, Color = "#C62828", Highlight = "#FFF59D", Scale = 1.25 },
        new() { Text = "丙丁戊" },
        new() { Text = "己\n庚", Color = "#1565C0" },
    ];

    [Fact]
    public void PlainText_ConcatenatesRuns_AndTreatsNullAsEmpty()
    {
        var runs = new List<RichRun> { new() { Text = "甲" }, new() { Text = null! }, new() { Text = "乙" } };
        Assert.Equal("甲乙", BoardTextSlicer.PlainText(runs));
        Assert.Equal(string.Empty, BoardTextSlicer.PlainText([]));
    }

    [Fact]
    public void Slice_AcrossRunBoundaries_KeepsExactTextAndAllAttributes()
    {
        var runs = Runs();
        var slice = BoardTextSlicer.Slice(runs, 1, 6);

        Assert.Equal("乙丙丁戊己\n", BoardTextSlicer.PlainText(slice));
        Assert.Collection(slice,
            run =>
            {
                Assert.Equal("乙", run.Text);
                Assert.True(run.Bold);
                Assert.Equal("#C62828", run.Color);
                Assert.Equal("#FFF59D", run.Highlight);
                Assert.Equal(1.25, run.Scale);
            },
            run =>
            {
                Assert.Equal("丙丁戊", run.Text);
                Assert.False(run.Bold);
                Assert.Null(run.Color);
                Assert.Null(run.Highlight);
                Assert.Equal(1.0, run.Scale);
            },
            run =>
            {
                Assert.Equal("己\n", run.Text);
                Assert.Equal("#1565C0", run.Color);
            });
    }

    [Fact]
    public void Slice_DoesNotMutateSourceRuns_AndFullSliceRoundTrips()
    {
        var runs = Runs();
        var before = runs.Select(run => (run.Text, run.Bold, run.Color, run.Highlight, run.Scale)).ToList();

        var full = BoardTextSlicer.Slice(runs, 0, BoardTextSlicer.PlainText(runs).Length);
        Assert.Equal(BoardTextSlicer.PlainText(runs), BoardTextSlicer.PlainText(full));
        Assert.Equal(3, full.Count);

        var empty = BoardTextSlicer.Slice(runs, 4, 0);
        Assert.Empty(empty);
        Assert.Equal(before, runs.Select(run => (run.Text, run.Bold, run.Color, run.Highlight, run.Scale)).ToList());
    }

    [Fact]
    public void Slice_HandlesSurrogatePairs_WhenBoundaryIsAGraphemeBoundary()
    {
        var text = "甲😀乙";
        var runs = new List<RichRun> { new() { Text = text } };

        var first = BoardTextSlicer.Slice(runs, 0, 3);
        var second = BoardTextSlicer.Slice(runs, 3, 1);

        Assert.Equal("甲😀", BoardTextSlicer.PlainText(first));
        Assert.Equal("乙", BoardTextSlicer.PlainText(second));
    }

    [Fact]
    public void Slice_InvalidRange_Throws()
    {
        var runs = Runs();
        Assert.Throws<ArgumentOutOfRangeException>(() => BoardTextSlicer.Slice(runs, -1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => BoardTextSlicer.Slice(runs, 0, -1));
    }
}
