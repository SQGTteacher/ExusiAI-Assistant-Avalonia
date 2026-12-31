using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ExusiAI.Plugin.RollCall;

[assembly: AvaloniaTestApplication(typeof(ExusiAI.Extension.Runtime.Tests.RollCallHeadlessApp))]

namespace ExusiAI.Extension.Runtime.Tests;

public sealed class RollCallHeadlessApplication : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
    }
}

public static class RollCallHeadlessApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<RollCallHeadlessApplication>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class RollCallUiTests
{
    [Fact]
    public void LayoutPolicyUsesAvailableSizeAndChoosesCompactForExtremelyShortContent()
    {
        Assert.Equal(RollCallLayoutMode.Wide, RollCallPage.ChooseLayout(new Size(1252, 700)));
        Assert.Equal(RollCallLayoutMode.Stacked, RollCallPage.ChooseLayout(new Size(700, 700)));
        Assert.Equal(RollCallLayoutMode.Stacked, RollCallPage.ChooseLayout(new Size(1252, 500)));
        Assert.Equal(RollCallLayoutMode.Compact, RollCallPage.ChooseLayout(new Size(512, 440)));
        Assert.Equal(RollCallLayoutMode.Compact, RollCallPage.ChooseLayout(new Size(400, 700)));
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(100)]
    [InlineData(500)]
    public async Task WideLayoutKeepsRosterInsideFiniteViewportAndReachesTheLastItem(int count)
    {
        var page = new RollCallPage(new TestRollCallStore(RollCallSnapshot(count)));
        var window = Show(page, 1252, 720);
        try
        {
            await page.Initialization;
            Pump(window);
            Assert.Equal(RollCallLayoutMode.Wide, page.LayoutMode);
            Assert.True(page.Roster.Bounds.Height > 0);
            Assert.True(page.Roster.Bounds.Height < page.Bounds.Height);
            var scroll = page.Roster.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            Assert.NotNull(scroll);
            Assert.True(scroll!.Viewport.Height > 0);
            Assert.True(double.IsFinite(scroll.Extent.Height));
            Assert.True(scroll.Viewport.Height <= page.Bounds.Height);
            if (count >= 30)
            {
                Assert.True(scroll.Extent.Height > scroll.Viewport.Height, "long roster must overflow its own finite viewport");
                scroll.ScrollToEnd();
                Pump(window);
                Assert.True(scroll.Offset.Y > 0);
                Assert.True(scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 1.0);
            }
            if (count == 500)
            {
                var realized = page.Roster.GetVisualDescendants().OfType<ListBoxItem>().Count();
                Assert.InRange(realized, 1, 120);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(700, 700, 1)]
    [InlineData(1252, 500, 1)]
    [InlineData(512, 440, 0)]
    [InlineData(400, 700, 0)]
    public async Task NarrowOrShortLayoutStillGivesRosterAFiniteVisibleViewport(double width, double height, int expectedCode)
    {
        var page = new RollCallPage(new TestRollCallStore(RollCallSnapshot(30)));
        var window = Show(page, width, height);
        try
        {
            var expected = (RollCallLayoutMode)expectedCode;
            await page.Initialization;
            Pump(window);
            Assert.Equal(expected, page.LayoutMode);
            if (expected == RollCallLayoutMode.Compact)
            {
                Assert.False(page.Roster.IsEffectivelyVisible);
                page.RosterTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(window);
            }
            Assert.True(page.Roster.IsEffectivelyVisible);
            Assert.True(page.Roster.Bounds.Height > 0);
            Assert.True(page.Roster.Bounds.Height < page.Bounds.Height);
            var scroll = page.Roster.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            Assert.NotNull(scroll);
            Assert.True(scroll!.Viewport.Height > 0);
            Assert.Equal(30, page.Roster.ItemCount);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowsingAnotherRowNeverChangesTheCurrentStudentOrAbsentTarget()
    {
        var store = new TestRollCallStore(RollCallSnapshot(3));
        var page = new RollCallPage(store);
        var window = Show(page, 1252, 720);
        try
        {
            await page.Initialization;
            Pump(window);
            await page.DrawAsync();
            Pump(window);
            var current = page.Session.Current!;
            var selectedIndex = page.Session.Students.ToList().FindIndex(student => student.Key != current.Key);
            var browsedKey = page.Session.Students[selectedIndex].Key;
            page.Roster.SelectedIndex = selectedIndex;
            Pump(window);
            Assert.Equal(current.Name, page.CurrentNameText.Text);
            Assert.Equal(current.Key, page.Session.Current!.Key);
            Assert.Equal(browsedKey, ((RollCallRow)page.Roster.SelectedItem!).Key);

            await page.MarkAbsentAsync();
            Pump(window);
            Assert.Equal(RollCallStatus.Absent, page.Session.Students.Single(student => student.Key == current.Key).Status);
            Assert.Equal(RollCallStatus.Pending, page.Session.Students.Single(student => student.Key == browsedKey).Status);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ProgressAndCompletionUseProcessedCalledAbsentAndPendingCounts()
    {
        var page = new RollCallPage(new TestRollCallStore(RollCallSnapshot(3)));
        var window = Show(page, 1252, 720);
        try
        {
            await page.Initialization;
            Pump(window);
            Assert.Equal("已处理 0/3 · 已点到 0 · 缺席 0 · 待点名 3", page.Progress.Text);
            await page.DrawAsync();
            await page.MarkAbsentAsync();
            Pump(window);
            Assert.Equal("已处理 1/3 · 已点到 0 · 缺席 1 · 待点名 2", page.Progress.Text);
            Assert.Equal(RollCallStatus.Absent, page.Session.Current!.Status);
            Assert.False(page.Absent.IsEnabled);
            await page.DrawAsync();
            await page.DrawAsync();
            Pump(window);
            Assert.Equal("本轮已完成", page.CurrentNameText.Text);
            Assert.Equal("开始新一轮", page.Draw.Content);
            Assert.True(page.Draw.IsEnabled);
            Assert.True(page.Undo.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DoubleDrawWhileFirstSaveIsPendingIsIgnoredAndButtonsStayDisabled()
    {
        var gate = new TaskCompletionSource<RollCallSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveCalls = 0;
        var store = new TestRollCallStore(RollCallSnapshot(3))
        {
            SaveHandler = (_, _) =>
            {
                Interlocked.Increment(ref saveCalls);
                return gate.Task;
            }
        };
        var page = new RollCallPage(store);
        var window = Show(page, 1252, 720);
        try
        {
            await page.Initialization;
            Pump(window);
            var first = page.DrawAsync();
            Assert.True(page.IsBusy);
            Assert.False(page.Draw.IsEnabled);
            Assert.False(page.Import.IsEnabled);
            var second = page.DrawAsync();
            Assert.True(second.IsCompleted);
            await second;
            Assert.Single(page.Session.Events);
            Assert.Equal(1, saveCalls);
            gate.SetResult(RollCallSaveResult.Saved());
            await first;
            Pump(window);
            Assert.False(page.IsBusy);
            Assert.Single(page.Session.Events);
            Assert.Equal(1, saveCalls);
            Assert.True(page.Draw.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SaveFailureIsNotOverwrittenByLaterSuccessTextAndClearsAfterPrimarySuccess()
    {
        var store = new TestRollCallStore(RollCallSnapshot(1)) { SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Failed("磁盘只读")) };
        var page = new RollCallPage(store);
        var window = Show(page, 1252, 720);
        try
        {
            await page.Initialization;
            Pump(window);
            await page.DrawAsync();
            Pump(window);
            Assert.Equal(RollCallStatus.Called, page.Session.Current!.Status);
            Assert.Contains("保存失败", page.Status.Text);
            Assert.True(page.PersistenceStatus.IsVisible);
            Assert.Contains("磁盘只读", page.PersistenceStatus.Text);
            store.SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Saved());
            await page.UndoAsync();
            Pump(window);
            Assert.False(page.PersistenceStatus.IsVisible);
            Assert.Contains("已撤销", page.Status.Text);
            Assert.Null(page.Session.Current);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SaveCleanupWarningRemainsVisible()
    {
        var store = new TestRollCallStore(RollCallSnapshot(1)) { SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Saved("旧恢复副本与当前存档不属于同一修订谱系，已另存为 session.unselected-x.json，未自动采用。")) };
        var page = new RollCallPage(store);
        var window = Show(page, 1252, 720);
        try
        {
            await page.Initialization;
            Pump(window);
            await page.DrawAsync();
            Pump(window);
            Assert.True(page.PersistenceStatus.IsVisible);
            Assert.Contains("旧恢复副本", page.PersistenceStatus.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task LoadingGateBlocksCommandsUntilSnapshotIsApplied()
    {
        var gate = new TaskCompletionSource<RollCallLoadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new TestRollCallStore { LoadGate = gate };
        var page = new RollCallPage(store);
        var window = Show(page, 1252, 720);
        try
        {
            Assert.False(page.DataLoaded);
            Assert.True(page.IsBusy);
            Assert.False(page.Import.IsEnabled);
            Assert.False(page.Draw.IsEnabled);
            await page.DrawAsync();
            Assert.Empty(page.Session.Events);
            gate.SetResult(new RollCallLoadResult(RollCallSnapshot(3), null));
            await page.Initialization;
            Pump(window);
            Assert.True(page.DataLoaded);
            Assert.False(page.IsBusy);
            Assert.Equal(3, page.Session.Students.Count);
            Assert.True(page.Import.IsEnabled);
            Assert.True(page.Draw.IsEnabled);
            Assert.Empty(page.Session.Events);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ResetRequiresConfirmationAndCancelLeavesRoundUntouched()
    {
        var page = new RollCallPage(new TestRollCallStore(RollCallSnapshot(3)));
        var window = Show(page, 1252, 720);
        try
        {
            await page.Initialization;
            Pump(window);
            await page.DrawAsync();
            var key = page.Session.Current!.Key;
            page.RequestResetConfirmation();
            Assert.Equal(RollCallConfirmation.ResetRound, page.PendingConfirmation);
            Assert.True(page.ConfirmationPanel.IsVisible);
            Assert.False(page.Draw.IsEnabled);
            page.CancelConfirmation();
            Assert.Equal(RollCallConfirmation.None, page.PendingConfirmation);
            Assert.False(page.ConfirmationPanel.IsVisible);
            Assert.Equal(RollCallStatus.Called, page.Session.Students.Single(student => student.Key == key).Status);
            Assert.True(page.DataLoaded);

            page.RequestResetConfirmation();
            await page.ConfirmAsync();
            Pump(window);
            Assert.Equal(RollCallStatus.Pending, page.Session.Students.Single(student => student.Key == key).Status);
            Assert.Empty(page.Session.Events);
            Assert.Null(page.Session.Current);
            Assert.Equal(RollCallConfirmation.None, page.PendingConfirmation);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplacingRosterNeedsConfirmationAndFailedSaveKeepsOldRoster()
    {
        var store = new TestRollCallStore(RollCallSnapshot(2));
        var page = new RollCallPage(store);
        var window = Show(page, 1252, 720);
        try
        {
            await page.Initialization;
            Pump(window);
            await page.DrawAsync();
            var old = page.Session.Students.Select(student => student.Name).ToArray();
            var replacement = new[] { new RosterEntry("新甲"), new RosterEntry("新乙"), new RosterEntry("新丙") };
            await page.StageRosterAsync(replacement);
            Assert.Equal(RollCallConfirmation.ReplaceRoster, page.PendingConfirmation);
            Assert.Equal(old, page.Session.Students.Select(student => student.Name).ToArray());
            page.CancelConfirmation();
            Assert.Equal(old, page.Session.Students.Select(student => student.Name).ToArray());

            await page.StageRosterAsync(replacement);
            await page.ConfirmAsync();
            Pump(window);
            Assert.Equal(replacement.Select(entry => entry.Name), page.Session.Students.Select(student => student.Name));
            Assert.Equal(RollCallConfirmation.None, page.PendingConfirmation);

            store.SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Failed("不可写"));
            await page.StageRosterAsync(new[] { new RosterEntry("不应覆盖") });
            await page.ConfirmAsync();
            Pump(window);
            Assert.Equal(replacement.Select(entry => entry.Name), page.Session.Students.Select(student => student.Name));
            Assert.True(page.PersistenceStatus.IsVisible);
            Assert.Contains("保留原名单", page.Status.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CompactDrawViewScrollsItsActionsIntoReachAndThemeChangeRepaintsStage()
    {
        var page = new RollCallPage(new TestRollCallStore(RollCallSnapshot(3)));
        var window = Show(page, 512, 440);
        try
        {
            await page.Initialization;
            Pump(window);
            Assert.Equal(RollCallLayoutMode.Compact, page.LayoutMode);
            Assert.True(page.DrawScroller.Extent.Height > page.DrawScroller.Viewport.Height);
            page.DrawScroller.ScrollToEnd();
            Pump(window);
            Assert.True(page.DrawScroller.Offset.Y + page.DrawScroller.Viewport.Height >= page.DrawScroller.Extent.Height - 1.0);

            var lightStage = ((SolidColorBrush)page.Stage.Background!).Color;
            window.RequestedThemeVariant = ThemeVariant.Dark;
            Pump(window);
            var darkStage = ((SolidColorBrush)page.Stage.Background!).Color;
            Assert.NotEqual(lightStage, darkStage);
            Assert.Equal(RollCallTheme.For(ThemeVariant.Dark).Stage, darkStage);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CurrentAbsentActionIsLabelledWithTheDrawnStudent()
    {
        var page = new RollCallPage(new TestRollCallStore(RollCallSnapshot(2)));
        var window = Show(page, 1252, 720);
        try
        {
            await page.Initialization;
            await page.DrawAsync();
            Pump(window);
            Assert.Contains(page.Session.Current!.Name, AutomationProperties.GetName(page.Absent));
            Assert.Contains(page.Session.Current.Name, AutomationProperties.GetName(page.Undo));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CompactEmptyRosterOpensImportAndCleanupWarningSwitchesToVisibleDrawNotice()
    {
        var store = new TestRollCallStore();
        var page = new RollCallPage(store);
        var window = Show(page, 512, 440);
        try
        {
            await page.Initialization;
            Pump(window);
            Assert.Equal(RollCallLayoutMode.Compact, page.LayoutMode);
            Assert.True(page.Roster.IsEffectivelyVisible);
            Assert.False(page.DrawScroller.IsEffectivelyVisible);

            store.SaveHandler = (_, _) => Task.FromResult(RollCallSaveResult.Saved("旧恢复副本与当前存档不属于同一修订谱系，已另存为 session.unselected-x.json，未自动采用。"));
            await page.StageRosterAsync(new[] { new RosterEntry("新甲") });
            Pump(window);
            Assert.True(page.PersistenceStatus.IsVisible);
            Assert.Contains("旧恢复副本", page.PersistenceStatus.Text);
            Assert.True(page.DrawScroller.IsEffectivelyVisible);
            Assert.False(page.Roster.IsEffectivelyVisible);
            page.RosterTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(window);
            Assert.True(page.Roster.IsEffectivelyVisible);
            Assert.True(page.RosterPersistenceStatus.IsEffectivelyVisible);
            Assert.Contains("旧恢复副本", page.RosterPersistenceStatus.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RecreatedPageSharesCoordinatorStateAndSingleSaveQueue()
    {
        var store = new TestRollCallStore(RollCallSnapshot(2));
        var coordinator = new RollCallCoordinator(store);
        var firstPage = new RollCallPage(coordinator);
        var firstWindow = Show(firstPage, 1252, 720);
        Window? secondWindow = null;
        try
        {
            await firstPage.Initialization;
            Pump(firstWindow);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource<RollCallSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            store.SaveHandler = async (_, _) => { entered.TrySetResult(); return await gate.Task; };
            var draw = firstPage.DrawAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var drawnName = coordinator.Session.Current!.Name;

            // 模拟 LRU 淘汰：宿主释放旧页，随后同一插件实例重建新页。
            firstWindow.Content = null;
            firstPage.Dispose();
            firstWindow.Close();
            var secondPage = new RollCallPage(coordinator);
            secondWindow = Show(secondPage, 1252, 720);
            await secondPage.Initialization;
            Pump(secondWindow);

            Assert.Equal(drawnName, secondPage.Session.Current!.Name);
            Assert.Single(secondPage.Session.Events);
            var absent = secondPage.MarkAbsentAsync();
            await Task.Delay(50);
            Assert.False(absent.IsCompleted);
            Assert.Equal(RollCallStatus.Called, coordinator.Session.Current!.Status);

            gate.SetResult(RollCallSaveResult.Saved());
            await draw;
            await absent;
            Pump(secondWindow);
            Assert.Equal(RollCallStatus.Absent, coordinator.Session.Current!.Status);
            Assert.Equal(2, coordinator.PersistedRevision);
            Assert.False(coordinator.HasUnsavedChanges);
        }
        finally
        {
            secondWindow?.Close();
        }
    }

    [AvaloniaFact]
    public async Task ConflictingCandidatesShowChoiceButtonsAndDisableEditingUntilChosen()
    {
        var legacyPrimary = RollCallSnapshot(1);
        var otherSession = new RollCallSession([new("恢复甲"), new("恢复乙")]);
        otherSession.DrawNext();
        var legacyRecovery = otherSession.Snapshot();
        var store = new TestRollCallStore
        {
            LoadResult = new RollCallLoadResult(null, "发现多份无法判定先后的名单存档，请选择要恢复的一份。")
            {
                Status = RollCallLoadStatus.NeedsChoice,
                Candidates =
                [
                    new(RollCallCandidateSource.Primary, legacyPrimary, "", 0, true),
                    new(RollCallCandidateSource.RecoveryCopy, legacyRecovery, "", 0, true),
                ],
            },
        };
        var page = new RollCallPage(store);
        var window = Show(page, 1252, 720);
        try
        {
            await page.Initialization;
            Pump(window);

            Assert.True(page.RecoveryVisible);
            Assert.Equal(2, page.RecoveryChoices.Children.Count);
            Assert.All(page.RecoveryChoices.Children.OfType<Button>(), button => Assert.True(button.IsEnabled));
            Assert.False(page.Draw.IsEnabled);
            Assert.False(page.Import.IsEnabled);
            Assert.False(page.Paste.IsEnabled);
            Assert.Empty(page.Session.Students);
        }
        finally
        {
            window.Close();
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothPalettesMeetNormalTextContrastOnTheirOwnSemanticBackgrounds(bool dark)
    {
        var p = RollCallTheme.For(dark ? ThemeVariant.Dark : ThemeVariant.Light);
        Assert.True(Contrast(p.TextPrimary, p.Stage) >= 4.5);
        Assert.True(Contrast(p.TextSecondary, p.Stage) >= 4.5);
        Assert.True(Contrast(p.TextSecondary, p.SurfaceAlt) >= 4.5);
        Assert.True(Contrast(p.OnAccent, p.Accent) >= 4.5);
        Assert.True(Contrast(p.Success, p.CurrentRow) >= 4.5);
        Assert.True(Contrast(p.Danger, p.CurrentRow) >= 4.5);
        Assert.True(Contrast(p.Danger, p.SurfaceAlt) >= 4.5);
        Assert.True(Contrast(p.Warning, p.SurfaceAlt) >= 4.5);
    }

    private static Window Show(RollCallPage page, double width, double height)
    {
        var window = new Window { Width = width, Height = height, RequestedThemeVariant = ThemeVariant.Light, Content = page };
        window.Show();
        Pump(window);
        return window;
    }

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
        Dispatcher.UIThread.RunJobs();
    }

    private static double Contrast(Color a, Color b)
    {
        static double Channel(byte value)
        {
            var s = value / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var first = Luminance(a);
        var second = Luminance(b);
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }

    private static RollCallSnapshot RollCallSnapshot(int count)
    {
        var session = new RollCallSession(Enumerable.Range(1, count).Select(index =>
            new RosterEntry("学生" + index.ToString("000"), "S" + index.ToString("000"), "高一（1）班")));
        return session.Snapshot();
    }

    private sealed class TestRollCallStore : IRollCallStore
    {
        public TestRollCallStore(RollCallSnapshot? snapshot = null)
        {
            LoadResult = snapshot is null ? RollCallLoadResult.Empty : RollCallLoadResult.Loaded(snapshot);
        }

        public RollCallLoadResult LoadResult { get; set; }
        public TaskCompletionSource<RollCallLoadResult>? LoadGate { get; set; }
        public Func<RollCallSnapshot, CancellationToken, Task<RollCallSaveResult>>? SaveHandler { get; set; }

        public Task<RollCallLoadResult> LoadAsync(CancellationToken cancellationToken = default)
            => LoadGate?.Task ?? Task.FromResult(LoadResult);

        public async Task<RollCallSaveResult> SaveAsync(RollCallSnapshot snapshot, CancellationToken cancellationToken = default)
            => SaveHandler is null ? RollCallSaveResult.Saved() : await SaveHandler(snapshot, cancellationToken);

        public Task<string?> PreserveExistingFilesAsync(bool includeRecoveryCopies, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);
    }
}
