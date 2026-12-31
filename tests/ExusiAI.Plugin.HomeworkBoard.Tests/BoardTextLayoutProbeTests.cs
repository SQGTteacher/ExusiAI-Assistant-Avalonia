using Avalonia.Headless.XUnit;
using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Views;
using Xunit.Abstractions;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

public sealed class BoardTextLayoutProbeTests
{
    private readonly ITestOutputHelper output;

    public BoardTextLayoutProbeTests(ITestOutputHelper output) => this.output = output;

    [AvaloniaFact]
    public void InspectTextBlockMeasurementConditions()
    {
        var text = new string('作', 500);
        foreach (var setWidth in new[] { false, true })
        {
            var block = new Avalonia.Controls.TextBlock
            {
                FontFamily = BoardTypography.FontFamily,
                FontSize = 60.9375,
                Text = text,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            };
            if (setWidth) block.Width = 1250;
            block.Measure(new Avalonia.Size(1250, double.PositiveInfinity));
            var layout = block.TextLayout;
            output.WriteLine($"plain setWidth={setWidth}: desired={block.DesiredSize.Width:0.#}x{block.DesiredSize.Height:0.#} layout={layout.Width:0.#}x{layout.Height:0.#} lines={layout.TextLines.Count} length0={layout.TextLines[0].Length} w={(layout.TextLines.Count>0?layout.TextLines[0].Width:0):0.#} font={block.FontSize}");
        }

        var m = new AvaloniaBoardTextMeasurer();
        var pm = m.MeasurePlain(text, 60.9375, 1250);
        output.WriteLine($"MeasurePlain: {pm.Width:0.#}x{pm.Height:0.#} lines={pm.Lines.Count} l0={pm.Lines.FirstOrDefault()}");
        var im = m.Measure([new RichRun { Text = text }], 60.9375, 1250);
        output.WriteLine($"Measure(runs): {im.Width:0.#}x{im.Height:0.#} lines={im.Lines.Count} l0={im.Lines.FirstOrDefault()}");
        var i1 = m.Measure([new RichRun { Text = text }], 60.9375, 1250);
        output.WriteLine($"again: {i1.Width:0.#}x{i1.Height:0.#} lines={i1.Lines.Count} l0={i1.Lines.FirstOrDefault()}");
    }

    [AvaloniaFact]
    public void ProduceRealTextMetricsBaseline()
    {
        var measurer = new AvaloniaBoardTextMeasurer();
        foreach (var width in new[] { 1250.0, 420.0, 300.0 })
        {
            var m = measurer.Measure([new RichRun { Text = new string('作', 500) }], 60.9375, width);
            output.WriteLine($"width={width} height={m.Height:0.##} lines={m.Lines.Count} first={(m.Lines.Count > 0 ? m.Lines[0].Start + "/" + m.Lines[0].Length + "/" + m.Lines[0].Height.ToString("0.##") : "-")}");
            if (m.Lines.Count > 1)
            {
                output.WriteLine($"  line1={m.Lines[1].Start}/{m.Lines[1].Length}/{m.Lines[1].Height:0.##} last={m.Lines[^1].Start}/{m.Lines[^1].Length}/{m.Lines[^1].Height:0.##}");
            }
        }

        var one = measurer.Measure([new RichRun { Text = new string('作', 70) }], 60.9375, 1250);
        output.WriteLine($"70chars width=1250 height={one.Height:0.##} lines={one.Lines.Count}");
        var plain = measurer.Measure([new RichRun { Text = new string('作', 46) }], 60.9375, 1250);
        var scaled = measurer.Measure([new RichRun { Text = new string('作', 46), Scale = 1.75 }], 60.9375, 1250);
        output.WriteLine($"46chars plain height={plain.Height:0.##} lines={plain.Lines.Count}; scaled height={scaled.Height:0.##} lines={scaled.Lines.Count}");

        foreach (var template in LayoutTemplates.All)
        {
            var plan = LayoutSolver.Solve(BoardTestFixtures.Six(new string('作', 500), "短", "短", "短", "短", "短"), 1500, 1000, template, 60.9375, true, measurer);
            output.WriteLine($"template={template} pages={plan.PageCount} truncated={plan.Truncated} contentH={plan.ContentHeight:0.##} headerH={plan.HeaderHeight:0.##} footerH={plan.FooterHeight:0.##} labelRatio={plan.LabelRatio:0.####}");
            if (plan.PageCount > 0)
            {
                output.WriteLine("  page0 rows=" + string.Join(",", plan.Pages[0].Rows.Select(r => r.Height.ToString("0.#"))));
                foreach (var cell in BoardTestFixtures.AllCells(plan).Take(12))
                {
                    output.WriteLine($"  cell {cell.SubjectId} f={cell.FontSize:0.##} lf={cell.LabelFontSize:0.##} lw={cell.LabelWidth:0.##} lh={cell.LabelHeight:0.##} top={cell.LabelOnTop} start={cell.SourceStart} len={cell.SourceLength} chars={cell.Text.Length}");
                }
            }
        }
    }
}
