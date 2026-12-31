using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>白底看板上的墨色对比度保护：只改显示，不改已保存的富文本。</summary>
public sealed class BoardInkContrastTests
{
    [Fact]
    public void Contrast_MatchesWcagReferenceValues()
    {
        Assert.Equal(21.0, BoardInkContrast.Contrast(Colors.Black, Colors.White), 3);
        Assert.Equal(1.0, BoardInkContrast.Contrast(Colors.Black, Colors.Black), 3);
        Assert.Equal(21.0, BoardInkContrast.Contrast(Colors.White, Colors.Black), 3);
        Assert.True(BoardInkContrast.Contrast(Color.Parse("#767676"), Colors.White) > 4.5);
    }

    [Theory]
    [InlineData("#FFF59D")]
    [InlineData("#FFF176")]
    [InlineData("#1A237E")]
    [InlineData("#5D4037")]
    [InlineData("#000000")]
    [InlineData("#FFFFFF")]
    public void FitHighlight_ReachesReadableContrastWithBlackText(string hex)
    {
        var original = Color.Parse(hex);
        var fitted = BoardInkContrast.FitHighlight(original);

        Assert.True(BoardInkContrast.Contrast(Colors.Black, fitted) >= BoardInkContrast.NormalTextContrast - 0.001,
            hex + " -> " + fitted);
        Assert.Equal(original.A, fitted.A);
    }

    [Theory]
    [InlineData("#FFEB3B", "#FFFFFF")]
    [InlineData("#FFF176", "#FFFFFF")]
    [InlineData("#FFB74D", "#FFF59D")]
    [InlineData("#80DEEA", "#FFFFFF")]
    [InlineData("#1F4E79", "#FFFFFF")]
    [InlineData("#757575", "#FFFFFF")]
    public void FitForeground_ReachesNormalTextContrast_OnWhiteboard(string fgHex, string bgHex)
    {
        var foreground = Color.Parse(fgHex);
        var background = Color.Parse(bgHex);
        var fitted = BoardInkContrast.FitForeground(foreground, background);

        Assert.True(BoardInkContrast.Contrast(fitted, background) >= BoardInkContrast.NormalTextContrast - 0.001,
            fgHex + " on " + bgHex + " -> " + fitted);
        Assert.Equal(foreground.A, fitted.A);
    }

    [Fact]
    public void Fit_IsIdempotent_AndLeavesAlreadyReadableColorsUnchanged()
    {
        var readable = Color.Parse("#1F4E79");
        Assert.Equal(readable, BoardInkContrast.FitForeground(readable, Colors.White));

        var highlight = Color.Parse("#BBDEFB");
        Assert.Equal(highlight, BoardInkContrast.FitHighlight(highlight));

        var fittedForeground = BoardInkContrast.FitForeground(Color.Parse("#FFEB3B"), Colors.White);
        Assert.Equal(fittedForeground, BoardInkContrast.FitForeground(fittedForeground, Colors.White));

        var fittedHighlight = BoardInkContrast.FitHighlight(Color.Parse("#1A237E"));
        Assert.Equal(fittedHighlight, BoardInkContrast.FitHighlight(fittedHighlight));
    }

    [AvaloniaFact]
    public void WhiteboardRendering_ProtectsContrast_WithoutChangingSavedRuns()
    {
        var runs = new List<RichRun>
        {
            new() { Text = "浅黄字", Color = "#FFEB3B", Bold = true, Scale = 1.25 },
            new() { Text = "深底高亮", Color = "#FFB74D", Highlight = "#1A237E" },
            new() { Text = "已达标", Color = "#1F4E79" },
        };

        var block = new TextBlock();
        RichTextRenderer.Apply(block, runs, 30, whiteboard: true);

        var spans = block.Inlines!.OfType<Run>().ToList();
        Assert.Equal(3, spans.Count);
        foreach (var span in spans)
        {
            var foreground = Assert.IsAssignableFrom<ISolidColorBrush>(span.Foreground).Color;
            var background = (span.Background as ISolidColorBrush)?.Color ?? Colors.White;
            Assert.True(BoardInkContrast.Contrast(foreground, background) >= BoardInkContrast.NormalTextContrast - 0.001,
                "span " + span.Text + " fg=" + foreground + " bg=" + background);
        }

        Assert.True(spans[0].FontWeight == FontWeight.Bold);
        Assert.Equal(30 * 1.25, spans[0].FontSize, 3);
        // 屏幕显示做了对比度保护，但保存的富文本原值必须原样保留。
        Assert.Equal("#FFEB3B", runs[0].Color);
        Assert.Equal("#1A237E", runs[1].Highlight);
        Assert.Equal("#FFB74D", runs[1].Color);
        Assert.Equal("#1F4E79", runs[2].Color);
    }

    [AvaloniaFact]
    public void EditPreviewRendering_DoesNotRewriteOriginalColors()
    {
        var runs = new List<RichRun> { new() { Text = "暗底编辑预览", Color = "#FFEB3B", Highlight = "#1A237E" } };
        var block = new TextBlock();
        RichTextRenderer.Apply(block, runs, 30, whiteboard: false);

        var span = block.Inlines!.OfType<Run>().Single();
        Assert.Equal(Color.Parse("#FFEB3B"), Assert.IsAssignableFrom<ISolidColorBrush>(span.Foreground).Color);
        Assert.Equal(Color.Parse("#1A237E"), Assert.IsAssignableFrom<ISolidColorBrush>(span.Background).Color);
    }
}
