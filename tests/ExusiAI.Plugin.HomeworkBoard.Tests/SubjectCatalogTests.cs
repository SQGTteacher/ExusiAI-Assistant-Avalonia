using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class SubjectCatalogTests
{
    [Fact]
    public void CatalogHasNineSubjects()
    {
        Assert.Equal(9, SubjectCatalog.All.Count);
        Assert.Contains(SubjectCatalog.All, subject => subject.Name == "语文");
        Assert.Contains(SubjectCatalog.All, subject => subject.Name == "地理");
    }

    [Fact]
    public void NormalizeKeepsCatalogOrder()
    {
        var result = SubjectCatalog.Normalize(["biology", "chinese", "math"]);

        Assert.Equal(["chinese", "math", "biology"], result);
    }

    [Fact]
    public void NormalizeClampsToSix()
    {
        var result = SubjectCatalog.Normalize(
            ["chinese", "math", "english", "physics", "chemistry", "biology", "history", "politics", "geography"]);

        Assert.Equal(SubjectCatalog.VisibleCount, result.Count);
    }

    [Fact]
    public void NormalizeDropsUnknownIds()
    {
        var result = SubjectCatalog.Normalize(["chinese", "astronomy", "", "math"]);

        Assert.Equal(["chinese", "math"], result);
    }

    [Fact]
    public void TemplatesNormalizeUnknownValues()
    {
        Assert.Equal(LayoutTemplates.SixRowsTwoColumns, LayoutTemplates.Normalize("nope"));
        Assert.Equal(LayoutTemplates.TwoRowsThreeColumns, LayoutTemplates.Normalize(LayoutTemplates.TwoRowsThreeColumns));
        Assert.True(LayoutTemplates.LabelRatio(LayoutTemplates.TwoRowsThreeColumns) >
                    LayoutTemplates.LabelRatio(LayoutTemplates.SixRowsTwoColumns));
    }

    [Fact]
    public void SettingsNormalizeRepairsInvalidState()
    {
        var settings = new BoardSettings
        {
            EnabledSubjects = ["chinese", "chinese", "unknown"],
            FontScale = double.NaN,
            TargetScreenIndex = -3,
            LastDate = "not-a-date",
        };

        settings.Normalize();

        Assert.Equal(["chinese"], settings.EnabledSubjects);
        Assert.Equal(1.0, settings.FontScale);
        Assert.Equal(0, settings.TargetScreenIndex);
        Assert.Equal(string.Empty, settings.LastDate);
    }

    [Fact]
    public void ThreeRowsTwoColumnsIsKnownAndDeclaresItsColumnCount()
    {
        Assert.Contains(LayoutTemplates.ThreeRowsTwoColumns, LayoutTemplates.All);
        Assert.True(LayoutTemplates.IsKnown(LayoutTemplates.ThreeRowsTwoColumns));
        Assert.Equal(LayoutTemplates.ThreeRowsTwoColumns, LayoutTemplates.Normalize(LayoutTemplates.ThreeRowsTwoColumns));
        Assert.Equal(1, LayoutTemplates.Columns(LayoutTemplates.SixRowsTwoColumns));
        Assert.Equal(3, LayoutTemplates.Columns(LayoutTemplates.TwoRowsThreeColumns));
        Assert.Equal(2, LayoutTemplates.Columns(LayoutTemplates.ThreeRowsTwoColumns));
    }
}
