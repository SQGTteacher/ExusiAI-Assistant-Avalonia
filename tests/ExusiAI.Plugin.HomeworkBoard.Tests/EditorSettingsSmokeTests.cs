using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>
/// W3.2/W3.3 真实控件冒烟：新编辑页不写死高度，不再显示两份可编辑文本；
/// 设置页的三张模板卡/合并科目列表现身，独立页没有无目标的格式色板。
/// </summary>
public sealed class EditorSettingsSmokeTests
{
    private static List<T> Descendants<T>(Visual root) where T : Visual =>
        root.GetVisualDescendants().OfType<T>().ToList();

    private static string NameOf(Control control) => AutomationProperties.GetName(control) ?? string.Empty;

    private static Window ShowWindow(Control content, double width, double height)
    {
        // 测试宿主没有主题；ToggleSwitch 等模板化控件需要应用级 Fluent 控件模板才能测量。
        if (Application.Current is { } app && !app.Styles.OfType<FluentTheme>().Any())
        {
            app.Styles.Add(new FluentTheme());
        }

        var window = new Window { Width = width, Height = height, Content = content };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [AvaloniaFact]
    public void Editor_WithInjectedHost_ShowsHeaderSaveStateAndOneTextInstance()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", "第一行\n第二行");
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        var editor = new HomeworkEditorPage(fixture.Session, host);
        var window = ShowWindow(editor, 900, 700);
        try
        {

            Assert.True(double.IsNaN(editor.Height), "编辑页不应为填满宿主回写固定 Height。");
            var box = Descendants<TextBox>(editor).Single(control => NameOf(control) == "语文 作业内容");
            Assert.Equal("第一行\n第二行", box.Text);
            Assert.True(box.IsVisible);
            Assert.DoesNotContain(Descendants<TextBlock>(editor), block => block.Text == "第一行\n第二行");

            var dateButton = Descendants<Button>(editor).Single(button => NameOf(button).Contains("打开日历选择日期"));
            Assert.Contains("打开日历选择日期", NameOf(dateButton));
            Assert.True(
                Descendants<TextBlock>(editor).Any(block => block.Text == "尚未保存"),
                "实际文本: " + string.Join(" | ", Descendants<TextBlock>(editor).Select(block => block.Text)) + " 状态=" + fixture.Session.SaveStatus);
            Assert.Contains(Descendants<Button>(editor), button => Equals(button.Content, "全屏展示"));

            var preview = Descendants<Button>(editor).Single(button => NameOf(button).StartsWith("预览 语文", StringComparison.Ordinal));
            preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.False(box.IsVisible, "切到预览后不应再留一份重复的可见 TextBox。");
            Assert.Equal("编辑", preview.Content);

            preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(box.IsVisible);
            Assert.Equal("第一行\n第二行", box.Text);
        }
        finally
        {
            editor.Dispose();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Settings_ShowsTemplateCardsMergedSubjectsAndNoFakeFormatPalette()
    {
        using var fixture = new BoardTestSession();
        using var page = new HomeworkSettingsPage(fixture.Session);
        var window = ShowWindow(page, 1000, 780);
        try
        {

            var buttons = Descendants<Button>(page);
            Assert.Equal(3, buttons.Count(button => NameOf(button).StartsWith("排版模板 ", StringComparison.Ordinal)));
            Assert.Contains(Descendants<Slider>(page), slider => NameOf(slider) == "全局字号倍率");
            Assert.Contains(Descendants<ComboBox>(page), combo => NameOf(combo) == "全屏显示屏幕");
            Assert.True(Descendants<ToggleSwitch>(page).Count >= 5);
            Assert.DoesNotContain(buttons, button => NameOf(button).Contains("文字颜色", StringComparison.Ordinal));
            Assert.DoesNotContain(buttons, button => NameOf(button).Contains("高亮", StringComparison.Ordinal));

            // 原「启用科目」与「科目管理」是两块：这里必须合并为同一种带启用勾选的行。
            var subjectChecks = Descendants<CheckBox>(page)
                .Where(check => NameOf(check).StartsWith("启用科目 ", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(SubjectCatalog.Resolve(fixture.Session.Settings).Count, subjectChecks.Count);
            Assert.Equal(6, subjectChecks.Count(check => check.IsChecked == true));

            var threeColumns = buttons.Single(button => NameOf(button).Contains("二行三列", StringComparison.Ordinal));
            threeColumns.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(LayoutTemplates.TwoRowsThreeColumns, fixture.Session.Settings.Template);

            var slider = Descendants<Slider>(page).Single(control => NameOf(control) == "全局字号倍率");
            slider.Value = 1.25;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1.25, fixture.Session.Settings.FontScale, 3);
            Assert.Contains(Descendants<TextBlock>(page), block => block.Text == "1.25 倍");

            var columns = slider.GetVisualAncestors().OfType<Grid>().First(grid =>
                grid.Children.Count == 2 && grid.Children[0] is StackPanel && grid.Children[1] is StackPanel);
            Assert.Equal(1, Grid.GetColumn((Control)columns.Children[1]));
            window.Width = 700;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, Grid.GetColumn((Control)columns.Children[1]));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ReadArchivedDay_ReadsSavedRuns_AndMissingFileIsExplicitlyNotAnEmptyDay()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", "存档正文");
        fixture.Session.Save();
        var date = fixture.Session.CurrentDate;
        Assert.Contains(date, fixture.Store.ListArchivedDays());

        var day = fixture.Store.ReadArchivedDay(date, out var error);
        Assert.NotNull(day);
        Assert.Null(error);
        Assert.Equal("存档正文", day!.Entry("chinese")?.PlainText);

        var missing = fixture.Store.ReadArchivedDay(date.AddYears(-1), out var missingError);
        Assert.Null(missing);
        Assert.False(string.IsNullOrWhiteSpace(missingError));
    }

    [AvaloniaFact]
    public void ReadArchivedDay_CorruptFileReturnsError_WithoutRepairOrCounterChanges()
    {
        using var fixture = new BoardTestSession();
        var date = fixture.Session.CurrentDate.AddDays(-3);
        var path = fixture.Store.DayPath(date);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string corrupt = "{\"Entries\": [{\"SubjectId\":\"chinese\",\"Runs\":null}]}";
        File.WriteAllText(path, corrupt);
        var corruptReads = fixture.Store.CorruptReads;
        var repairs = fixture.Store.Repairs;
        var lastCorruption = fixture.Store.LastCorruption;

        var day = fixture.Store.ReadArchivedDay(date, out var error);

        Assert.Null(day);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal(corrupt, File.ReadAllText(path));
        Assert.Equal(corruptReads, fixture.Store.CorruptReads);
        Assert.Equal(repairs, fixture.Store.Repairs);
        Assert.Equal(lastCorruption, fixture.Store.LastCorruption);
        Assert.False(File.Exists(path + ".bak"));
    }
    [AvaloniaFact]
    public void Editor_DatePicker_NavigatesMonths_AndEscapeReturnsFocusToDateButton()
    {
        using var fixture = new BoardTestSession();
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        var editor = new HomeworkEditorPage(fixture.Session, host);
        var window = ShowWindow(editor, 900, 700);
        try
        {
            var dateButton = Descendants<Button>(editor).Single(button => NameOf(button).Contains("打开日历选择日期"));
            Assert.True(dateButton.Focus());
            Assert.True(dateButton.IsFocused);
            dateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var current = fixture.Session.CurrentDate;
            var currentLabel = current.ToString("yyyy 年 M 月", CultureInfo.InvariantCulture);
            Assert.Contains(Descendants<TextBlock>(editor), block => block.Text == "选择日期");
            Assert.Contains(Descendants<TextBlock>(editor), block => block.Text == currentLabel);
            Assert.Contains(Descendants<Button>(editor), button => NameOf(button) == "返回编辑，关闭弹层");

            var focused = TopLevel.GetTopLevel(editor)?.FocusManager?.GetFocusedElement() as Control;
            Assert.NotNull(focused);
            Assert.Contains(current.ToString("yyyy 年 M 月 d 日", CultureInfo.InvariantCulture), NameOf(focused!));

            var nextMonth = Descendants<Button>(editor).Single(button => NameOf(button) == "下个月");
            nextMonth.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var following = current.AddMonths(1);
            Assert.Contains(Descendants<TextBlock>(editor), block => block.Text == following.ToString("yyyy 年 M 月", CultureInfo.InvariantCulture));

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(Descendants<TextBlock>(editor), block => block.Text == "选择日期");
            Assert.True(dateButton.IsFocused, "关闭日历后应把焦点还回日期入口。");
            Assert.Equal(current, fixture.Session.CurrentDate);
        }
        finally
        {
            editor.Dispose();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Editor_Format_UsesExplicitSelection_AndNeverFallsBackToWholeText()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", "ABCDEF");
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        var editor = new HomeworkEditorPage(fixture.Session, host);
        var window = ShowWindow(editor, 900, 700);
        try
        {
            var box = Descendants<TextBox>(editor).Single(control => NameOf(control) == "语文 作业内容");
            box.Focus();
            box.SelectionStart = 1;
            box.SelectionEnd = 4;

            var bold = Descendants<Button>(editor).Single(button => NameOf(button) == "加粗所选文字");
            bold.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var entry = fixture.Session.Day.Entry("chinese")!;
            Assert.Equal("ABCDEF", entry.PlainText);
            Assert.Contains(entry.Runs, run => run.Text == "BCD" && run.Bold);
            Assert.Contains(entry.Runs, run => run.Text == "A" && !run.Bold);
            Assert.Equal(1, box.SelectionStart);
            Assert.Equal(4, box.SelectionEnd);

            // 把选区收成光标（焦点先离开编辑框，让显式锚点失效），再点加粗：不得回退整段。
            box.SelectionStart = 0;
            box.SelectionEnd = 0;
            var dateButton = Descendants<Button>(editor).Single(button => NameOf(button).Contains("打开日历选择日期"));
            dateButton.Focus();
            box.Focus();
            var before = entry.Runs.Select(run => (run.Text, run.Bold)).ToList();
            bold.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var after = entry.Runs.Select(run => (run.Text, run.Bold)).ToList();
            Assert.Equal(before, after);
            Assert.Contains(
                Descendants<TextBlock>(editor),
                block => block.Text?.Contains("请先选中要设置的文字", StringComparison.Ordinal) == true);
        }
        finally
        {
            editor.Dispose();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Editor_ReverseDragSelection_AppliesFormatToMinMaxRange()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", "ABCDEF");
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        var editor = new HomeworkEditorPage(fixture.Session, host);
        var window = ShowWindow(editor, 900, 700);
        try
        {
            var box = Descendants<TextBox>(editor).Single(control => NameOf(control) == "语文 作业内容");
            box.Focus();
            box.SelectionStart = 4;
            box.SelectionEnd = 1;
            Descendants<Button>(editor).Single(button => NameOf(button) == "加粗所选文字")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var entry = fixture.Session.Day.Entry("chinese")!;
            Assert.Equal("ABCDEF", entry.PlainText);
            Assert.Contains(entry.Runs, run => run.Text == "BCD" && run.Bold);
            Assert.Contains(entry.Runs, run => run.Text == "A" && !run.Bold);
            Assert.Equal(1, box.SelectionStart);
            Assert.Equal(4, box.SelectionEnd);
        }
        finally
        {
            editor.Dispose();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Editor_SameDateReload_RebuildsChangedContent_AndOldBoxCannotWrite()
    {
        using var fixture = new BoardTestSession();
        fixture.SetText("chinese", "旧正文");
        using var host = new HomeworkBoardWindowHost(fixture.Session);
        var editor = new HomeworkEditorPage(fixture.Session, host);
        var window = ShowWindow(editor, 900, 700);
        try
        {
            var oldBox = Descendants<TextBox>(editor).Single(control => NameOf(control) == "语文 作业内容");
            Assert.Equal("旧正文", oldBox.Text);
            var date = fixture.Session.CurrentDate;
            var reloaded = HomeworkDay.Create(date, fixture.Session.Settings.ClassName,
                fixture.Session.Settings.VisibleSubjects, fixture.Session.Settings.Template);
            reloaded.Entry("chinese")!.Runs = [new RichRun { Text = "同日重新载入的新正文" }];
            Assert.True(fixture.Store.TrySaveDay(reloaded, out var error), error);

            fixture.Session.Load();
            Dispatcher.UIThread.RunJobs();
            var newBox = Descendants<TextBox>(editor).Single(control => NameOf(control) == "语文 作业内容");
            Assert.NotSame(oldBox, newBox);
            Assert.Equal("同日重新载入的新正文", newBox.Text);

            // 已淘汰的旧控件即使还持有事件闭包，也不能把旧正文写回当前会话。
            oldBox.Text = "旧编辑器迟到写入";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("同日重新载入的新正文", fixture.Session.Day.Entry("chinese")?.PlainText);
        }
        finally
        {
            editor.Dispose();
            window.Close();
        }
    }
}
