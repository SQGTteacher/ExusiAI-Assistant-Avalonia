using ExusiAI.Plugin.HomeworkBoard.Editing;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class RichTextBufferTests
{
    private static RichTextBuffer Buffer(params RichRun[] runs)
    {
        var buffer = new RichTextBuffer();
        buffer.Reset(runs);
        return buffer;
    }

    [Fact]
    public void ResetFlattensRunsIntoText()
    {
        var buffer = Buffer(new RichRun { Text = "abc", Bold = true }, new RichRun { Text = "def" });

        Assert.Equal("abcdef", buffer.Text);
        Assert.Equal(2, buffer.Runs.Count);
        Assert.True(buffer.Runs[0].Bold);
        Assert.False(buffer.Runs[1].Bold);
    }

    [Fact]
    public void AppendingInheritsPrecedingStyle()
    {
        var buffer = Buffer(new RichRun { Text = "abc", Bold = true });

        buffer.UpdateText("abcd");

        Assert.Equal("abcd", buffer.Text);
        Assert.All(buffer.Runs, run => Assert.True(run.Bold));
    }

    [Fact]
    public void AppendingAtStartUsesDefaultStyle()
    {
        var buffer = Buffer(new RichRun { Text = "bcd", Bold = true });

        buffer.UpdateText("abcd");

        Assert.Equal("abcd", buffer.Text);
        Assert.False(buffer.Runs[0].Bold);
        Assert.Equal("a", buffer.Runs[0].Text);
    }

    [Fact]
    public void DeletingKeepsRemainingStyles()
    {
        var buffer = Buffer(new RichRun { Text = "ab" }, new RichRun { Text = "cd", Bold = true });

        buffer.UpdateText("ad");

        Assert.Equal("ad", buffer.Text);
        Assert.Equal("a", buffer.Runs[0].Text);
        Assert.False(buffer.Runs[0].Bold);
        Assert.Equal("d", buffer.Runs[1].Text);
        Assert.True(buffer.Runs[1].Bold);
    }

    [Fact]
    public void ApplyBoldTogglesRange()
    {
        var buffer = Buffer(new RichRun { Text = "hello" });

        Assert.True(buffer.ApplyBold(0, 2));

        Assert.Equal("he", buffer.Runs[0].Text);
        Assert.True(buffer.Runs[0].Bold);
        Assert.False(buffer.Runs[1].Bold);

        Assert.True(buffer.ApplyBold(0, 2));
        Assert.False(buffer.Runs[0].Bold);
    }

    [Fact]
    public void ApplyColorAndClear()
    {
        var buffer = Buffer(new RichRun { Text = "作业内容" });

        Assert.True(buffer.ApplyColor(0, 2, "#E96060"));
        Assert.Equal("#E96060", buffer.Runs[0].Color);

        Assert.True(buffer.ClearFormatting(0, 4));
        Assert.All(buffer.Runs, run =>
        {
            Assert.False(run.Bold);
            Assert.Null(run.Color);
            Assert.Null(run.Highlight);
            Assert.Equal(1.0, run.Scale);
        });
    }

    [Fact]
    public void ApplyScaleClampsToReadableRange()
    {
        var buffer = Buffer(new RichRun { Text = "放大" });

        buffer.ApplyScale(0, 2, 100);

        Assert.Equal(1.75, buffer.Runs[0].Scale);
    }

    [Fact]
    public void EmptyBufferRejectsFormatting()
    {
        var buffer = Buffer();

        Assert.False(buffer.ApplyBold(0, 1));
    }

    [Fact]
    public void NoSelectionOutsideTextIsClamped()
    {
        var buffer = Buffer(new RichRun { Text = "ab" });

        // 起点被钳到最后一个字符，不应抛越界异常。
        Assert.True(buffer.ApplyBold(50, 99));
        Assert.False(buffer.Runs[0].Bold);
        Assert.True(buffer.Runs[1].Bold);
    }
}
