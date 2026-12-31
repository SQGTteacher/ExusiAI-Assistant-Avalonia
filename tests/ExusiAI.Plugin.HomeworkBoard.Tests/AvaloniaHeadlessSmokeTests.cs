using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;

[assembly: AvaloniaTestApplication(typeof(ExusiAI.Plugin.HomeworkBoard.Tests.HeadlessTestApp))]

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class HeadlessTestApplication : Application
{
}

public static class HeadlessTestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<HeadlessTestApplication>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .UseSkia();
}

public sealed class AvaloniaHeadlessSmokeTests
{
    [AvaloniaFact]
    public void ActualTextBlockLayout_IsAvailableOnTheWindowsTestAgent()
    {
        var block = new TextBlock
        {
            Text = "数学 第一行 第二行",
            Width = 240,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 32,
            TextWrapping = TextWrapping.Wrap,
        };
        block.Measure(new Size(240, double.PositiveInfinity));
        Assert.NotEmpty(block.TextLayout.TextLines);
        Assert.True(block.TextLayout.Height > 0);
    }
}
