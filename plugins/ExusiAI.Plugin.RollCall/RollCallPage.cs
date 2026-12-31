using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;

namespace ExusiAI.Plugin.RollCall;

internal enum RollCallLayoutMode { Compact, Stacked, Wide }
internal enum RollCallConfirmation { None, ResetRound, ReplaceRoster }
internal enum RollCallNoticeKind { None, Warning, Error }

/// <summary>课堂点名页。状态变更、单飞保存与所有可访问反馈集中在页面层。</summary>
internal sealed class RollCallPage : UserControl, IDisposable
{
    private const double WideMinWidth = 840;
    private const double WideMinHeight = 560;
    private const double CompactMinWidth = 460;
    private const double CompactMinHeight = 480;

    private readonly RollCallCoordinator coordinator;
    private readonly Task initialization;
    private readonly ObservableCollection<RollCallRow> rowItems = new();
    private RollCallPalette palette = RollCallTheme.For(ThemeVariant.Light);
    private RollCallLayoutMode layoutMode = RollCallLayoutMode.Wide;
    private RollCallConfirmation pendingConfirmation;
    private RollCallNoticeKind persistenceKind;
    private IReadOnlyList<RosterEntry>? pendingRoster;
    private Control? confirmationReturnFocus;
    private Size lastSize = new(1024, 700);
    private bool compactShowsRoster;
    private bool compactViewWasChosen;
    private bool dataLoaded;
    private bool isBusy = true;
    private bool updatingRoster;
    private bool statusIsError;
    private bool disposed;
    private StackPanel recoveryPanel = null!;
    private TextBlock recoveryText = null!;
    private StackPanel recoveryChoices = null!;
    private Button retryLoadButton = null!;
    private Button ignoreCorruptButton = null!;
    private Button retrySaveButton = null!;

    private Grid pageRoot = null!;
    private Grid rosterPanel = null!;
    private StackPanel drawPanel = null!;
    private ScrollViewer drawScroller = null!;
    private StackPanel compactSwitch = null!;
    private ListBox roster = null!;
    private TextBlock currentName = null!;
    private TextBlock currentDetail = null!;
    private TextBlock progressText = null!;
    private TextBlock statusText = null!;
    private TextBlock persistText = null!;
    private TextBlock rosterPersistText = null!;
    private TextBlock helpText = null!;
    private TextBlock emptyHint = null!;
    private TextBlock targetHint = null!;
    private TextBlock stageTitle = null!;
    private TextBlock rosterTitle = null!;
    private TextBlock browseDetail = null!;
    private TextBlock confirmText = null!;
    private Border stage = null!;
    private Border confirmPanel = null!;
    private Button drawButton = null!;
    private Button absentButton = null!;
    private Button undoButton = null!;
    private Button moreButton = null!;
    private Button importButton = null!;
    private Button pasteButton = null!;
    private Button confirmButton = null!;
    private Button cancelButton = null!;
    private Button drawTab = null!;
    private Button rosterTab = null!;
    private MenuItem resetMenuItem = null!;

    private RollCallSession session => coordinator.Session;

    public RollCallPage() : this(new RollCallCoordinator(RollCallStore.Default))
    {
    }

    internal RollCallPage(IRollCallStore store) : this(new RollCallCoordinator(store))
    {
    }

    internal RollCallPage(RollCallCoordinator coordinator)
    {
        this.coordinator = coordinator;
        Content = BuildLayout();
        palette = RollCallTheme.For(ActualThemeVariant);
        SizeChanged += OnPageSizeChanged;
        ActualThemeVariantChanged += (_, _) =>
        {
            palette = RollCallTheme.For(ActualThemeVariant);
            ApplyTheme();
            Refresh(forceRows: true);
        };
        ApplyTheme();
        ApplyLayout();
        Refresh();
        initialization = InitializeAsync();
    }

    internal Task Initialization => initialization;
    internal RollCallSession Session => session;
    internal RollCallCoordinator Coordinator => coordinator;
    internal RollCallLayoutMode LayoutMode => layoutMode;
    internal RollCallConfirmation PendingConfirmation => pendingConfirmation;
    internal bool IsBusy => isBusy;
    internal bool DataLoaded => dataLoaded;
    internal TextBlock CurrentNameText => currentName;
    internal TextBlock Progress => progressText;
    internal TextBlock Status => statusText;
    internal TextBlock PersistenceStatus => persistText;
    internal TextBlock RosterPersistenceStatus => rosterPersistText;
    internal Button Draw => drawButton;
    internal Button Absent => absentButton;
    internal Button Undo => undoButton;
    internal Button Import => importButton;
    internal Button Paste => pasteButton;
    internal Button Confirm => confirmButton;
    internal Button Cancel => cancelButton;
    internal Button RetryLoad => retryLoadButton;
    internal Button IgnoreCorrupt => ignoreCorruptButton;
    internal Button RetrySave => retrySaveButton;
    internal StackPanel RecoveryChoices => recoveryChoices;
    internal bool RecoveryVisible => recoveryPanel.IsVisible;
    internal Button DrawTab => drawTab;
    internal Button RosterTab => rosterTab;
    internal ListBox Roster => roster;
    internal ScrollViewer DrawScroller => drawScroller;
    internal Border ConfirmationPanel => confirmPanel;
    internal Border Stage => stage;

    private Control BuildLayout()
    {
        pageRoot = new Grid { Name = "RollCallRoot" };

        drawButton = new Button
        {
            Name = "DrawButton",
            Content = "抽取下一位",
            MinHeight = 44,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            FontSize = 16,
            FontWeight = FontWeight.SemiBold
        };
        drawButton.Classes.Add("accent");
        AutomationProperties.SetName(drawButton, "抽取下一位");
        drawButton.Click += async (_, _) => await DrawAsync();

        absentButton = new Button { Name = "AbsentButton", Content = "标记缺席", MinHeight = 36 };
        undoButton = new Button { Name = "UndoButton", Content = "撤销本次", MinHeight = 36 };
        moreButton = new Button { Name = "MoreButton", Content = "更多…", MinHeight = 36 };
        absentButton.Click += async (_, _) => await MarkAbsentAsync();
        undoButton.Click += async (_, _) => await UndoAsync();
        AutomationProperties.SetName(moreButton, "更多操作");
        resetMenuItem = new MenuItem { Header = "重置本轮…" };
        resetMenuItem.Click += (_, _) => RequestResetConfirmation();
        AutomationProperties.SetName(resetMenuItem, "重置本轮，需要确认");
        var moreFlyout = new MenuFlyout();
        moreFlyout.Items.Add(resetMenuItem);
        moreButton.Flyout = moreFlyout;

        var actions = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8 };
        actions.Children.Add(absentButton);
        actions.Children.Add(undoButton);
        actions.Children.Add(moreButton);

        currentName = new TextBlock
        {
            Name = "CurrentName",
            FontSize = 48,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        currentDetail = new TextBlock
        {
            Name = "CurrentDetail",
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        stageTitle = new TextBlock
        {
            Name = "StageTitle",
            Text = "本次抽取",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var stageBody = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        stageBody.Children.Add(stageTitle);
        stageBody.Children.Add(currentName);
        stageBody.Children.Add(currentDetail);
        stage = new Border
        {
            Name = "ResultStage",
            MinHeight = 220,
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Child = stageBody
        };
        AutomationProperties.SetName(stage, "本次抽取结果");

        progressText = new TextBlock { Name = "ProgressText", FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        helpText = new TextBlock
        {
            Name = "HelpText",
            Text = "本轮不重复，名单仅保存在本机。",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };
        ToolTip.SetTip(helpText, "每次抽取使用操作系统加密随机数（CSPRNG），只在本轮待点名同学中选择，不会重复。");
        emptyHint = new TextBlock
        {
            Name = "EmptyHint",
            Text = "尚未导入名单。请使用“导入名单”或“从剪贴板导入”选择 CSV、TXT、XLSX。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13
        };
        targetHint = new TextBlock { Name = "TargetHint", TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        statusText = new TextBlock { Name = "StatusText", TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        persistText = new TextBlock { Name = "PersistenceStatus", TextWrapping = TextWrapping.Wrap, FontSize = 13, IsVisible = false };

        recoveryText = new TextBlock { Name = "RecoveryText", TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        retryLoadButton = new Button { Name = "RetryLoadButton", Content = "重新读取", MinHeight = 36 };
        ignoreCorruptButton = new Button { Name = "IgnoreCorruptButton", Content = "保留损坏文件并新建名单", MinHeight = 36 };
        retrySaveButton = new Button { Name = "RetrySaveButton", Content = "重试保存", MinHeight = 36 };
        retryLoadButton.Click += async (_, _) => await RetryLoadAsync();
        ignoreCorruptButton.Click += async (_, _) => await IgnoreCorruptAsync();
        retrySaveButton.Click += async (_, _) => await RetrySaveAsync();
        var recoveryButtons = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8 };
        recoveryButtons.Children.Add(retryLoadButton);
        recoveryButtons.Children.Add(ignoreCorruptButton);
        recoveryButtons.Children.Add(retrySaveButton);
        recoveryChoices = new StackPanel { Spacing = 6 };
        recoveryPanel = new StackPanel { Name = "RecoveryPanel", Spacing = 8, IsVisible = false };
        recoveryPanel.Children.Add(recoveryText);
        recoveryPanel.Children.Add(recoveryChoices);
        recoveryPanel.Children.Add(recoveryButtons);

        confirmText = new TextBlock { Name = "ConfirmationText", TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        confirmButton = new Button { Name = "ConfirmButton", Content = "确认", MinHeight = 36 };
        cancelButton = new Button { Name = "CancelButton", Content = "取消", MinHeight = 36 };
        confirmButton.Classes.Add("accent");
        confirmButton.Click += async (_, _) => await ConfirmAsync();
        cancelButton.Click += (_, _) => CancelConfirmation();
        var confirmActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        confirmActions.Children.Add(confirmButton);
        confirmActions.Children.Add(cancelButton);
        var confirmationBody = new StackPanel { Spacing = 8 };
        confirmationBody.Children.Add(confirmText);
        confirmationBody.Children.Add(confirmActions);
        confirmPanel = new Border
        {
            Name = "ConfirmationPanel",
            IsVisible = false,
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = confirmationBody
        };

        drawPanel = new StackPanel { Spacing = 12 };
        var pageTitle = new TextBlock { Name = "PageTitle", Text = "课堂点名", FontSize = 24, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        drawPanel.Children.Add(pageTitle);
        drawPanel.Children.Add(helpText);
        drawPanel.Children.Add(progressText);
        drawPanel.Children.Add(emptyHint);
        drawPanel.Children.Add(stage);
        drawPanel.Children.Add(targetHint);
        drawPanel.Children.Add(drawButton);
        drawPanel.Children.Add(actions);
        drawPanel.Children.Add(confirmPanel);
        drawPanel.Children.Add(statusText);
        drawPanel.Children.Add(persistText);
        drawPanel.Children.Add(recoveryPanel);

        drawScroller = new ScrollViewer
        {
            Name = "DrawScroller",
            Content = drawPanel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };

        drawTab = new Button { Name = "DrawTab", Content = "点名", MinHeight = 36 };
        rosterTab = new Button { Name = "RosterTab", Content = "名单", MinHeight = 36 };
        drawTab.Click += (_, _) => ShowCompactDraw();
        rosterTab.Click += (_, _) => ShowCompactRoster();
        compactSwitch = new StackPanel { Name = "CompactSwitch", Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
        compactSwitch.Children.Add(drawTab);
        compactSwitch.Children.Add(rosterTab);

        rosterTitle = new TextBlock { Name = "RosterTitle", Text = "名单", FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        browseDetail = new TextBlock { Name = "BrowseDetail", TextWrapping = TextWrapping.Wrap, FontSize = 12, IsVisible = false };
        var rosterHeader = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 8) };
        rosterHeader.Children.Add(rosterTitle);
        rosterHeader.Children.Add(browseDetail);
        rosterPersistText = new TextBlock { Name = "RosterPersistenceStatus", TextWrapping = TextWrapping.Wrap, FontSize = 12, IsVisible = false };
        rosterHeader.Children.Add(rosterPersistText);

        importButton = new Button { Name = "ImportButton", Content = "导入名单…", MinHeight = 36 };
        pasteButton = new Button { Name = "PasteButton", Content = "从剪贴板导入", MinHeight = 36 };
        AutomationProperties.SetName(importButton, "导入名单，支持 CSV、TXT、XLSX");
        AutomationProperties.SetName(pasteButton, "从剪贴板导入名单");
        importButton.Click += async (_, _) => await ImportAsync();
        pasteButton.Click += async (_, _) => await ImportFromClipboardAsync();
        var importRow = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, Margin = new Thickness(0, 0, 0, 8) };
        importRow.Children.Add(importButton);
        importRow.Children.Add(pasteButton);

        roster = new ListBox
        {
            Name = "RosterList",
            MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectionMode = SelectionMode.Single
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(roster, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(roster, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(roster, "班级名单，可逐行浏览，动作只作用于本次抽中的同学");
        roster.ItemTemplate = new FuncDataTemplate<RollCallRow>((row, _) => row is null ? new Border() : BuildRow(row), supportsRecycling: false);
        roster.ItemsSource = rowItems;
        roster.SelectionChanged += (_, _) =>
        {
            if (!updatingRoster) UpdateBrowseDetail();
        };

        rosterPanel = new Grid { Name = "RosterPanel", RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        Grid.SetRow(rosterHeader, 0);
        Grid.SetRow(importRow, 1);
        Grid.SetRow(roster, 2);
        rosterPanel.Children.Add(rosterHeader);
        rosterPanel.Children.Add(importRow);
        rosterPanel.Children.Add(roster);

        pageRoot.Children.Add(compactSwitch);
        pageRoot.Children.Add(drawScroller);
        pageRoot.Children.Add(rosterPanel);
        pageRoot.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && pendingConfirmation != RollCallConfirmation.None)
            {
                CancelConfirmation();
                e.Handled = true;
            }
        };
        return pageRoot;
    }

    private void OnPageSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        lastSize = e.NewSize;
        ApplyLayout();
    }

    internal static RollCallLayoutMode ChooseLayout(Size size)
    {
        if (size.Width < CompactMinWidth || size.Height < CompactMinHeight) return RollCallLayoutMode.Compact;
        return size.Width >= WideMinWidth && size.Height >= WideMinHeight ? RollCallLayoutMode.Wide : RollCallLayoutMode.Stacked;
    }

    private void ApplyLayout()
    {
        layoutMode = ChooseLayout(lastSize);
        if (layoutMode == RollCallLayoutMode.Compact && !compactViewWasChosen)
        {
            compactShowsRoster = session.Students.Count == 0 && !persistText.IsVisible && pendingConfirmation == RollCallConfirmation.None;
        }
        pageRoot.Margin = new Thickness(lastSize.Width >= 1100 ? 24 : 16);
        pageRoot.ColumnDefinitions = new ColumnDefinitions("*");
        pageRoot.RowDefinitions = new RowDefinitions("*");
        Grid.SetColumn(compactSwitch, 0);
        Grid.SetRow(compactSwitch, 0);
        Grid.SetColumn(drawScroller, 0);
        Grid.SetRow(drawScroller, 0);
        Grid.SetColumn(rosterPanel, 0);
        Grid.SetRow(rosterPanel, 0);
        rosterPanel.Width = double.NaN;
        drawScroller.Margin = new Thickness(0);
        compactSwitch.IsVisible = false;
        drawScroller.IsVisible = true;
        rosterPanel.IsVisible = true;

        if (layoutMode == RollCallLayoutMode.Compact)
        {
            pageRoot.RowDefinitions = new RowDefinitions("Auto,*");
            compactSwitch.IsVisible = true;
            Grid.SetRow(drawScroller, 1);
            Grid.SetRow(rosterPanel, 1);
            drawScroller.IsVisible = !compactShowsRoster;
            rosterPanel.IsVisible = compactShowsRoster;
            compactSwitch.Margin = new Thickness(0, 0, 0, 12);
        }
        else if (layoutMode == RollCallLayoutMode.Wide)
        {
            pageRoot.ColumnDefinitions = new ColumnDefinitions("*,Auto");
            Grid.SetColumn(rosterPanel, 1);
            drawScroller.Margin = new Thickness(0, 0, 20, 0);
            rosterPanel.Width = Math.Clamp(lastSize.Width * 0.36, 320, 420);
        }
        else
        {
            pageRoot.RowDefinitions = new RowDefinitions("2*,3*");
            Grid.SetRow(rosterPanel, 1);
            drawScroller.Margin = new Thickness(0, 0, 0, 16);
        }

        compactSwitch.Margin = new Thickness(0, 0, 0, layoutMode == RollCallLayoutMode.Compact ? 12 : 0);
        UpdateControls();
    }

    private void ShowCompactDraw()
    {
        compactViewWasChosen = true;
        compactShowsRoster = false;
        ApplyLayout();
    }

    private void ShowCompactRoster()
    {
        compactViewWasChosen = true;
        compactShowsRoster = true;
        ApplyLayout();
    }

    private async Task InitializeAsync()
    {
        try
        {
            await coordinator.EnsureLoadedAsync();
            ApplyLoadNotice();
        }
        catch (Exception exception)
        {
            SetPersistenceNotice("无法读取已保存的名单：" + exception.Message, RollCallNoticeKind.Error);
        }
        finally
        {
            if (!disposed)
            {
                isBusy = false;
                dataLoaded = true;
                UpdateRecoveryPanel();
                if (layoutMode == RollCallLayoutMode.Compact && session.Students.Count == 0
                    && !persistText.IsVisible && !recoveryPanel.IsVisible)
                {
                    compactShowsRoster = true;
                }
                ApplyLayout();
                Refresh();
            }
        }
    }

    private void ApplyLoadNotice()
    {
        var result = coordinator.LoadResult;
        if (result is null) return;
        if (string.IsNullOrWhiteSpace(result.Warning))
        {
            SetPersistenceNotice(null, RollCallNoticeKind.None);
            return;
        }
        var failedRepair = result.Status == RollCallLoadStatus.Loaded && coordinator.HasUnsavedChanges;
        var kind = result.Status is RollCallLoadStatus.Loaded or RollCallLoadStatus.Empty
            ? (failedRepair ? RollCallNoticeKind.Error : RollCallNoticeKind.Warning)
            : RollCallNoticeKind.Error;
        SetPersistenceNotice(result.Warning, kind);
    }

    private async Task RunExclusiveAsync(Func<Task> action)
    {
        if (disposed || !dataLoaded || isBusy || pendingConfirmation != RollCallConfirmation.None) return;
        isBusy = true;
        UpdateControls();
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            SetStatus("操作失败：" + exception.Message, isError: true);
        }
        finally
        {
            isBusy = false;
            if (!disposed) Refresh();
        }
    }

    internal async Task DrawAsync()
    {
        if (disposed || !dataLoaded || isBusy || pendingConfirmation != RollCallConfirmation.None) return;
        if (session.Students.Count > 0 && session.RemainingCount == 0)
        {
            RequestResetConfirmation();
            return;
        }
        await RunExclusiveAsync(DrawCoreAsync);
    }

    private async Task DrawCoreAsync()
    {
        var result = await coordinator.DrawAsync();
        switch (result.Outcome)
        {
            case RollCallOperationOutcome.Applied:
                SetStatus("已抽取 " + result.StudentName + "。", isError: false);
                ApplySuccessNotice(result.Warning);
                break;
            case RollCallOperationOutcome.SaveFailed:
                SetStatus("已抽取 " + result.StudentName + "，但本机保存失败；仅本次会话有效。", isError: true);
                SetPersistenceNotice("名单保存失败，仅本次会话有效。" + ErrorSuffix(result.Error), RollCallNoticeKind.Error);
                break;
            case RollCallOperationOutcome.NoChange:
                SetStatus(session.Students.Count == 0 ? "请先导入名单。" : "本轮已全部点名，可以开始新一轮。", isError: false);
                break;
            default:
                SetStatus(result.Error ?? "名单当前不可编辑，暂时无法抽取。", isError: true);
                break;
        }
    }

    internal async Task MarkAbsentAsync()
    {
        await RunExclusiveAsync(MarkAbsentCoreAsync);
    }

    private async Task MarkAbsentCoreAsync()
    {
        var result = await coordinator.MarkAbsentAsync();
        switch (result.Outcome)
        {
            case RollCallOperationOutcome.Applied:
                SetStatus("已标记缺席：" + result.StudentName, isError: false);
                ApplySuccessNotice(result.Warning);
                break;
            case RollCallOperationOutcome.SaveFailed:
                SetStatus("已标记缺席：" + result.StudentName + "，但本机保存失败；仅本次会话有效。", isError: true);
                SetPersistenceNotice("名单保存失败，仅本次会话有效。" + ErrorSuffix(result.Error), RollCallNoticeKind.Error);
                break;
            case RollCallOperationOutcome.NoChange:
                SetStatus("当前没有可标记缺席的同学；请先抽取，且不要重复标记。", isError: true);
                break;
            default:
                SetStatus(result.Error ?? "名单当前不可编辑，暂时无法标记缺席。", isError: true);
                break;
        }
    }

    internal async Task UndoAsync()
    {
        await RunExclusiveAsync(UndoCoreAsync);
    }

    private async Task UndoCoreAsync()
    {
        var result = await coordinator.UndoAsync();
        switch (result.Outcome)
        {
            case RollCallOperationOutcome.Applied:
                SetStatus("已撤销本次抽取：" + result.StudentName, isError: false);
                ApplySuccessNotice(result.Warning);
                break;
            case RollCallOperationOutcome.SaveFailed:
                SetStatus("已撤销本次抽取：" + result.StudentName + "，但本机保存失败；仅本次会话有效。", isError: true);
                SetPersistenceNotice("名单保存失败，仅本次会话有效。" + ErrorSuffix(result.Error), RollCallNoticeKind.Error);
                break;
            case RollCallOperationOutcome.NoChange:
                SetStatus("没有可撤销的本次抽取。", isError: true);
                break;
            default:
                SetStatus(result.Error ?? "名单当前不可编辑，暂时无法撤销。", isError: true);
                break;
        }
    }

    private async Task ResetCoreAsync()
    {
        var result = await coordinator.ResetRoundAsync();
        switch (result.Outcome)
        {
            case RollCallOperationOutcome.Applied:
                SetStatus("已重置本轮，可以开始新一轮。", isError: false);
                ApplySuccessNotice(result.Warning);
                break;
            case RollCallOperationOutcome.SaveFailed:
                SetStatus("已重置本轮，但本机保存失败；仅本次会话有效。", isError: true);
                SetPersistenceNotice("名单保存失败，仅本次会话有效。" + ErrorSuffix(result.Error), RollCallNoticeKind.Error);
                break;
            case RollCallOperationOutcome.NoChange:
                SetStatus("当前没有需要重置的本轮状态。", isError: false);
                break;
            default:
                SetStatus(result.Error ?? "名单当前不可编辑，暂时无法重置。", isError: true);
                break;
        }
    }

    internal void RequestResetConfirmation()
    {
        if (disposed || !dataLoaded || isBusy || pendingConfirmation != RollCallConfirmation.None || !coordinator.IsEditable) return;
        if (!session.HasRoundProgress)
        {
            SetStatus("当前没有需要重置的本轮状态。", isError: false);
            return;
        }
        ShowConfirmation(
            RollCallConfirmation.ResetRound,
            null,
            "重置本轮会清空已到、缺席和本轮记录，名单保留。此操作不能撤销。",
            "确认重置",
            drawButton);
    }

    private void ShowConfirmation(RollCallConfirmation kind, IReadOnlyList<RosterEntry>? entries, string message, string acceptText, Control returnFocus)
    {
        pendingConfirmation = kind;
        pendingRoster = entries;
        confirmationReturnFocus = returnFocus;
        confirmText.Text = message;
        confirmButton.Content = acceptText;
        confirmPanel.IsVisible = true;
        if (layoutMode == RollCallLayoutMode.Compact)
        {
            compactViewWasChosen = true;
            compactShowsRoster = false;
            ApplyLayout();
        }
        UpdateControls();
        confirmButton.Focus();
    }

    internal async Task ConfirmAsync()
    {
        if (disposed || !dataLoaded || isBusy || pendingConfirmation == RollCallConfirmation.None) return;
        var action = pendingConfirmation;
        var entries = pendingRoster;
        var returnFocus = confirmationReturnFocus;
        pendingConfirmation = RollCallConfirmation.None;
        pendingRoster = null;
        confirmPanel.IsVisible = false;
        UpdateControls();
        if (action == RollCallConfirmation.ResetRound)
        {
            await RunExclusiveAsync(ResetCoreAsync);
        }
        else if (action == RollCallConfirmation.ReplaceRoster && entries is not null)
        {
            await RunExclusiveAsync(() => CommitRosterAsync(entries));
        }
        if (returnFocus is not null && !disposed) returnFocus.Focus();
    }

    internal void CancelConfirmation()
    {
        if (disposed || pendingConfirmation == RollCallConfirmation.None) return;
        pendingConfirmation = RollCallConfirmation.None;
        pendingRoster = null;
        confirmPanel.IsVisible = false;
        UpdateControls();
        if (confirmationReturnFocus is not null) confirmationReturnFocus.Focus();
    }

    private void ApplySuccessNotice(string? warning)
    {
        if (!string.IsNullOrWhiteSpace(warning))
        {
            SetPersistenceNotice(warning, RollCallNoticeKind.Warning);
        }
        else
        {
            SetPersistenceNotice(null, RollCallNoticeKind.None);
        }
    }

    private static string ErrorSuffix(string? error) =>
        string.IsNullOrWhiteSpace(error) ? string.Empty : "错误：" + error;

    public void Dispose()
    {
        disposed = true;
    }

    private void SetPersistenceNotice(string? message, RollCallNoticeKind kind)
    {
        persistenceKind = kind;
        persistText.Text = message ?? string.Empty;
        persistText.IsVisible = !string.IsNullOrWhiteSpace(message);
        persistText.Foreground = kind switch
        {
            RollCallNoticeKind.Error => palette.DangerBrush,
            RollCallNoticeKind.Warning => palette.WarningBrush,
            _ => palette.PrimaryBrush
        };
        rosterPersistText.Foreground = persistText.Foreground;
        if (kind != RollCallNoticeKind.None && layoutMode == RollCallLayoutMode.Compact && compactShowsRoster)
        {
            compactViewWasChosen = true;
            compactShowsRoster = false;
            ApplyLayout();
        }
        UpdateControls();
    }

    private void SetStatus(string message, bool isError)
    {
        statusIsError = isError;
        statusText.Text = message;
        statusText.Foreground = isError ? palette.DangerBrush : palette.PrimaryBrush;
        if (isError && layoutMode == RollCallLayoutMode.Compact && compactShowsRoster)
        {
            compactViewWasChosen = true;
            compactShowsRoster = false;
            ApplyLayout();
        }
    }

    private async Task ImportAsync()
    {
        await RunExclusiveAsync(async () =>
        {
            try
            {
                var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
                if (provider is null)
                {
                    SetStatus("当前窗口不可用，无法打开文件选择器。", isError: true);
                    return;
                }
                var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "选择名单文件",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("名单文件") { Patterns = new[] { "*.csv", "*.txt", "*.xlsx" } },
                        FilePickerFileTypes.All
                    }
                });
                var file = files.FirstOrDefault();
                if (file is null) return;
                var entries = await RosterImporter.ParseFileAsync(file.Path.LocalPath);
                if (disposed) return;
                await StageRosterAsync(entries);
            }
            catch (Exception exception)
            {
                SetStatus("导入失败，原名单未改变：" + exception.Message, isError: true);
            }
        });
    }

    private async Task ImportFromClipboardAsync()
    {
        await RunExclusiveAsync(async () =>
        {
            try
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is null)
                {
                    SetStatus("当前窗口不可用，无法读取剪贴板。", isError: true);
                    return;
                }
                var text = await clipboard.TryGetTextAsync();
                if (disposed) return;
                if (string.IsNullOrWhiteSpace(text))
                {
                    SetStatus("剪贴板没有文本。", isError: true);
                    return;
                }
                var entries = RosterImporter.Parse(text);
                await StageRosterAsync(entries);
            }
            catch (Exception exception)
            {
                SetStatus("导入失败，原名单未改变：" + exception.Message, isError: true);
            }
        });
    }

    internal async Task StageRosterAsync(IReadOnlyList<RosterEntry> entries)
    {
        if (disposed) return;
        if (entries.Count == 0)
        {
            SetStatus("未解析出名单，请确认每行第一列是姓名。原名单未改变。", isError: true);
            return;
        }
        if (!coordinator.IsEditable)
        {
            SetStatus(coordinator.LoadResult?.Warning ?? "名单当前只读，暂时不能导入。", isError: true);
            return;
        }
        if (session.Students.Count > 0)
        {
            ShowConfirmation(
                RollCallConfirmation.ReplaceRoster,
                entries,
                "导入将替换当前 " + session.Students.Count + " 人名单，并清空本轮进度；旧名单无法恢复。",
                "替换并导入",
                drawButton);
            return;
        }
        await CommitRosterAsync(entries);
    }

    private async Task CommitRosterAsync(IReadOnlyList<RosterEntry> entries)
    {
        if (disposed) return;
        var result = await coordinator.ReplaceRosterAsync(entries);
        if (!result.Replaced)
        {
            SetPersistenceNotice("名单保存失败，仅本次会话有效。" + ErrorSuffix(result.Error), RollCallNoticeKind.Error);
            SetStatus("导入失败，已保留原名单。请检查数据目录是否可写后重试。", isError: true);
            return;
        }
        ApplySuccessNotice(result.Warning);
        SetStatus("已导入 " + entries.Count + " 人。", isError: false);
        if (layoutMode == RollCallLayoutMode.Compact && !persistText.IsVisible)
        {
            compactViewWasChosen = true;
            compactShowsRoster = true;
            ApplyLayout();
        }
    }

    private void Refresh(bool forceRows = false)
    {
        UpdateRecoveryPanel();
        RefreshRows(forceRows);
        var total = session.Students.Count;
        var called = session.Students.Count(student => student.Status == RollCallStatus.Called);
        var absent = session.Students.Count(student => student.Status == RollCallStatus.Absent);
        var pending = session.Students.Count(student => student.Status == RollCallStatus.Pending);
        progressText.Text = total == 0
            ? "尚未导入名单"
            : "已处理 " + (called + absent) + "/" + total + " · 已点到 " + called + " · 缺席 " + absent + " · 待点名 " + pending;
        emptyHint.IsVisible = total == 0;
        if (total == 0)
        {
            currentName.Text = "导入名单后开始";
            currentDetail.Text = string.Empty;
            stageTitle.Text = "本次抽取";
        }
        else if (session.RemainingCount == 0)
        {
            currentName.Text = "本轮已完成";
            currentDetail.Text = "全部 " + total + " 人已处理，可以开始新一轮。";
            stageTitle.Text = "本轮完成";
        }
        else if (session.Current is not null)
        {
            currentName.Text = session.Current.Name;
            currentDetail.Text = CurrentDetail(session.Current);
            stageTitle.Text = "本次抽取";
        }
        else
        {
            currentName.Text = "准备抽取";
            currentDetail.Text = "点击“抽取下一位”，从待点名同学中随机选择。";
            stageTitle.Text = "本次抽取";
        }
        if (session.Current is not null && session.Current.Status == RollCallStatus.Called)
        {
            targetHint.Text = "缺席对象：" + session.Current.Name + "（本次抽中）";
        }
        else if (session.Current is not null && session.Current.Status == RollCallStatus.Absent)
        {
            targetHint.Text = "本轮已将 " + session.Current.Name + " 记为缺席。";
        }
        else
        {
            targetHint.Text = total == 0 ? "导入名单后，这里会显示本次抽中的同学。" : "先抽取一位同学，再标记缺席。";
        }
        UpdateControls();
    }

    private void RefreshRows(bool force)
    {
        var classes = session.Students
            .Select(student => student.ClassName)
            .Where(className => !string.IsNullOrWhiteSpace(className))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var showClass = classes.Length > 1;
        rosterTitle.Text = classes.Length == 1 ? "名单 · " + classes[0] : "名单";
        var desired = session.Students.Select(student => new RollCallRow(
            student.Key,
            student.Name,
            student.StudentId,
            student.ClassName,
            student.Status,
            session.Current is not null && student.Key == session.Current.Key,
            showClass)).ToList();

        var selectedKey = (roster.SelectedItem as RollCallRow)?.Key;
        updatingRoster = true;
        try
        {
            for (var index = 0; index < desired.Count; index++)
            {
                if (index < rowItems.Count)
                {
                    if (force || !Equals(rowItems[index], desired[index])) rowItems[index] = desired[index];
                }
                else
                {
                    rowItems.Add(desired[index]);
                }
            }
            while (rowItems.Count > desired.Count) rowItems.RemoveAt(rowItems.Count - 1);
            roster.SelectedItem = selectedKey is null ? null : desired.FirstOrDefault(row => row.Key == selectedKey);
        }
        finally
        {
            updatingRoster = false;
        }
        UpdateBrowseDetail();
    }

    private void UpdateBrowseDetail()
    {
        if (roster.SelectedItem is not RollCallRow row)
        {
            browseDetail.IsVisible = false;
            browseDetail.Text = string.Empty;
            return;
        }
        var details = string.IsNullOrWhiteSpace(row.Details) ? string.Empty : " · " + row.Details;
        browseDetail.Text = "正在浏览：" + row.Name + details + " · " + row.StatusText + "。仅供查看，不改变本次抽中对象。";
        browseDetail.IsVisible = true;
    }

    private void UpdateControls()
    {
        var hasRoster = session.Students.Count > 0;
        var canAct = dataLoaded && !isBusy && coordinator.IsEditable;
        var allowed = canAct && pendingConfirmation == RollCallConfirmation.None;
        var completed = hasRoster && session.RemainingCount == 0;
        drawButton.Content = completed ? "开始新一轮" : "抽取下一位";
        AutomationProperties.SetName(drawButton, completed ? "本轮已完成，开始新一轮" : "抽取下一位");
        drawButton.IsEnabled = allowed && hasRoster;
        absentButton.IsEnabled = allowed && session.CanMarkAbsent;
        undoButton.IsEnabled = allowed && session.CanUndo;
        moreButton.IsEnabled = allowed && hasRoster;
        resetMenuItem.IsEnabled = allowed && session.HasRoundProgress;
        importButton.IsEnabled = allowed;
        pasteButton.IsEnabled = allowed;
        confirmButton.IsEnabled = canAct && pendingConfirmation != RollCallConfirmation.None;
        cancelButton.IsEnabled = canAct && pendingConfirmation != RollCallConfirmation.None;
        drawTab.IsEnabled = allowed;
        rosterTab.IsEnabled = allowed;
        if (session.Current is not null && session.Current.Status == RollCallStatus.Called)
        {
            AutomationProperties.SetName(absentButton, "标记缺席：" + session.Current.Name);
            AutomationProperties.SetName(undoButton, "撤销本次抽取：" + session.Current.Name);
        }
        else
        {
            AutomationProperties.SetName(absentButton, "标记缺席");
            AutomationProperties.SetName(undoButton, "撤销本次抽取");
        }
        drawTab.Content = "点名";
        rosterTab.Content = hasRoster ? "名单 " + session.Students.Count : "名单";
        SetAccent(drawTab, compactShowsRoster == false);
        SetAccent(rosterTab, compactShowsRoster);
        AutomationProperties.SetName(drawTab, compactShowsRoster ? "查看点名区" : "点名区，当前显示");
        AutomationProperties.SetName(rosterTab, compactShowsRoster ? "名单区，当前显示" : "查看名单区");
        rosterPersistText.Text = persistText.Text;
        rosterPersistText.IsVisible = persistText.IsVisible && layoutMode == RollCallLayoutMode.Compact && compactShowsRoster;
        var recoveryEnabled = dataLoaded && !isBusy && !disposed && !coordinator.IsFrozen;
        var loadStatus = coordinator.LoadResult?.Status;
        retryLoadButton.IsEnabled = recoveryEnabled && loadStatus is RollCallLoadStatus.Unavailable or RollCallLoadStatus.Corrupt;
        ignoreCorruptButton.IsEnabled = recoveryEnabled && loadStatus == RollCallLoadStatus.Corrupt;
        retrySaveButton.IsEnabled = recoveryEnabled && loadStatus == RollCallLoadStatus.Loaded && coordinator.HasUnsavedChanges;
    }

    private async Task RetryLoadAsync()
    {
        if (disposed || !dataLoaded || isBusy) return;
        await RunExclusiveAsync(async () =>
        {
            await coordinator.RetryLoadAsync();
            ApplyLoadNotice();
            var result = coordinator.LoadResult;
            if (result?.Status is RollCallLoadStatus.Loaded or RollCallLoadStatus.Empty)
            {
                SetStatus(string.IsNullOrWhiteSpace(result.Warning) ? "已重新读取名单存档。" : result.Warning, isError: false);
            }
            else
            {
                SetStatus(result?.Warning ?? "仍无法读取名单存档。", isError: true);
            }
        });
    }

    private async Task RetrySaveAsync()
    {
        if (disposed || !dataLoaded || isBusy) return;
        await RunExclusiveAsync(async () =>
        {
            var result = await coordinator.RetrySaveAsync();
            switch (result.Outcome)
            {
                case RollCallOperationOutcome.Applied:
                    SetStatus("已保存名单。", isError: false);
                    ApplySuccessNotice(result.Warning);
                    break;
                case RollCallOperationOutcome.NoChange:
                    SetStatus("名单当前没有待保存的修改。", isError: false);
                    ApplySuccessNotice(null);
                    break;
                case RollCallOperationOutcome.SaveFailed:
                    SetStatus("名单保存失败，仅本次会话有效。", isError: true);
                    SetPersistenceNotice("名单保存失败，仅本次会话有效。" + ErrorSuffix(result.Error), RollCallNoticeKind.Error);
                    break;
                default:
                    SetStatus(result.Error ?? "暂时无法保存名单。", isError: true);
                    break;
            }
        });
    }

    private async Task ChooseRecoveryAsync(RollCallRecoveryCandidate candidate)
    {
        if (disposed || !dataLoaded || isBusy) return;
        await RunExclusiveAsync(async () =>
        {
            var result = await coordinator.SelectRecoveryCandidateAsync(candidate);
            if (!result.Selected)
            {
                SetStatus(result.Error ?? "无法选择该存档。", isError: true);
                return;
            }
            if (result.Persisted)
            {
                SetStatus("已恢复所选名单存档。" + (string.IsNullOrWhiteSpace(result.Warning) ? string.Empty : result.Warning), isError: false);
                ApplySuccessNotice(result.Warning);
            }
            else
            {
                SetStatus("已恢复所选名单到本次会话，但尚未写回主存档：" + result.Error, isError: true);
                SetPersistenceNotice("名单保存失败，仅本次会话有效。" + ErrorSuffix(result.Error), RollCallNoticeKind.Error);
            }
        });
    }

    private async Task IgnoreCorruptAsync()
    {
        if (disposed || !dataLoaded || isBusy) return;
        await RunExclusiveAsync(async () =>
        {
            var result = await coordinator.IgnoreCorruptAndStartFreshAsync();
            if (!result.Selected)
            {
                SetStatus(result.Error ?? "无法保留损坏的存档。", isError: true);
                return;
            }
            ApplyLoadNotice();
            SetStatus("原损坏存档已改名保留，可重新导入名单。", isError: false);
        });
    }

    private void UpdateRecoveryPanel()
    {
        var result = coordinator.LoadResult;
        var status = result?.Status;
        recoveryChoices.Children.Clear();
        retryLoadButton.IsVisible = status is RollCallLoadStatus.Unavailable or RollCallLoadStatus.Corrupt;
        ignoreCorruptButton.IsVisible = status == RollCallLoadStatus.Corrupt;
        retrySaveButton.IsVisible = status == RollCallLoadStatus.Loaded && coordinator.HasUnsavedChanges;
        if (status == RollCallLoadStatus.NeedsChoice && result is not null)
        {
            recoveryText.Text = result.Warning ?? "请选择要恢复的名单存档：";
            foreach (var candidate in result.Candidates)
            {
                var captured = candidate;
                var button = new Button
                {
                    Content = candidate.DisplayText,
                    MinHeight = 36,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    IsEnabled = dataLoaded && !isBusy && !disposed && !coordinator.IsFrozen,
                };
                AutomationProperties.SetName(button, "恢复 " + candidate.DisplayText);
                button.Click += async (_, _) => await ChooseRecoveryAsync(captured);
                recoveryChoices.Children.Add(button);
            }
            recoveryPanel.IsVisible = true;
        }
        else if (status is RollCallLoadStatus.Corrupt or RollCallLoadStatus.Unavailable)
        {
            recoveryText.Text = status == RollCallLoadStatus.Corrupt
                ? "名单存档无法读取或已损坏。原文件不会被自动覆盖：可重试读取，或保留损坏文件（改名另存）后新建名单。"
                : "名单存档暂时不可读，已停止自动写入。请检查占用或权限后重试读取。";
            recoveryPanel.IsVisible = true;
        }
        else if (status == RollCallLoadStatus.Loaded && coordinator.HasUnsavedChanges)
        {
            recoveryText.Text = "最近一次保存尚未成功，当前修改只在本次会话中；请重试保存。";
            recoveryPanel.IsVisible = true;
        }
        else
        {
            recoveryText.Text = string.Empty;
            recoveryPanel.IsVisible = false;
        }
        var buttonsEnabled = dataLoaded && !isBusy && !disposed && !coordinator.IsFrozen;
        retryLoadButton.IsEnabled = buttonsEnabled && status is RollCallLoadStatus.Unavailable or RollCallLoadStatus.Corrupt;
        ignoreCorruptButton.IsEnabled = buttonsEnabled && status == RollCallLoadStatus.Corrupt;
        retrySaveButton.IsEnabled = buttonsEnabled && status == RollCallLoadStatus.Loaded && coordinator.HasUnsavedChanges;
    }
    private static void SetAccent(Button button, bool active)
    {
        if (active)
        {
            if (!button.Classes.Contains("accent")) button.Classes.Add("accent");
        }
        else
        {
            button.Classes.Remove("accent");
        }
    }

    private static string StatusText(RollCallStatus status) => status switch
    {
        RollCallStatus.Called => "已点到",
        RollCallStatus.Absent => "缺席",
        _ => "待点名"
    };

    private static string CurrentDetail(RollCallStudent current)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(current.ClassName)) parts.Add(current.ClassName);
        if (!string.IsNullOrWhiteSpace(current.StudentId)) parts.Add("学号 " + current.StudentId);
        parts.Add(StatusText(current.Status));
        return string.Join(" · ", parts);
    }

    private Control BuildRow(RollCallRow row)
    {
        var name = new TextBlock
        {
            Text = row.Name,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = palette.PrimaryBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (row.IsCurrent)
        {
            badges.Children.Add(new Border
            {
                Background = palette.AccentBrush,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 3),
                Child = new TextBlock { Text = "本次抽中", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = palette.OnAccentBrush }
            });
        }
        badges.Children.Add(new TextBlock
        {
            Text = row.StatusText,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = row.Status switch
            {
                RollCallStatus.Called => palette.SuccessBrush,
                RollCallStatus.Absent => palette.DangerBrush,
                _ => palette.SecondaryBrush
            },
            VerticalAlignment = VerticalAlignment.Center
        });

        var content = new StackPanel { Spacing = 3 };
        content.Children.Add(name);
        if (!string.IsNullOrWhiteSpace(row.Details))
        {
            content.Children.Add(new TextBlock { Text = row.Details, FontSize = 12, Foreground = palette.SecondaryBrush, TextWrapping = TextWrapping.Wrap });
        }
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(content, 0);
        Grid.SetColumn(badges, 1);
        grid.Children.Add(content);
        grid.Children.Add(badges);
        var result = new Border
        {
            Background = row.IsCurrent ? palette.CurrentRowBrush : Brushes.Transparent,
            BorderBrush = row.IsCurrent ? palette.AccentBrush : Brushes.Transparent,
            BorderThickness = new Thickness(row.IsCurrent ? 1 : 0),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8),
            Margin = new Thickness(0, 2),
            Child = grid
        };
        var accessible = row.Name + (string.IsNullOrWhiteSpace(row.Details) ? string.Empty : "，" + row.Details) + "，" + row.StatusText + (row.IsCurrent ? "，本次抽中" : string.Empty);
        AutomationProperties.SetName(result, accessible);
        return result;
    }

    private void ApplyTheme()
    {
        var p = palette;
        helpText.Foreground = p.SecondaryBrush;
        progressText.Foreground = p.PrimaryBrush;
        emptyHint.Foreground = p.SecondaryBrush;
        currentName.Foreground = p.PrimaryBrush;
        currentDetail.Foreground = p.SecondaryBrush;
        stageTitle.Foreground = p.SecondaryBrush;
        targetHint.Foreground = p.SecondaryBrush;
        stage.Background = p.StageBrush;
        stage.BorderBrush = p.BorderBrush;
        statusText.Foreground = statusIsError ? p.DangerBrush : p.PrimaryBrush;
        persistText.Foreground = persistenceKind switch
        {
            RollCallNoticeKind.Error => p.DangerBrush,
            RollCallNoticeKind.Warning => p.WarningBrush,
            _ => p.PrimaryBrush
        };
        rosterPersistText.Foreground = persistText.Foreground;
        recoveryText.Foreground = p.PrimaryBrush;
        rosterTitle.Foreground = p.PrimaryBrush;
        browseDetail.Foreground = p.SecondaryBrush;
        confirmPanel.Background = p.SurfaceAltBrush;
        confirmPanel.BorderBrush = p.BorderBrush;
        confirmText.Foreground = p.PrimaryBrush;
    }
}
