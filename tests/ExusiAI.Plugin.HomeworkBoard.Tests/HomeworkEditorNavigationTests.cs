using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>A3：真实编辑页点击切日时必须立即提交已接受输入、冻结编辑/格式/重复导航，失败后恢复。并发同步点均用屏障，延时只用于中止卡死。</summary>
public sealed class HomeworkEditorNavigationTests : IDisposable
{
    private static readonly DateOnly A = new(2026, 12, 20);
    private static readonly DateOnly B = new(2026, 12, 21);
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-editor-nav-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static HomeworkDay Day(DateOnly date, string text)
    {
        var settings = new BoardSettings();
        var day = HomeworkDay.Create(date, string.Empty, settings.VisibleSubjects, settings.Template);
        day.Entry("chinese")!.Runs = [new RichRun { Text = text }];
        return day;
    }

    private static Window Show(Control content)
    {
        if (Application.Current is { } app && !app.Styles.OfType<FluentTheme>().Any()) app.Styles.Add(new FluentTheme());
        var window = new Window { Width = 1000, Height = 760, Content = content };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static TextBox ChineseBox(HomeworkEditorPage editor) => editor.GetVisualDescendants().OfType<TextBox>()
        .First(control => AutomationProperties.GetName(control) == "语文 作业内容");

    private static Button NamedButton(HomeworkEditorPage editor, string name) => editor.GetVisualDescendants().OfType<Button>()
        .First(button => AutomationProperties.GetName(button) == name);

    private static async Task<bool> WaitUntil(Func<bool> condition, int timeoutMs = 6000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private (HomeworkStore Store, HomeworkBoardSession Session) CreateSession()
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(A) };
        Assert.True(store.TrySaveSettings(settings, out var e0), e0);
        Assert.True(store.TrySaveDay(Day(A, "A 原始正文"), out var e1), e1);
        Assert.True(store.TrySaveDay(Day(B, "B 原始正文"), out var e2), e2);
        var session = new HomeworkBoardSession(store, new SilentLogger(), TimeSpan.FromSeconds(30));
        Assert.True(session.Load());
        Assert.Equal(A, session.CurrentDate);
        return (store, session);
    }

    [AvaloniaFact]
    public async Task RealEditor_ClickNextDay_OnSlowSave_FreezesImmediately_FlushesAcceptedInput_AndRejectsLateInput()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var editor = new HomeworkEditorPage(session, host);
        var window = Show(editor);
        using var enteredA = new ManualResetEventSlim(false);
        using var releaseA = new ManualResetEventSlim(false);
        try
        {
            store.BeforeWriteForTests = path =>
            {
                if (path == store.DayPath(A))
                {
                    enteredA.Set();
                    if (!releaseA.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("切日慢盘未被释放");
                }
            };
            var box = ChineseBox(editor);
            var next = NamedButton(editor, "后一天");
            var bold = NamedButton(editor, "加粗所选文字");
            box.Text = "切日前已接受的键入";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("切日前已接受的键入", session.Day.Entry("chinese")!.PlainText); // 文本事件已完成入缓冲/草稿
            box.Focus();
            box.SelectionStart = 2;
            box.SelectionEnd = 4;
            Dispatcher.UIThread.RunJobs();
            const string acceptedFinal = "切日前已接受的键入及末次可见补充";
            box.Text = acceptedFinal; // 事件尚未派发；FlushEditorInputsBeforeNavigation 必须把可见且已接受的最终文本提交

            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.True(box.IsReadOnly, "接受切日操作的同一 UI 时刻必须已冻结真实 TextBox");
            Assert.Equal(acceptedFinal, session.Day.Entry("chinese")!.PlainText);
            Assert.False(next.IsEnabled, "切日过渡期间必须禁止重复导航");
            Assert.False(bold.IsEffectivelyEnabled, "切日过渡期间必须禁用格式修改");
            Assert.True(await Task.Run(() => enteredA.Wait(TimeSpan.FromSeconds(5))), "切日没有把当前日 A 的已接受输入排到写盘");
            // 真实用户可能用合成输入/粘贴触发 Late TextChanged：冻结后不得入新日缓冲，并把可见文字还原到已提交缓冲。
            box.Text = "切日期间迟到键入与粘贴内容";
            box.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); // 重复点下一页也须被拒绝
            bold.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(acceptedFinal, box.Text);
            Assert.False(session.Day.Entry("chinese")!.Runs[0].Bold);
            Assert.Equal(A, session.CurrentDate);

            releaseA.Set();
            Assert.True(await WaitUntil(() => session.CurrentDate == B && !session.IsTransitioning), "切日未在释放慢盘后完成");
            Assert.True(await WaitUntil(() => ChineseBox(editor).Text == "B 原始正文"));
            var bBox = ChineseBox(editor);
            Assert.False(bBox.IsReadOnly);
            Assert.True(NamedButton(editor, "后一天").IsEnabled);
            Assert.Equal(B, session.CurrentDate); // 重复点击不能越过 B 到 C
            var aOnDisk = new HomeworkStore(root).ReadDay(A, new BoardSettings());
            Assert.Equal(acceptedFinal, aOnDisk.Value!.Entry("chinese")!.PlainText);
            Assert.DoesNotContain("迟到", aOnDisk.Value!.Entry("chinese")!.PlainText);
            Assert.Equal("B 原始正文", new HomeworkStore(root).ReadDay(B, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.Equal(HomeworkDay.Format(B), new HomeworkStore(root).ReadSettings().Value!.LastDate);
            Assert.False(aOnDisk.Value!.Entry("chinese")!.Runs[0].Bold);
        }
        finally
        {
            releaseA.Set();
            store.BeforeWriteForTests = null;
            window.Close();
            editor.Dispose();
            session.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task RealEditor_ClickNextDay_WhenSaveFails_RestoresTextSelectionEditableState_ThenRetrySucceeds()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var editor = new HomeworkEditorPage(session, host);
        var window = Show(editor);
        try
        {
            store.BeforeWriteForTests = path =>
            {
                if (path == store.DayPath(A)) throw new IOException("模拟切日写盘失败");
            };
            var box = ChineseBox(editor);
            const string accepted = "切日失败前已接受的文本";
            box.Text = accepted;
            box.Focus();
            box.SelectionStart = 1;
            box.SelectionEnd = 4;
            Dispatcher.UIThread.RunJobs();

            NamedButton(editor, "后一天").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(box.IsReadOnly);
            Assert.True(await WaitUntil(() => !session.IsTransitioning && session.SaveStatus.Phase == HomeworkSavePhase.Failed && !box.IsReadOnly), "切日失败未恢复可编辑状态");

            Assert.Equal(A, session.CurrentDate);
            Assert.Equal(accepted, session.Day.Entry("chinese")!.PlainText);
            Assert.Equal(accepted, box.Text);
            Assert.Equal(1, box.SelectionStart);
            Assert.Equal(4, box.SelectionEnd);
            Assert.True(box.IsFocused);
            Assert.True(NamedButton(editor, "后一天").IsEnabled);
            Assert.Equal("A 原始正文", new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.Equal(HomeworkDay.Format(A), new HomeworkStore(root).ReadSettings().Value!.LastDate);

            store.BeforeWriteForTests = null;
            Assert.True(await session.RetrySaveAsync(), session.LastError);
            Assert.Equal(accepted, new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            NamedButton(editor, "后一天").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await WaitUntil(() => session.CurrentDate == B && ChineseBox(editor).Text == "B 原始正文"), "失败恢复后再次切日应成功");
        }
        finally
        {
            store.BeforeWriteForTests = null;
            window.Close();
            editor.Dispose();
            session.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task TwoAttachedEditors_SameSession_BothHandOffVisibleAcceptedInputAndFreezeBeforeNavigationSnapshot()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var first = new HomeworkEditorPage(session, host);
        var second = new HomeworkEditorPage(session, host);
        var firstWindow = Show(first);
        var secondWindow = Show(second);
        using var enteredA = new ManualResetEventSlim(false);
        using var releaseA = new ManualResetEventSlim(false);
        try
        {
            store.BeforeWriteForTests = path =>
            {
                if (path == store.DayPath(A))
                {
                    enteredA.Set();
                    if (!releaseA.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("切日慢盘未被释放");
                }
            };
            var firstBox = ChineseBox(first);
            var secondBox = ChineseBox(second);
            Assert.Equal("A 原始正文", firstBox.Text);
            Assert.Equal("A 原始正文", secondBox.Text);
            // 第二张活动编辑页的最后一个可见输入尚未 Pump TextChanged；第一张页面的按钮发起统一导航。
            secondBox.Text = "第二页刚接受、尚未派发事件的输入";
            var firstNext = NamedButton(first, "后一天");
            var secondNext = NamedButton(second, "后一天");
            firstNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.True(firstBox.IsReadOnly, "发起导航的页面必须同步冻结");
            Assert.True(secondBox.IsReadOnly, "同会话另一张活动编辑页必须同步冻结");
            Assert.False(firstNext.IsEnabled);
            Assert.False(secondNext.IsEnabled);
            Assert.Equal("第二页刚接受、尚未派发事件的输入", session.Day.Entry("chinese")!.PlainText);
            Assert.True(await Task.Run(() => enteredA.Wait(TimeSpan.FromSeconds(5))), "旧日 A 的保存没有开始");
            Assert.Equal(A, session.CurrentDate);

            // 两页迟到输入都被拒绝，显示回到已经接受的快照，而非任一页面旧缓存。
            firstBox.Text = "第一页迟到输入";
            secondBox.Text = "第二页迟到输入";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("第二页刚接受、尚未派发事件的输入", firstBox.Text);
            Assert.Equal("第二页刚接受、尚未派发事件的输入", secondBox.Text);

            releaseA.Set();
            Assert.True(await WaitUntil(() => session.CurrentDate == B && !session.IsTransitioning));
            Assert.True(await WaitUntil(() => ChineseBox(first).Text == "B 原始正文" && ChineseBox(second).Text == "B 原始正文"));
            Assert.False(ChineseBox(first).IsReadOnly);
            Assert.False(ChineseBox(second).IsReadOnly);
            Assert.True(NamedButton(first, "后一天").IsEnabled);
            Assert.True(NamedButton(second, "后一天").IsEnabled);
            var onDisk = new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value!;
            Assert.Equal("第二页刚接受、尚未派发事件的输入", onDisk.Entry("chinese")!.PlainText);
            Assert.DoesNotContain("迟到输入", onDisk.Entry("chinese")!.PlainText);
            Assert.Equal("B 原始正文", new HomeworkStore(root).ReadDay(B, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
        }
        finally
        {
            releaseA.Set();
            store.BeforeWriteForTests = null;
            firstWindow.Close();
            secondWindow.Close();
            first.Dispose();
            second.Dispose();
            session.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task DetachedEditor_HandsOffBeforeUnload_ThenReattachShowsCommittedNewDayWithoutEditingIt()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var stay = new HomeworkEditorPage(session, host);
        var leaving = new HomeworkEditorPage(session, host);
        var stayWindow = Show(stay);
        var leavingWindow = Show(leaving);
        using var enteredA = new ManualResetEventSlim(false);
        using var releaseA = new ManualResetEventSlim(false);
        try
        {
            store.BeforeWriteForTests = path =>
            {
                if (path == store.DayPath(A))
                {
                    enteredA.Set();
                    if (!releaseA.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("切日慢盘未被释放");
                }
            };
            ChineseBox(leaving).Text = "摘挂前最后可见、未泵入缓冲的输入";
            // 真实解绑：摘页时必须先交接并保存到旧日草稿；摘页后不能继续持导航订阅阻挡新页。
            leavingWindow.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("摘挂前最后可见、未泵入缓冲的输入", session.Day.Entry("chinese")!.PlainText);

            NamedButton(stay, "后一天").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(ChineseBox(stay).IsReadOnly);
            Assert.True(await Task.Run(() => enteredA.Wait(TimeSpan.FromSeconds(5))), "旧日保存没有开始");
            releaseA.Set();
            Assert.True(await WaitUntil(() => session.CurrentDate == B && !session.IsTransitioning));
            Assert.True(await WaitUntil(() => ChineseBox(stay).Text == "B 原始正文"));
            var oldDay = new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value!;
            Assert.Equal("摘挂前最后可见、未泵入缓冲的输入", oldDay.Entry("chinese")!.PlainText);
            Assert.Equal("B 原始正文", new HomeworkStore(root).ReadDay(B, new BoardSettings()).Value!.Entry("chinese")!.PlainText);

            // 新日已提交后才重挂：不能把摘页前的旧屏文本或冻结状态带回来。
            leavingWindow.Content = leaving;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("B 原始正文", ChineseBox(leaving).Text);
            Assert.False(ChineseBox(leaving).IsReadOnly);
            Assert.True(NamedButton(leaving, "后一天").IsEnabled);
            ChineseBox(leaving).Text = "重挂后在新日继续编辑";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("重挂后在新日继续编辑", session.Day.Entry("chinese")!.PlainText);
            Assert.Equal("B 原始正文", new HomeworkStore(root).ReadDay(B, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
        }
        finally
        {
            releaseA.Set();
            store.BeforeWriteForTests = null;
            stayWindow.Close();
            leavingWindow.Close();
            stay.Dispose();
            leaving.Dispose();
            session.Dispose();
        }
    }

    private static void PressBoardKey(HomeworkBoardWindow display, Key key)
    {
        var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = display };
        display.RaiseEvent(args);
        Assert.True(args.Handled);
    }

    [AvaloniaFact]
    public async Task IndependentBoard_PageDownBeforeTextBoxEventPump_FlushesAcceptedTextFreezesEditorAndRejectsLateInput()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var editor = new HomeworkEditorPage(session, host);
        var window = Show(editor);
        var display = new HomeworkBoardWindow(session);
        display.Show();
        Dispatcher.UIThread.RunJobs();
        using var enteredA = new ManualResetEventSlim(false);
        using var releaseA = new ManualResetEventSlim(false);
        try
        {
            var box = ChineseBox(editor);
            const string accepted = "看板触发切日前已显示但尚未派发事件的正文";
            box.Text = accepted; // 不 RunJobs：模拟独立看板快捷键先于本页 TextChanged 派发。
            store.BeforeWriteForTests = path =>
            {
                if (path == store.DayPath(A))
                {
                    enteredA.Set();
                    Assert.True(releaseA.Wait(TimeSpan.FromSeconds(15)));
                }
            };

            PressBoardKey(display, Key.PageDown);

            Assert.True(box.IsReadOnly);
            Assert.Equal(accepted, bufferText(session));
            Assert.False(NamedButton(editor, "后一天").IsEnabled);
            Assert.True(enteredA.Wait(TimeSpan.FromSeconds(15)));
            const string late = "看板切日慢写期间迟到键入或粘贴";
            box.Text = late;
            Dispatcher.UIThread.RunJobs();
            PressBoardKey(display, Key.PageDown);
            Assert.Equal(accepted, box.Text);
            releaseA.Set();

            Assert.True(await WaitUntil(() => session.CurrentDate == B && !session.IsTransitioning && ChineseBox(editor).Text == "B 原始正文"), "看板触发切日后应恢复新日编辑");
            Assert.True(ChineseBox(editor).IsReadOnly == false);
            Assert.True(NamedButton(editor, "后一天").IsEnabled);
            Assert.Equal(B, session.CurrentDate);
            var fresh = new HomeworkStore(root);
            Assert.Equal(accepted, fresh.ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.DoesNotContain("迟到键入", fresh.ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText, StringComparison.Ordinal);
            Assert.Equal("B 原始正文", fresh.ReadDay(B, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.Equal(HomeworkDay.Format(B), fresh.ReadSettings().Value!.LastDate);
        }
        finally
        {
            store.BeforeWriteForTests = null;
            releaseA.Set();
            display.Close();
            window.Close();
            editor.Dispose();
            session.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task IndependentBoard_PageDownWhenSaveFails_RestoresAcceptedTextSelectionFocusAndDate()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var editor = new HomeworkEditorPage(session, host);
        var window = Show(editor);
        var display = new HomeworkBoardWindow(session);
        display.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var box = ChineseBox(editor);
            const string accepted = "看板触发失败前已显示的最终编辑内容";
            box.Text = accepted;
            box.Focus();
            box.SelectionStart = 1;
            box.SelectionEnd = 5;
            store.BeforeWriteForTests = path =>
            {
                if (path == store.DayPath(A)) throw new IOException("模拟独立看板触发切日写盘失败");
            };

            PressBoardKey(display, Key.PageDown);

            Assert.True(box.IsReadOnly);
            Assert.Equal(accepted, bufferText(session));
            Assert.True(await WaitUntil(() => !session.IsTransitioning && session.SaveStatus.Phase == HomeworkSavePhase.Failed && !box.IsReadOnly), "看板触发的切日失败未恢复编辑");
            Assert.Equal(A, session.CurrentDate);
            Assert.Equal(accepted, session.Day.Entry("chinese")!.PlainText);
            Assert.Equal(accepted, box.Text);
            Assert.Equal(1, box.SelectionStart);
            Assert.Equal(5, box.SelectionEnd);
            Assert.True(NamedButton(editor, "后一天").IsEnabled);
            var fresh = new HomeworkStore(root);
            Assert.Equal("A 原始正文", fresh.ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.Equal(HomeworkDay.Format(A), fresh.ReadSettings().Value!.LastDate);

            store.BeforeWriteForTests = null;
            Assert.True(await session.RetrySaveAsync(), session.LastError);
            Assert.Equal(accepted, fresh.ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            PressBoardKey(display, Key.PageDown);
            Assert.True(await WaitUntil(() => session.CurrentDate == B && ChineseBox(editor).Text == "B 原始正文"), "失败恢复后看板再次切日应成功");
        }
        finally
        {
            store.BeforeWriteForTests = null;
            display.Close();
            window.Close();
            editor.Dispose();
            session.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task RealEditor_StopPreparationRequestedDuringSlowNavigation_WaitsThenSealsCommittedNewDayAndKeepsLateInputOut()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var editor = new HomeworkEditorPage(session, host);
        var window = Show(editor);
        using var enteredA = new ManualResetEventSlim(false);
        using var releaseA = new ManualResetEventSlim(false);
        try
        {
            store.BeforeWriteForTests = path =>
            {
                if (path == store.DayPath(A))
                {
                    enteredA.Set();
                    if (!releaseA.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("切日慢盘未被释放");
                }
            };
            var box = ChineseBox(editor);
            const string accepted = "停机与切日交错前已接受的最后编辑";
            box.Text = accepted;
            NamedButton(editor, "后一天").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await Task.Run(() => enteredA.Wait(TimeSpan.FromSeconds(5))));
            Assert.True(session.IsTransitioning);

            var preparing = session.PrepareForStopAsync(CancellationToken.None);
            Assert.True(session.IsStopFrozen);
            Assert.True(box.IsReadOnly);
            Assert.False(NamedButton(editor, "后一天").IsEnabled);
            await Task.Delay(60);
            Assert.False(preparing.IsCompleted, "在途切日尚未结束时不得提前声称停机快照已持久化");
            box.Text = "切日与待停机期间迟到输入";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(accepted, box.Text);

            releaseA.Set();
            var prepared = await preparing.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(ExtensionStopPreparationStatus.Persisted, prepared.Status);
            Assert.True(await WaitUntil(() => session.CurrentDate == B && !session.IsTransitioning));
            Assert.True(await WaitUntil(() => ChineseBox(editor).Text == "B 原始正文"));
            Assert.True(box.IsReadOnly, "停机准备成功后必须保持冻结");
            Assert.False(NamedButton(editor, "后一天").IsEnabled);
            var fresh = new HomeworkStore(root);
            Assert.Equal(accepted, fresh.ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.Equal("B 原始正文", fresh.ReadDay(B, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.Equal(HomeworkDay.Format(B), fresh.ReadSettings().Value!.LastDate);
            Assert.Equal(B, session.CurrentDate);
        }
        finally
        {
            releaseA.Set();
            store.BeforeWriteForTests = null;
            window.Close();
            editor.Dispose();
            session.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task RealEditor_StopPreparation_FlushesUnprocessedVisibleTextBeforeFreezingAndCancelKeepsIt()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var editor = new HomeworkEditorPage(session, host);
        var window = Show(editor);
        try
        {
            var box = ChineseBox(editor);
            const string pending = "停机准备前已显示、TextChanged 尚未派发的最后修改";
            box.Text = pending; // 不 RunJobs：排队的 TextChanged 尚未到达编辑页。
            Assert.Equal("A 原始正文", session.Day.Entry("chinese")!.PlainText);

            var preparing = session.PrepareForStopAsync(CancellationToken.None);

            Assert.True(session.IsStopFrozen);
            Assert.Equal(pending, session.Day.Entry("chinese")!.PlainText);
            Dispatcher.UIThread.RunJobs(); // 冻结后旧 TextChanged 才派发，已交接的可见输入不能再被回滚。
            Assert.Equal(pending, box.Text);
            var prepared = await preparing.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(ExtensionStopPreparationStatus.Persisted, prepared.Status);
            Assert.Equal(pending, new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);

            // 其他参与者否决退出时宿主会撤销本轮准备并解冻幸存实例；刚交接的输入和界面都必须仍是最新内容。
            session.CancelStopPreparation();
            Assert.False(session.IsStopFrozen);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(pending, box.Text);
            Assert.Equal(pending, session.Day.Entry("chinese")!.PlainText);
            Assert.False(box.IsReadOnly);
        }
        finally
        {
            window.Close();
            editor.Dispose();
            session.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task StopPreparation_CancelledDuringSlowNavigation_ReturnsTimedOutAndLeavesCompletingNavigationEditable()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var editor = new HomeworkEditorPage(session, host);
        var window = Show(editor);
        using var enteredA = new ManualResetEventSlim(false);
        using var releaseA = new ManualResetEventSlim(false);
        try
        {
            store.BeforeWriteForTests = path =>
            {
                if (path == store.DayPath(A))
                {
                    enteredA.Set();
                    if (!releaseA.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("切日慢盘未被释放");
                }
            };
            var box = ChineseBox(editor);
            const string accepted = "取消等待停机后仍须保留的已接受输入";
            box.Text = accepted;
            NamedButton(editor, "后一天").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await Task.Run(() => enteredA.Wait(TimeSpan.FromSeconds(5))));
            using var cancellation = new CancellationTokenSource();
            // 取消已在请求前生效，确保本用例验证取消收尾与真实页面解冻，不依赖计时器触发时机。
            cancellation.Cancel();
            var preparing = session.PrepareForStopAsync(cancellation.Token);
            // 慢写仍被夹具阻塞时调用必须立即完成：解冻通知中刷新保存标签不得再卡在磁盘闸门上等待写入超时。
            Assert.True(preparing.IsCompletedSuccessfully, "取消后的超时收尾与UI解冻不应等待慢写释放");
            var prepared = await preparing;
            Assert.Equal(ExtensionStopPreparationStatus.TimedOut, prepared.Status);
            Assert.False(session.IsStopFrozen, "停止准备的等待被取消后必须释放自己的冻结，不能把页面永久锁死");
            Assert.True(session.IsTransitioning, "取消停机准备的等待不得取消已经开始的切日写入");
            Assert.True(box.IsReadOnly, "切日仍在途，编辑应由切日过渡继续保护");

            releaseA.Set();
            Assert.True(await WaitUntil(() => session.CurrentDate == B && !session.IsTransitioning && ChineseBox(editor).Text == "B 原始正文"));
            Assert.False(box.IsReadOnly);
            Assert.True(NamedButton(editor, "后一天").IsEnabled);
            var fresh = new HomeworkStore(root);
            Assert.Equal(accepted, fresh.ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.Equal("B 原始正文", fresh.ReadDay(B, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.Equal(HomeworkDay.Format(B), fresh.ReadSettings().Value!.LastDate);
        }
        finally
        {
            releaseA.Set();
            store.BeforeWriteForTests = null;
            window.Close();
            editor.Dispose();
            session.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task StopPreparation_CancelledWhileAwaitingSlowNavigation_UnfreezesPromptlyAndNeverCancelsTransition()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var editor = new HomeworkEditorPage(session, host);
        var window = Show(editor);
        using var enteredA = new ManualResetEventSlim(false);
        using var releaseA = new ManualResetEventSlim(false);
        try
        {
            store.BeforeWriteForTests = path =>
            {
                if (path == store.DayPath(A))
                {
                    enteredA.Set();
                    if (!releaseA.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("切日慢盘未被释放");
                }
            };
            var box = ChineseBox(editor);
            const string accepted = "等待中取消停机后仍须保留的旧日输入";
            box.Text = accepted;
            NamedButton(editor, "后一天").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await Task.Run(() => enteredA.Wait(TimeSpan.FromSeconds(5))));
            Assert.True(session.IsTransitioning);
            using var cancellation = new CancellationTokenSource();
            var preparing = session.PrepareForStopAsync(cancellation.Token);
            Assert.False(preparing.IsCompleted, "在途切日尚未完成时停机准备应真正处于等待中");
            Assert.True(session.IsStopFrozen);
            Assert.True(box.IsReadOnly);

            cancellation.Cancel();
            Assert.True(await WaitUntil(() => preparing.IsCompleted, 2000), "等待中的准备必须在慢写仍阻塞时响应取消，不得拖到写入完成");
            var prepared = await preparing;
            Assert.Equal(ExtensionStopPreparationStatus.TimedOut, prepared.Status);
            Assert.False(session.IsStopFrozen);
            Assert.True(session.IsTransitioning, "取消准备等待不得取消已经开始且仍阻塞的切日");
            Assert.True(box.IsReadOnly, "切日在途仍由导航过渡保护编辑");

            releaseA.Set();
            Assert.True(await WaitUntil(() => session.CurrentDate == B && !session.IsTransitioning && ChineseBox(editor).Text == "B 原始正文"));
            Assert.False(box.IsReadOnly);
            Assert.True(NamedButton(editor, "后一天").IsEnabled);
            var fresh = new HomeworkStore(root);
            Assert.Equal(accepted, fresh.ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.Equal("B 原始正文", fresh.ReadDay(B, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            Assert.Equal(HomeworkDay.Format(B), fresh.ReadSettings().Value!.LastDate);
        }
        finally
        {
            releaseA.Set();
            store.BeforeWriteForTests = null;
            window.Close();
            editor.Dispose();
            session.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task RealEditor_ConflictOverlay_ShowsReadOnlyDiskAndFullDraft_ExplicitConfirmPersistsOnlyOnClick()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var editor = new HomeworkEditorPage(session, host);
        var window = Show(editor);
        try
        {
            const string externalText = "外部程序改写后的A版本";
            const string localText = "编辑页里尚未保存的本地完整草稿";
            var externalStore = new HomeworkStore(root);
            var externalDay = externalStore.LoadDay(A, new BoardSettings());
            externalDay.Entry("chinese")!.Runs = [new RichRun { Text = externalText, Bold = true, Color = "#E96048" }];
            Assert.True(externalStore.TrySaveDay(externalDay, out var externalError), externalError);
            var originalExternal = File.ReadAllBytes(externalStore.DayPath(A));
            ChineseBox(editor).Text = localText;
            Dispatcher.UIThread.RunJobs();
            await session.SaveAsync();
            var diag = $"phase={session.SaveStatus.Phase} last={session.LastError} err={session.SaveStatus.Error} disk={new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value?.Entry("chinese")?.PlainText} mem={session.Day.Entry("chinese")?.PlainText} box={ChineseBox(editor).Text}";
            Assert.True(await WaitUntil(() => session.HasConflict), $"phase={session.SaveStatus.Phase} last={session.LastError} err={session.SaveStatus.Error}");
            var info = session.Conflict!;
            Assert.NotNull(info.PreservedCopyPath);
            Assert.True(File.Exists(info.PreservedCopyPath));
            var conflictButton = NamedButton(editor, "处理保存冲突…");
            Assert.True(conflictButton.IsVisible);
            Assert.Equal(externalText, new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            // 仅发生冲突和按钮出现：不得自动覆盖，也不得先把草稿另存成正式正文。
            conflictButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var diskView = editor.GetVisualDescendants().OfType<TextBox>()
                .First(control => AutomationProperties.GetName(control) == "外部磁盘内容，只读");
            var draftView = editor.GetVisualDescendants().OfType<TextBox>()
                .First(control => AutomationProperties.GetName(control) == "本地内存草稿，只读");
            Assert.True(diskView.IsReadOnly);
            Assert.True(draftView.IsReadOnly);
            Assert.Equal(info.DiskText, diskView.Text);
            Assert.Contains("SchemaVersion", diskView.Text);
            Assert.Contains("E96048", diskView.Text);
            Assert.Contains(localText, draftView.Text);
            Assert.NotEqual(diskView.Text, draftView.Text);
            Assert.Equal(externalText, new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);

            var confirm = NamedButton(editor, "确认用草稿覆盖");
            Assert.True(confirm.IsEnabled);
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await WaitUntil(() => !session.HasConflict && new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value?.Entry("chinese")?.PlainText == localText), session.LastError + " / " + session.SaveStatus.Error);
            Assert.True(await WaitUntil(() => editor.GetVisualDescendants().All(visual => !ReferenceEquals(visual, draftView))), "确认保存完成后只读对照应从编辑页视觉树卸下，恢复真实编辑页");
            Assert.Equal(localText, ChineseBox(editor).Text);
            Assert.False(ChineseBox(editor).IsReadOnly);
            Assert.True(File.Exists(info.PreservedCopyPath));
            Assert.Equal(originalExternal, File.ReadAllBytes(info.PreservedCopyPath!));
        }
        finally
        {
            window.Close();
            editor.Dispose();
            session.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task RealEditor_ConflictOverlay_ClickDiscardAndReload_RestoresExternalVersionWithoutWritingDisk()
    {
        var (store, session) = CreateSession();
        using var host = new HomeworkBoardWindowHost(session);
        var editor = new HomeworkEditorPage(session, host);
        var window = Show(editor);
        try
        {
            const string externalText = "外部程序保存并应被重载显示的正文";
            const string localText = "点击明确放弃前必须仍留在内存的本地草稿";
            var externalStore = new HomeworkStore(root);
            var externalDay = externalStore.LoadDay(A, new BoardSettings());
            externalDay.Entry("chinese")!.Runs = [new RichRun { Text = externalText, Highlight = "#10405A" }];
            Assert.True(externalStore.TrySaveDay(externalDay, out var externalError), externalError);
            var originalExternal = File.ReadAllBytes(externalStore.DayPath(A));
            ChineseBox(editor).Text = localText;
            Dispatcher.UIThread.RunJobs();
            await session.SaveAsync();
            Assert.True(await WaitUntil(() => session.HasConflict));
            var info = session.Conflict!;
            NamedButton(editor, "处理保存冲突…").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var draftView = editor.GetVisualDescendants().OfType<TextBox>()
                .First(control => AutomationProperties.GetName(control) == "本地内存草稿，只读");
            Assert.True(draftView.IsReadOnly);
            Assert.Contains(localText, draftView.Text);
            // 只打开对照不会放弃草稿；明确点击放弃并重载才回到外部版本。
            Assert.Equal(localText, ChineseBox(editor).Text);
            Assert.Equal(originalExternal, File.ReadAllBytes(externalStore.DayPath(A)));
            // 无可用文件选择器的环境点击另存：不得误当成功、清冲突或改正式字节；按钮应恢复可再次操作。
            var saveDraft = NamedButton(editor, "另存本地草稿…");
            saveDraft.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(session.HasConflict);
            Assert.Equal(localText, ChineseBox(editor).Text);
            Assert.Equal(originalExternal, File.ReadAllBytes(externalStore.DayPath(A)));
            Assert.Equal(originalExternal, File.ReadAllBytes(info.PreservedCopyPath!));
            Assert.True(saveDraft.IsEnabled);
            Assert.Contains(localText, draftView.Text);
            var reload = NamedButton(editor, "放弃草稿并重载外部");
            Assert.True(reload.IsEnabled);
            reload.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(await WaitUntil(() => !session.HasConflict && !session.IsTransitioning && ChineseBox(editor).Text == externalText), session.LastError + " / " + session.SaveStatus.Error);
            Assert.True(await WaitUntil(() => editor.GetVisualDescendants().All(visual => !ReferenceEquals(visual, draftView))), "重载完成后冲突对照应退出");
            Assert.False(ChineseBox(editor).IsReadOnly);
            Assert.Equal(externalText, session.Day.Entry("chinese")!.PlainText);
            Assert.Equal(originalExternal, File.ReadAllBytes(externalStore.DayPath(A)));
            Assert.Equal(externalText, new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value!.Entry("chinese")!.PlainText);
            ChineseBox(editor).Text = "重载外部后继续正常编辑";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("重载外部后继续正常编辑", session.Day.Entry("chinese")!.PlainText);
            await session.SaveAsync();
            Assert.True(await WaitUntil(() => new HomeworkStore(root).ReadDay(A, new BoardSettings()).Value?.Entry("chinese")?.PlainText == "重载外部后继续正常编辑"), $"phase={session.SaveStatus.Phase} error={session.LastError} conflict={session.HasConflict}");
        }
        finally
        {
            window.Close();
            editor.Dispose();
            session.Dispose();
        }
    }

    private static string bufferText(HomeworkBoardSession session) => session.Day.Entry("chinese")?.PlainText ?? string.Empty;

    private sealed class SilentLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
