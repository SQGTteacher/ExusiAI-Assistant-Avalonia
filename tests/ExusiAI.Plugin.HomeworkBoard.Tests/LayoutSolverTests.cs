using Avalonia.Headless.XUnit;
using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class LayoutSolverTests
{
    private const double Width = 1500;
    private const double Height = 1000;
    private static readonly AvaloniaBoardTextMeasurer Measurer = new();
    private static double BaseFont => 78 * LayoutSolver.FontScaleFor(Width, Height);

    private static DisplayPlan Solve(IReadOnlyList<BoardItem> items, string template, double width = Width, double height = Height)
        => LayoutSolver.Solve(items, width, height, template, BaseFont, true, Measurer);

    [AvaloniaTheory]
    [InlineData(LayoutTemplates.SixRowsTwoColumns)]
    [InlineData(LayoutTemplates.TwoRowsThreeColumns)]
    [InlineData(LayoutTemplates.ThreeRowsTwoColumns)]
    public void SixShortEntries_SinglePage_NoTextLost(string template)
    {
        var texts = new[] { "短作业", "完成练习册第12页", "背单词", "物理卷一", "化学方程式", "生物笔记" };
        var plan = Solve(BoardTestFixtures.Six(texts), template);

        Assert.Equal(1, plan.PageCount);
        Assert.False(plan.Truncated);
        Assert.Equal(6, BoardTestFixtures.AllCells(plan).Count());
        Assert.Equal(string.Join("|", texts), string.Join("|", BoardTestFixtures.AllCells(plan).Select(cell => cell.Text)));
        Assert.Equal(plan.ContentHeight, plan.Pages[0].Rows.Sum(row => row.Height), 2);
        Assert.All(BoardTestFixtures.AllCells(plan), cell => Assert.True(cell.FontSize >= LayoutSolver.MinFontSize));
    }

    [AvaloniaFact]
    public void TwoLineEntry_IsNotTruncated_AtBaseFont()
    {
        var longText = new string('作', 70);
        var items = BoardTestFixtures.Six(longText, "短", "短", "短", "短", "短");
        var plan = Solve(items, LayoutTemplates.SixRowsTwoColumns);

        Assert.Equal(1, plan.PageCount);
        Assert.Equal(longText, BoardTestFixtures.TextOf(plan, "chinese"));
        Assert.All(BoardTestFixtures.AllCells(plan), cell => Assert.Equal(cell.Text.Length, cell.SourceLength));
    }

    [AvaloniaFact]
    public void RichTextScale_ChangesMeasuredLayout()
    {
        var text = new string('作', 46);
        var plain = BoardTestFixtures.Item(0, text);
        var scaled = new BoardItem("chinese", "语文", [new RichRun { Text = text, Scale = 1.75 }]);
        var a = Solve([plain, BoardTestFixtures.Item(1, "短"), BoardTestFixtures.Item(2, "短"), BoardTestFixtures.Item(3, "短"), BoardTestFixtures.Item(4, "短"), BoardTestFixtures.Item(5, "短")], LayoutTemplates.SixRowsTwoColumns);
        var b = Solve([scaled, BoardTestFixtures.Item(1, "短"), BoardTestFixtures.Item(2, "短"), BoardTestFixtures.Item(3, "短"), BoardTestFixtures.Item(4, "短"), BoardTestFixtures.Item(5, "短")], LayoutTemplates.SixRowsTwoColumns);

        var fontA = a.Pages[0].Rows[0].Cells[0].FontSize;
        var fontB = b.Pages[0].Rows[0].Cells[0].FontSize;
        Assert.True(b.PageCount > 1 || fontB < fontA, $"plain font={fontA}, scaled font={fontB}, scaled pages={b.PageCount}");
    }

    [AvaloniaFact]
    public void OneLongSubject_Paginates_AndConservesText()
    {
        // 真实雅黑度量：六行两列时单科 500 字实测仍能一页排下（字号会缩到 27 DIP）；800 字在 24 DIP 仍溢出才真正分页。
        var text = new string('作', 800);
        var plan = Solve(BoardTestFixtures.Six(text, "短", "短", "短", "短", "短"), LayoutTemplates.SixRowsTwoColumns);

        Assert.True(plan.PageCount > 1);
        Assert.Equal(text, BoardTestFixtures.TextOf(plan, "chinese"));
        var fragments = BoardTestFixtures.AllCells(plan).Where(c => c.SubjectId == "chinese").ToList();
        Assert.Equal(0, fragments[0].SourceStart);
        Assert.False(fragments[0].IsContinuation);
        Assert.All(fragments.Skip(1), f => Assert.True(f.IsContinuation));
        var offset = 0;
        foreach (var fragment in fragments)
        {
            Assert.Equal(offset, fragment.SourceStart);
            Assert.Equal(fragment.Text.Length, fragment.SourceLength);
            offset += fragment.SourceLength;
        }

        Assert.Equal(text.Length, offset);
    }

    [AvaloniaFact]
    public void MediumLength_500Chars_ConservesText_WhateverPageCountRealMeasurementGives()
    {
        var text = new string('作', 500);
        var plan = Solve(BoardTestFixtures.Six(text, "短", "短", "短", "短", "短"), LayoutTemplates.SixRowsTwoColumns);

        // 500 字是否分页由本机字体的真实行高决定，不能硬编码页数；无论几页，文本与索引必须完整守恒。
        Assert.True(plan.PageCount >= 1);
        Assert.Equal(plan.PageCount, plan.Pages.Count);
        Assert.False(plan.Truncated);
        Assert.Equal(text, BoardTestFixtures.TextOf(plan, "chinese"));
        var fragments = BoardTestFixtures.AllCells(plan).Where(c => c.SubjectId == "chinese").ToList();
        var offset = 0;
        foreach (var fragment in fragments)
        {
            Assert.Equal(offset, fragment.SourceStart);
            Assert.Equal(fragment.Text.Length, fragment.SourceLength);
            offset += fragment.SourceLength;
        }

        Assert.Equal(text.Length, offset);
    }

    [AvaloniaTheory]
    [InlineData(LayoutTemplates.SixRowsTwoColumns)]
    [InlineData(LayoutTemplates.TwoRowsThreeColumns)]
    [InlineData(LayoutTemplates.ThreeRowsTwoColumns)]
    public void AllSixLongSubjects_Paginate_AndConserveText(string template)
    {
        var text = new string('数', 500);
        var plan = Solve(BoardTestFixtures.Six(text, text, text, text, text, text), template);

        Assert.True(plan.PageCount > 1);
        Assert.False(plan.Truncated);
        Assert.All(BoardTestFixtures.SubjectIds, id => Assert.Equal(text, BoardTestFixtures.TextOf(plan, id)));
        Assert.All(BoardTestFixtures.AllCells(plan), cell => Assert.True(cell.SourceLength == cell.Text.Length));
    }

    [AvaloniaFact]
    public void LongLabel_WrapsAndIsMeasured_TwelveCharacters()
    {
        var label = "超长自定义科目名称十二字";
        Assert.Equal(12, label.Length);
        var items = new List<BoardItem>();
        foreach (var (id, index) in BoardTestFixtures.SubjectIds.Select((id, i) => (id, i)))
        {
            items.Add(new BoardItem(id, index == 0 ? label : BoardTestFixtures.SubjectNames[index], [new RichRun { Text = "短" }]));
        }

        // 900 宽窄屏下 12 字标签一行放不下：折行后的真实测量高度必须写进 LabelHeight 并参与行高。
        const double width = 900;
        const double height = 700;
        var plan = LayoutSolver.Solve(items, width, height, LayoutTemplates.TwoRowsThreeColumns,
            78 * LayoutSolver.FontScaleFor(width, height), true, Measurer);
        Assert.True(plan.PageCount >= 1);
        var cell = BoardTestFixtures.AllCells(plan).First(c => c.SubjectId == "chinese");
        Assert.True(cell.LabelOnTop);

        var maxWidth = Math.Max(1, cell.LabelWidth - 2 * LayoutSolver.LabelPaddingX);
        var wrappedHeight = Measurer.MeasureLabel(label, cell.LabelFontSize, maxWidth).Height + 2 * LayoutSolver.LabelPaddingY;
        var singleLineHeight = Measurer.MeasureLabel(label, cell.LabelFontSize, 100000).Height + 2 * LayoutSolver.LabelPaddingY;
        Assert.Equal(wrappedHeight, cell.LabelHeight, 2);
        Assert.True(wrappedHeight > singleLineHeight + 0.5, "窄屏下 12 字标签必须真实折行并计入 LabelHeight");

        var row = plan.Pages.SelectMany(page => page.Rows).First(candidate => candidate.Cells.Any(c => c.SubjectId == "chinese"));
        Assert.True(row.Height >= cell.LabelHeight, "行高必须容纳折行后的顶部科目标签");
    }

    [AvaloniaFact]
    public void TwoRowsThreeColumns_UsesTopLabels_ThreeRowsTwoColumns_UsesLeftForShortLabels()
    {
        var items = BoardTestFixtures.Six("短", "短", "短", "短", "短", "短");
        var a = Solve(items, LayoutTemplates.TwoRowsThreeColumns);
        var b = Solve(items, LayoutTemplates.ThreeRowsTwoColumns);

        Assert.All(BoardTestFixtures.AllCells(a), c => Assert.True(c.LabelOnTop));
        Assert.All(BoardTestFixtures.AllCells(b), c => Assert.False(c.LabelOnTop));
    }

    [AvaloniaFact]
    public void EmptyDay_StillDrawsLabels_WithNoPagesWhenNoSubjects()
    {
        var plan = Solve(BoardTestFixtures.Six("", "", "", "", "", ""), LayoutTemplates.SixRowsTwoColumns);
        Assert.Equal(1, plan.PageCount);
        Assert.All(BoardTestFixtures.AllCells(plan), c => Assert.Equal(string.Empty, c.Text));
    }

    [AvaloniaFact]
    public void EmptyItems_ReturnNoPages()
    {
        var plan = Solve([], LayoutTemplates.SixRowsTwoColumns);
        Assert.Empty(plan.Pages);
        Assert.Equal(0, plan.PageCount);
    }

    [AvaloniaFact]
    public void HeaderHidden_ReclaimsHeight_ButFooterRemains()
    {
        var items = BoardTestFixtures.Six("短", "短", "短", "短", "短", "短");
        var visible = LayoutSolver.Solve(items, Width, Height, LayoutTemplates.SixRowsTwoColumns, BaseFont, true, Measurer);
        var hidden = LayoutSolver.Solve(items, Width, Height, LayoutTemplates.SixRowsTwoColumns, BaseFont, false, Measurer);

        Assert.True(hidden.ContentHeight > visible.ContentHeight);
        Assert.Equal(LayoutSolver.FooterHeight, hidden.FooterHeight);
        Assert.Equal(0, hidden.HeaderHeight);
    }
}
