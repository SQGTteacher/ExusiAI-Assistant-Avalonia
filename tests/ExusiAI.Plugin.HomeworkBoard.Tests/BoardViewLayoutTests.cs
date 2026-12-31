using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>
/// 真实窗口里的看板渲染：退出按钮只占预留底栏、不遮挡正文；翻页只换当前页不重新测量。
/// </summary>
public sealed class BoardViewLayoutTests
{
    private static Window Show(BoardView view, double width = 1200, double height = 800)
    {
        var window = new Window { Width = width, Height = height, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static List<TextBlock> TextBlocks(BoardView view) =>
        view.GetVisualDescendants().OfType<TextBlock>().ToList();

    private static ButtonParts FindExitButton(BoardView view)
    {
        var hint = TextBlocks(view).Single(text => text.Text == "长按退出");
        var border = (Border)hint.GetVisualParent()!;
        var footer = (Grid)border.GetVisualParent()!;
        var root = (Grid)footer.GetVisualParent()!;
        return new ButtonParts(border, footer, root);
    }

    private sealed record ButtonParts(Border Border, Grid Footer, Grid Root);

    private static Rect RectInView(Control control, Control view)
    {
        var origin = control.TranslatePoint(new Point(0, 0), view) ?? new Point(double.NaN, double.NaN);
        return new Rect(origin, control.Bounds.Size);
    }

    private static bool Overlaps(Rect a, Rect b) =>
        a.Left < b.Right - 0.01 && b.Left < a.Right - 0.01 && a.Top < b.Bottom - 0.01 && b.Top < a.Bottom - 0.01;

    [AvaloniaFact]
    public void ExitButton_LivesInReservedFooter_AndNeverOverlapsContent()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", new string('作', 800));
        var view = new BoardView(fixture.Session);
        var window = Show(view);
        try
        {
            Assert.True(view.PageCount > 1);
            var parts = FindExitButton(view);

            var exitRect = RectInView(parts.Border, view);
            var footerRect = RectInView(parts.Footer, view);
            Assert.Equal(LayoutSolver.FooterHeight, footerRect.Height, 2);
            Assert.Equal(view.Bounds.Height - LayoutSolver.FooterHeight, footerRect.Top, 2);
            Assert.True(exitRect.Left >= footerRect.Left - 0.01);
            Assert.True(exitRect.Right <= footerRect.Right + 0.01);
            Assert.True(exitRect.Top >= footerRect.Top - 0.01);
            Assert.True(exitRect.Bottom <= footerRect.Bottom + 0.01);
            Assert.True(exitRect.Height >= 44, "退出按钮需保持可触摸的最小高度");

            // 根 Grid 的中间星号行是正文区：它必须在底栏上沿结束，退出按钮只可能落在这条线以下。
            var content = parts.Root.Children.OfType<Control>().Single(child => Grid.GetRow(child) == 1);
            var header = parts.Root.Children.OfType<Control>().Single(child => Grid.GetRow(child) == 0);
            var contentRect = RectInView(content, view);
            var headerRect = RectInView(header, view);
            Assert.True(contentRect.Height > 0);
            Assert.True(contentRect.Top >= headerRect.Bottom - 0.01);
            Assert.True(contentRect.Bottom <= footerRect.Top + 0.01,
                "正文区 " + contentRect + " 必须止于底栏上沿 " + footerRect.Top);
            Assert.False(Overlaps(exitRect, contentRect), "退出按钮 " + exitRect + " 不得覆盖正文区 " + contentRect);

            var pager = TextBlocks(view).Single(text => text.Text == "第 1 / " + view.PageCount + " 页");
            var pagerRect = RectInView(pager, view);
            Assert.False(Overlaps(exitRect, pagerRect));
            Assert.True(pagerRect.Top >= footerRect.Top - 0.01);
        }
        finally
        {
            window.Close();
            view.Detach();
        }
    }

    [AvaloniaFact]
    public void PageTurn_ShowsContinuationLabelAndPageCounter_WithoutRemeasuring()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", new string('作', 800));
        var view = new BoardView(fixture.Session);
        var window = Show(view);
        try
        {
            var pageCount = view.PageCount;
            Assert.True(pageCount > 1);
            Assert.Equal(0, view.PageIndex);
            Assert.Contains("第 1 / " + pageCount + " 页", TextBlocks(view).Select(text => text.Text));
            Assert.DoesNotContain("语文（续）", TextBlocks(view).Select(text => text.Text));

            var measurements = view.ContentMeasureCalls;
            Assert.True(measurements > 0);

            Assert.True(view.TryMovePage(1));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, view.PageIndex);
            Assert.Contains("语文（续）", TextBlocks(view).Select(text => text.Text));
            Assert.Contains("第 2 / " + pageCount + " 页", TextBlocks(view).Select(text => text.Text));

            // 翻页只重建当前页的控件，复用已求出的 DisplayPlan，不得再走正文测量。
            Assert.Equal(measurements, view.ContentMeasureCalls);

            // 同一尺寸的重复布局也不触发重新测量。
            view.Measure(new Size(view.Bounds.Width, view.Bounds.Height));
            view.Arrange(new Rect(view.Bounds.Size));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(measurements, view.ContentMeasureCalls);

            if (view.PageIndex < pageCount - 1)
            {
                Assert.True(view.TryMovePage(pageCount - 1));
                Assert.Equal(pageCount - 1, view.PageIndex);
            }

            Assert.False(view.TryMovePage(1));
            Assert.Equal(pageCount - 1, view.PageIndex);
        }
        finally
        {
            window.Close();
            view.Detach();
        }
    }

    [AvaloniaFact]
    public void ContentChange_InvalidatesTheCachedPlan_AndRebuildsVisibleBoard()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", new string('作', 800));
        var view = new BoardView(fixture.Session);
        var window = Show(view);
        try
        {
            var before = view.ContentMeasureCalls;
            fixture.Session.UpdateSettings(settings => settings.ClassName = "新班级名称");
            Dispatcher.UIThread.RunJobs();

            Assert.True(view.ContentMeasureCalls > before, "内容变化必须让缓存失效并重排");
            Assert.Contains(TextBlocks(view), text => text.Text != null && text.Text.Contains("新班级名称"));
            fixture.Session.Save();
        }
        finally
        {
            window.Close();
            view.Detach();
        }
    }

    [AvaloniaFact]
    public void ExportMode_HidesExitCapsule_ButKeepsFooterSpace()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", new string('作', 800));
        var view = new BoardView(fixture.Session);
        var window = Show(view);
        try
        {
            var parts = FindExitButton(view);
            Assert.True(parts.Border.IsVisible);

            view.SetExportMode(true);
            view.ShowExportPage(0);
            Dispatcher.UIThread.RunJobs();

            Assert.False(parts.Border.IsVisible);
            Assert.Contains("第 1 / " + view.PageCount + " 页", TextBlocks(view).Select(text => text.Text));
            Assert.Equal(LayoutSolver.FooterHeight, RectInView(parts.Footer, view).Height, 2);
        }
        finally
        {
            window.Close();
            view.Detach();
        }
    }
}
