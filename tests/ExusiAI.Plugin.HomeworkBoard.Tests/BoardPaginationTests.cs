using Avalonia.Headless.XUnit;
using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>
/// W2 真实测量分页：按 TextLayout 的真实行边界切片，多页不丢字、不重字、不截断样式。
/// 页数一律来自当前机器上真实雅黑度量的结果，不硬编码「某个字数必须多页」。
/// </summary>
public sealed class BoardPaginationTests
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
    public void OverflowingText_PaginatesInOrder_OnEveryTemplate(string template)
    {
        var text = new string('作', 800);
        var plan = Solve(BoardTestFixtures.Six(text, text, text, text, text, text), template);

        Assert.True(plan.PageCount > 1, template + " 的 800 字六科在 1500x1000 应超出单页容量");
        Assert.False(plan.Truncated);
        Assert.Equal(plan.PageCount, plan.Pages.Count);
        Assert.Equal(Enumerable.Range(0, plan.PageCount).ToArray(), plan.Pages.Select(p => p.Index).ToArray());

        foreach (var page in plan.Pages)
        {
            Assert.NotEmpty(page.Rows);
            Assert.Equal(plan.ContentHeight, page.Rows.Sum(r => r.Height), 2);
            Assert.All(page.Rows, row => Assert.True(row.Height > 0));
            Assert.All(page.Rows, row => Assert.NotEmpty(row.Cells));
            foreach (var row in page.Rows)
            {
                var indices = row.Cells.Select(c => c.SubjectIndex).ToList();
                Assert.Equal(indices.OrderBy(i => i).ToList(), indices);
                Assert.Equal(indices.Count, indices.Distinct().Count());
            }
        }

        for (var index = 0; index < BoardTestFixtures.SubjectIds.Length; index++)
        {
            var subjectId = BoardTestFixtures.SubjectIds[index];
            var fragments = BoardTestFixtures.AllCells(plan).Where(c => c.SubjectId == subjectId).ToList();
            Assert.NotEmpty(fragments);
            Assert.Equal(0, fragments[0].SourceStart);
            Assert.False(fragments[0].IsContinuation);
            var offset = 0;
            foreach (var fragment in fragments)
            {
                Assert.Equal(index, fragment.SubjectIndex);
                Assert.Equal(offset, fragment.SourceStart);
                Assert.Equal(fragment.Text.Length, fragment.SourceLength);
                Assert.Equal(offset > 0, fragment.IsContinuation);
                Assert.True(fragment.SourceLength > 0);
                offset += fragment.SourceLength;
            }

            Assert.Equal(text.Length, offset);
            Assert.Equal(text, BoardTestFixtures.TextOf(plan, subjectId));
        }
    }

    [AvaloniaFact]
    public void NonFinalFragment_EndsExactlyWhereTheNextMeasuredLineWouldNotFit()
    {
        var text = new string('作', 800);
        var plan = Solve(BoardTestFixtures.Six(text, "短", "短", "短", "短", "短"), LayoutTemplates.SixRowsTwoColumns);
        Assert.True(plan.PageCount > 1);

        var columns = LayoutTemplates.Columns(plan.Template);
        var cellWidth = (plan.Width - (columns > 1 ? LayoutSolver.ColumnGap * (columns - 1) : 0)) / columns;
        var checkedFragments = 0;

        foreach (var page in plan.Pages)
        {
            foreach (var row in page.Rows)
            {
                foreach (var cell in row.Cells)
                {
                    var source = cell.SubjectId == "chinese" ? text : "短";
                    var end = cell.SourceStart + cell.SourceLength;
                    if (end >= source.Length)
                    {
                        continue;
                    }

                    var textWidth = cell.LabelOnTop
                        ? cellWidth - 2 * LayoutSolver.CellPadding
                        : cellWidth - cell.LabelWidth - 2 * LayoutSolver.CellPadding;
                    textWidth = Math.Max(24, textWidth);
                    var available = row.Height - 2 * LayoutSolver.CellPadding - LayoutSolver.TableLine
                                    - (cell.LabelOnTop ? cell.LabelHeight : 0);

                    var fragment = source.Substring(cell.SourceStart, cell.SourceLength);
                    var measured = Measurer.Measure(new[] { new RichRun { Text = fragment } }, cell.FontSize, textWidth);
                    Assert.True(measured.Height <= available + 0.001,
                        "第 " + page.Index + " 页片段自身超出可用高度 " + available + "：" + measured.Height);

                    var withNext = Measurer.Measure(new[] { new RichRun { Text = source.Substring(cell.SourceStart, cell.SourceLength + 1) } }, cell.FontSize, textWidth);
                    Assert.True(withNext.Height > available + 0.001,
                        "第 " + page.Index + " 页片段还能多放一个字（下一行边界提前了）：" + withNext.Height + " <= " + available);
                    checkedFragments++;
                }
            }
        }

        Assert.True(checkedFragments > 0);
    }

    [AvaloniaFact]
    public void RichTextRuns_SurvivePagination_WithStylesAndOffsetsIntact()
    {
        var runs = BuildStyledRuns();
        var items = BoardTestFixtures.Six("短", "短", "短", "短", "短", "短");
        items[0] = new BoardItem("chinese", "语文", runs);
        var plan = Solve(items, LayoutTemplates.SixRowsTwoColumns);

        Assert.True(plan.PageCount > 1);
        Assert.False(plan.Truncated);
        var fragments = BoardTestFixtures.AllCells(plan).Where(c => c.SubjectId == "chinese").ToList();
        Assert.True(fragments.Count > 1);

        var original = runs.SelectMany(Expand).ToList();
        var rebuilt = fragments.SelectMany(f => f.Runs).SelectMany(Expand).ToList();
        Assert.Equal(original.Count, rebuilt.Count);
        Assert.Equal(original, rebuilt);

        var plain = BoardTextSlicer.PlainText(runs);
        var offset = 0;
        foreach (var fragment in fragments)
        {
            Assert.True(fragment.Runs.Count > 0);
            Assert.All(fragment.Runs, run => Assert.False(string.IsNullOrEmpty(run.Text)));
            Assert.Equal(offset, fragment.SourceStart);
            Assert.Equal(fragment.Text.Length, fragment.SourceLength);
            Assert.Equal(offset > 0, fragment.IsContinuation);
            Assert.Equal(plain.Substring(offset, fragment.SourceLength), fragment.Text);
            offset += fragment.SourceLength;
        }

        Assert.Equal(plain.Length, offset);
    }

    [AvaloniaTheory]
    [InlineData(LayoutTemplates.SixRowsTwoColumns)]
    [InlineData(LayoutTemplates.TwoRowsThreeColumns)]
    [InlineData(LayoutTemplates.ThreeRowsTwoColumns)]
    public void BlankLines_PaginateWithoutLosingThem(string template)
    {
        var text = string.Join("\n", Enumerable.Range(0, 120).Select(i => i % 3 == 1 ? string.Empty : "第" + i + "项作业"));
        Assert.Contains("\n\n", text);
        var plan = Solve(BoardTestFixtures.Six(text, "短", "短", "短", "短", "短"), template);

        Assert.True(plan.PageCount > 1, template + " 带空行的 120 行文本应分页");
        Assert.False(plan.Truncated);
        Assert.Equal(text, BoardTestFixtures.TextOf(plan, "chinese"));
        Assert.Equal(text.Length, BoardTestFixtures.TextOf(plan, "chinese").Length);

        var offset = 0;
        foreach (var fragment in BoardTestFixtures.AllCells(plan).Where(c => c.SubjectId == "chinese"))
        {
            Assert.True(fragment.SourceLength > 0);
            Assert.Equal(offset, fragment.SourceStart);
            offset += fragment.SourceLength;
        }

        Assert.Equal(text.Length, offset);
    }

    [AvaloniaTheory]
    [InlineData(LayoutTemplates.SixRowsTwoColumns)]
    [InlineData(LayoutTemplates.TwoRowsThreeColumns)]
    [InlineData(LayoutTemplates.ThreeRowsTwoColumns)]
    public void UnbrokenLongWord_PaginatesWithoutLosingCharacters(string template)
    {
        var text = new string('W', 1500);
        Assert.DoesNotContain(" ", text);
        var plan = Solve(BoardTestFixtures.Six(text, "短", "短", "短", "短", "短"), template);

        Assert.True(plan.PageCount > 1, template + " 的 1500 个连续字母应分页");
        Assert.False(plan.Truncated);
        Assert.Equal(text, BoardTestFixtures.TextOf(plan, "chinese"));

        var offset = 0;
        foreach (var fragment in BoardTestFixtures.AllCells(plan).Where(c => c.SubjectId == "chinese"))
        {
            Assert.True(fragment.SourceLength > 0);
            Assert.Equal(offset, fragment.SourceStart);
            Assert.Equal(fragment.Text, text.Substring(fragment.SourceStart, fragment.SourceLength));
            offset += fragment.SourceLength;
        }

        Assert.Equal(text.Length, offset);
    }

    private sealed record StyledChar(char Value, bool Bold, string? Color, string? Highlight, double Scale);

    private static IEnumerable<StyledChar> Expand(RichRun run)
    {
        foreach (var ch in run.Text ?? string.Empty)
        {
            yield return new StyledChar(ch, run.Bold, run.Color, run.Highlight, run.Scale);
        }
    }

    private static List<RichRun> BuildStyledRuns()
    {
        var runs = new List<RichRun>
        {
            // 空 run 不应产生空片段，也不能改变文本守恒。
            new() { Text = string.Empty, Bold = true, Color = "#C62828", Highlight = "#FFEB3B", Scale = 1.5 },
        };

        var styles = new (bool Bold, string? Color, string? Highlight, double Scale)[]
        {
            (true, "#C62828", null, 1.0),
            (false, "#FFB74D", "#FFF59D", 1.0),
            (true, "#1565C0", "#BBDEFB", 1.25),
            (false, null, null, 1.0),
        };

        for (var i = 0; i < 48; i++)
        {
            var style = styles[i % styles.Length];
            runs.Add(new RichRun
            {
                Text = new string(i % 2 == 0 ? '甲' : '乙', 18) + (i % 5 == 0 ? "\n\n" : string.Empty),
                Bold = style.Bold,
                Color = style.Color,
                Highlight = style.Highlight,
                Scale = style.Scale,
            });
        }

        return runs;
    }
}
