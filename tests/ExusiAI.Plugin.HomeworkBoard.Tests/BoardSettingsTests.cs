using System.Text.Json;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class BoardSettingsTests
{
    [Fact]
    public void NewDisplayOptionsHaveBackwardCompatibleDefaults()
    {
        var settings = JsonSerializer.Deserialize<BoardSettings>("{}");
        Assert.NotNull(settings);
        settings!.Normalize();

        Assert.False(settings.AlwaysOnTop);
        Assert.True(settings.ShowExitButton);
        Assert.True(settings.AllowSwipeDate);
        Assert.Equal(LayoutTemplates.SixRowsTwoColumns, settings.Template);
    }

    [Fact]
    public void RoundTripKeepsNewOptions()
    {
        var settings = new BoardSettings
        {
            AlwaysOnTop = true,
            ShowExitButton = false,
            Template = LayoutTemplates.ThreeRowsTwoColumns,
        };
        settings.Normalize();

        var back = JsonSerializer.Deserialize<BoardSettings>(JsonSerializer.Serialize(settings))!;
        back.Normalize();

        Assert.True(back.AlwaysOnTop);
        Assert.False(back.ShowExitButton);
        Assert.Equal(LayoutTemplates.ThreeRowsTwoColumns, back.Template);
    }
}
