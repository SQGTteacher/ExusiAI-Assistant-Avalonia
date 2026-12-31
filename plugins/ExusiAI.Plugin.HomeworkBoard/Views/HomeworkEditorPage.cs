using System.Globalization;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ExusiAI.Plugin.HomeworkBoard.Editing;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>
/// 编辑页：内嵌在 ExusiAI 主窗口的插件工作台里。
/// 页头集中日期导航、保存状态与全屏展示；正文是各科编辑卡片；底部是格式与次要操作区。
/// 页面不再接管宿主高度：根 Grid 的星形行让正文滚动区自适应剩余高度，由宿主给定的有限高度驱动。
/// </summary>
internal sealed class HomeworkEditorPage : UserControl, IDisposable
{
    private const string DefaultHelp = "选中文字后设置格式；内容自动保存。";
    private const string NoticeFont = "Microsoft YaHei UI";

    private static readonly FontFamily EditorFont = new(NoticeFont);
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#A8A8B2"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#E96060"));
    private static readonly IBrush PreviewForegroundBrush = new SolidColorBrush(Color.Parse("#D8D8DE"));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#5B9BFF"));
    private static readonly IBrush SelectedFillBrush = new SolidColorBrush(Color.Parse("#3B6FE0"));
    private static readonly IBrush TodayOutlineBrush = new SolidColorBrush(Color.Parse("#E8A248"));
    private static readonly IBrush DayFillBrush = new SolidColorBrush(Color.Parse("#24242D"));
    private static readonly IBrush ChipBorderBrush = new SolidColorBrush(Color.Parse("#4A4A55"));
    private static readonly Color Surface = Color.Parse("#24242D");
    private static readonly Color Border = Color.Parse("#35353D");

    private static readonly (string Hex, string Name)[] TextColors =
        [("#E96060", "红"), ("#E8A248", "橙"), ("#6EC88C", "绿"), ("#5CA0F0", "蓝"), ("#AC84E8", "紫"), ("#E8E8EC", "白")];

    private static readonly (string Hex, string Name)[] HighlightColors =
        [("#5A3A10", "橙"), ("#10405A", "蓝"), ("#3A1030", "紫"), ("#103A20", "绿")];

    private readonly HomeworkBoardSession session;
    private readonly HomeworkBoardWindowHost windows;
    private readonly bool ownsWindows;

    private readonly TextBlock dateLabel;
    private readonly Button dateButton;
    private readonly TextBlock statusLabel;
    private readonly TextBlock saveLabel;
    private readonly Button retryButton;
    private readonly Button recoveryButton;
    private readonly Button conflictButton;
    private readonly Button previousDayButton;
    private readonly Button nextDayButton;
    private readonly Button todayButton;
    private readonly ScrollViewer entryScroller;
    private readonly StackPanel entryPanel;
    private readonly Grid mainSurface;
    private readonly Grid overlay;
    private readonly Grid actionGrid;
    private readonly WrapPanel formatPanel;
    private readonly WrapPanel actionPanel;

    private readonly Dictionary<string, TextBox> editors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RichTextBuffer> buffers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> previews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> previewToggles = new(StringComparer.Ordinal);
    private readonly HashSet<string> previewing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextRange> selectionAnchors = new(StringComparer.Ordinal);

    private HomeworkSettingsPage? embeddedSettings;
    private Control? overlayFocusReturn;
    private TextBlock? overlayMessage;
    private string editorSignature = string.Empty;
    private DateOnly renderedDate;
    private bool renderedOnce;
    private bool actionsStacked;
    private string? activeSubject;
    private bool suppress;
    private bool exporting;
    private CancellationTokenSource? exportCancellation;
    private Button? openExportButton;
    private string? lastExportDirectory;
    private bool attached = true;
    private bool refreshPending;
    private bool recovering;
    private int navigationHolds;
    private bool navigationEventsAttached;
    private bool disposed;

    public HomeworkEditorPage(HomeworkBoardSession session)
        : this(session, null)
    {
    }

    /// <summary>
    /// 插件把自己的单例窗口宿主注入页面，避免编辑页和托盘各建一个全屏窗口。
    /// 宿主由插件持有和释放；只有测试或不带宿主的旧构造路径才由本页自己创建并释放。
    /// </summary>
    internal HomeworkEditorPage(HomeworkBoardSession session, HomeworkBoardWindowHost? windows)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        if (windows is null)
        {
            this.windows = new HomeworkBoardWindowHost(session);
            ownsWindows = true;
        }
        else
        {
            this.windows = windows;
        }

        dateLabel = new TextBlock
        {
            FontSize = 26,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        dateButton = BuildDateButton();

        previousDayButton = TouchStyles.IconButton("‹", "前一天", 56);
        previousDayButton.FontSize = 26;
        previousDayButton.Margin = new Thickness(0, 0, 4, 0);
        previousDayButton.Click += (_, _) =>
        {
            if (HomeworkBoardSession.TryMoveDate(session.CurrentDate, -1, out var date))
            {
                _ = NavigateToAsync(date);
            }
        };

        nextDayButton = TouchStyles.IconButton("›", "后一天", 56);
        nextDayButton.FontSize = 26;
        nextDayButton.Margin = new Thickness(0, 0, 4, 0);
        nextDayButton.Click += (_, _) =>
        {
            if (HomeworkBoardSession.TryMoveDate(session.CurrentDate, 1, out var date))
            {
                _ = NavigateToAsync(date);
            }
        };

        todayButton = TouchStyles.Button("今天", 88, 56);
        todayButton.Margin = new Thickness(0, 0, 4, 0);
        todayButton.Click += (_, _) => _ = NavigateToAsync(DateOnly.FromDateTime(DateTime.Today));

        saveLabel = new TextBlock
        {
            FontSize = 15,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 340,
        };

        retryButton = TouchStyles.Button("重试", 68, 42);
        retryButton.FontSize = 14;
        retryButton.Margin = new Thickness(6, 0, 0, 0);
        retryButton.IsVisible = false;
        retryButton.Click += async (_, _) =>
        {
            try
            {
                if (!session.IsContentWritable || !session.IsSettingsWritable) session.Load();
                else await session.RetrySaveAsync();
            }
            catch (Exception ex)
            {
                SetStatus("重试失败：" + ex.Message);
            }
        };

        recoveryButton = TouchStyles.Button("恢复设置…", 136, 48);
        recoveryButton.FontSize = 14;
        recoveryButton.Margin = new Thickness(6, 0, 0, 0);
        recoveryButton.IsVisible = false;
        recoveryButton.Click += async (_, _) => await RecoverFromFileAsync();
        conflictButton = TouchStyles.Button("处理保存冲突…", 156, 48);
        conflictButton.FontSize = 14;
        conflictButton.Margin = new Thickness(6, 0, 0, 0);
        conflictButton.IsVisible = false;
        conflictButton.Click += (_, _) => ShowConflictOverlay();

        var fullScreen = TouchStyles.PrimaryButton("全屏展示");
        fullScreen.MinHeight = 56;
        fullScreen.Height = 56;
        fullScreen.FontSize = 18;
        fullScreen.Margin = new Thickness(12, 0, 0, 0);
        fullScreen.Click += async (_, _) => await ShowFullScreenAsync();
        AutomationProperties.SetName(fullScreen, "全屏展示");

        var header = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 8),
        };
        header.Children.Add(previousDayButton);
        header.Children.Add(dateButton);
        header.Children.Add(nextDayButton);
        header.Children.Add(todayButton);
        header.Children.Add(saveLabel);
        header.Children.Add(retryButton);
        header.Children.Add(recoveryButton);
        header.Children.Add(conflictButton);
        header.Children.Add(fullScreen);

        statusLabel = new TextBlock
        {
            FontSize = 15,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Text = DefaultHelp,
        };

        entryPanel = new StackPanel { Spacing = 8 };
        entryScroller = new ScrollViewer
        {
            Content = entryPanel,
            Padding = new Thickness(0, 0, 10, 8),
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };

        formatPanel = new WrapPanel { Orientation = Orientation.Horizontal };
        BuildFormatControls(formatPanel);
        formatPanel.AddHandler(
            InputElement.PointerPressedEvent,
            (_, _) => RememberActiveSelection(),
            RoutingStrategies.Tunnel);

        actionPanel = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var export = TouchStyles.Button("导出图片", 124, 52);
        export.Margin = new Thickness(0, 0, 6, 4);
        export.Click += async (_, _) => await ExportImageAsync();
        openExportButton = TouchStyles.Button("打开导出目录", 140, 52);
        openExportButton.Margin = new Thickness(0, 0, 6, 4);
        openExportButton.IsEnabled = false;
        openExportButton.Click += (_, _) => OpenExportDirectory();
        var history = TouchStyles.Button("历史留档", 124, 52);
        history.Margin = new Thickness(0, 0, 6, 4);
        history.Click += (_, _) => ShowHistoryOverlay();
        var settings = TouchStyles.Button("设置", 96, 52);
        settings.Margin = new Thickness(0, 0, 6, 4);
        settings.Click += (_, _) => ShowSettingsOverlay();
        actionPanel.Children.Add(export);
        actionPanel.Children.Add(openExportButton);
        actionPanel.Children.Add(history);
        actionPanel.Children.Add(settings);

        actionGrid = new Grid();
        actionGrid.Children.Add(formatPanel);
        actionGrid.Children.Add(actionPanel);
        ApplyActionLayout(true);
        actionGrid.SizeChanged += (_, e) => ApplyActionLayout(e.NewSize.Width < 1120);

        var actionArea = new StackPanel { Spacing = 4 };
        actionArea.Children.Add(statusLabel);
        actionArea.Children.Add(actionGrid);

        mainSurface = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        mainSurface.Children.Add(header);
        Grid.SetRow(entryScroller, 1);
        mainSurface.Children.Add(entryScroller);
        Grid.SetRow(actionArea, 2);
        mainSurface.Children.Add(actionArea);

        overlay = new Grid
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.Parse("#CC0F0F14")),
        };

        var root = new Grid();
        root.Children.Add(mainSurface);
        root.Children.Add(overlay);
        Content = root;

        AddHandler(InputElement.KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);

        session.Changed += OnSessionChanged;
        session.SaveStatusChanged += OnSaveStatusChanged;
        session.StopPreparationChanged += OnStopPreparationChanged;
        AttachNavigationEvents();
        Refresh();
    }

    private Button BuildDateButton()
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(dateLabel);
        content.Children.Add(new TextBlock
        {
            Text = " ▾",
            FontSize = 16,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var button = new Button
        {
            Content = content,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 4),
            MinHeight = TouchStyles.TargetSize,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
        };
        AutomationProperties.SetName(button, "打开日历选择日期");
        ToolTip.SetTip(button, "点击打开日历切换日期");
        button.Click += (_, _) => ShowDatePicker();
        return button;
    }

    private void BuildFormatControls(WrapPanel host)
    {
        host.Children.Add(FormatTag("字号"));
        host.Children.Add(FormatButton("A-", "减小所选文字字号", (buffer, start, length) => buffer.ApplyScale(start, length, 0.87)));
        host.Children.Add(FormatButton("A+", "增大所选文字字号", (buffer, start, length) => buffer.ApplyScale(start, length, 1.15)));
        host.Children.Add(FormatButton("加粗", "加粗所选文字", (buffer, start, length) => buffer.ApplyBold(start, length), 64));

        host.Children.Add(FormatTag("文字色"));
        foreach (var choice in TextColors)
        {
            var color = choice.Hex;
            host.Children.Add(ColorSwatch(choice, "文字颜色", (buffer, start, length) => buffer.ApplyColor(start, length, color)));
        }

        host.Children.Add(FormatTag("高亮"));
        foreach (var choice in HighlightColors)
        {
            var color = choice.Hex;
            host.Children.Add(ColorSwatch(choice, "高亮底色", (buffer, start, length) => buffer.ApplyHighlight(start, length, color)));
        }

        host.Children.Add(FormatButton("清除格式", "清除所选文字格式", (buffer, start, length) => buffer.ClearFormatting(start, length), 88));
    }

    private Button FormatButton(string text, string automationName, Func<RichTextBuffer, int, int, bool> apply, double width = TouchStyles.TargetSize)
    {
        var button = TouchStyles.IconButton(text, automationName, TouchStyles.TargetSize);
        button.Width = width;
        button.MinWidth = width;
        button.Margin = new Thickness(0, 0, 4, 4);
        button.FontSize = 16;
        button.Click += (_, _) => ApplyFormat(apply);
        ToolTip.SetTip(button, automationName);
        return button;
    }

    private Button ColorSwatch((string Hex, string Name) choice, string groupName, Func<RichTextBuffer, int, int, bool> apply)
    {
        var color = Color.Parse(choice.Hex);
        var luminance = (0.299 * color.R) + (0.587 * color.G) + (0.114 * color.B);
        var button = new Button
        {
            Content = choice.Name,
            Width = 48,
            Height = 48,
            MinWidth = 48,
            MinHeight = 48,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 4, 4),
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(color),
            Foreground = luminance >= 120 ? Brushes.Black : Brushes.White,
            BorderBrush = ChipBorderBrush,
            BorderThickness = new Thickness(1),
        };
        AutomationProperties.SetName(button, groupName + " " + choice.Name + "（所选文字）");
        ToolTip.SetTip(button, groupName + "：" + choice.Name);
        button.Click += (_, _) => ApplyFormat(apply);
        return button;
    }

    private static TextBlock FormatTag(string text) => new()
    {
        Text = text,
        FontSize = 14,
        Foreground = MutedBrush,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(4, 0, 6, 4),
    };

    private void ApplyActionLayout(bool stack)
    {
        if (stack == actionsStacked)
        {
            return;
        }

        actionsStacked = stack;
        if (stack)
        {
            actionGrid.ColumnDefinitions = new ColumnDefinitions("*");
            actionGrid.RowDefinitions = new RowDefinitions("Auto,Auto");
            Grid.SetColumn(formatPanel, 0);
            Grid.SetRow(formatPanel, 0);
            Grid.SetColumnSpan(formatPanel, 1);
            Grid.SetColumn(actionPanel, 0);
            Grid.SetRow(actionPanel, 1);
            Grid.SetColumnSpan(actionPanel, 1);
            actionPanel.HorizontalAlignment = HorizontalAlignment.Right;
            actionPanel.Margin = new Thickness(0, 2, 0, 0);
        }
        else
        {
            actionGrid.ColumnDefinitions = new ColumnDefinitions("*,Auto");
            actionGrid.RowDefinitions = new RowDefinitions("Auto");
            Grid.SetColumn(formatPanel, 0);
            Grid.SetRow(formatPanel, 0);
            Grid.SetColumnSpan(formatPanel, 1);
            Grid.SetColumn(actionPanel, 1);
            Grid.SetRow(actionPanel, 0);
            Grid.SetColumnSpan(actionPanel, 1);
            actionPanel.HorizontalAlignment = HorizontalAlignment.Right;
            actionPanel.Margin = new Thickness(0);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        AttachNavigationEvents();
        if (refreshPending)
        {
            refreshPending = false;
            Refresh();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (!disposed) FlushEditorInputsBeforeNavigation();
        DetachNavigationEvents();
        attached = false;
        exportCancellation?.Cancel();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// 宿主淘汰页面缓存或插件停用时调用：解订阅并收尾页面自己创建的窗口宿主。
    /// 注入的共享窗口宿主由插件释放，页面只停止自己的订阅。
    /// </summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        exportCancellation?.Cancel();
        DetachNavigationEvents();
        session.Changed -= OnSessionChanged;
        session.SaveStatusChanged -= OnSaveStatusChanged;
        session.StopPreparationChanged -= OnStopPreparationChanged;
        ReleaseEmbeddedSettings();
        overlay.Children.Clear();
        overlay.IsVisible = false;
        overlayMessage = null;
        mainSurface.IsEnabled = true;
        if (ownsWindows)
        {
            windows.Dispose();
        }
    }

    private void AttachNavigationEvents()
    {
        if (navigationEventsAttached) return;
        navigationEventsAttached = true;
        session.NavigationStarting += OnSessionNavigationStarting;
        session.NavigationInputCommitted += OnSessionNavigationInputCommitted;
        session.NavigationFinished += OnSessionNavigationFinished;
        session.StopPreparationStarting += OnSessionStopPreparationStarting;
    }

    private void DetachNavigationEvents()
    {
        if (!navigationEventsAttached) return;
        navigationEventsAttached = false;
        session.NavigationStarting -= OnSessionNavigationStarting;
        session.NavigationInputCommitted -= OnSessionNavigationInputCommitted;
        session.NavigationFinished -= OnSessionNavigationFinished;
        session.StopPreparationStarting -= OnSessionStopPreparationStarting;
    }

    private void OnSessionStopPreparationStarting(object? sender, EventArgs e)
    {
        if (disposed || !attached) return;
        // 导航已先冻结时，期间显示的迟到输入不属于已接受草稿；无导航时才同步交接待派发编辑。
        if (navigationHolds > 0 || session.IsTransitioning) return;
        FlushEditorInputsBeforeNavigation();
    }

    private void OnSessionNavigationStarting(object? sender, EventArgs e)
    {
        if (disposed || !attached) return;
        // 会话在捕获旧日快照前同步调用；先交接 UI 已显示但尚未派发 TextChanged 的输入，再立即递增冻结持有。
        FlushEditorInputsBeforeNavigation();
        navigationHolds++;
        ApplyInteractionState();
    }

    private void OnSessionNavigationFinished(object? sender, EventArgs e)
    {
        if (disposed) return;
        if (navigationHolds > 0) navigationHolds--;
        ApplyInteractionState();
    }

    private void OnSessionNavigationInputCommitted(object? sender, EventArgs e)
    {
        if (disposed || !attached) return;
        // 多张活动页按订阅顺序交接，后一页刚接受的内容可能已更新共享草稿；在真正捕获/写盘前让每一页都收敛到该快照。
        foreach (var pair in editors)
        {
            if (!buffers.TryGetValue(pair.Key, out var buffer)) continue;
            var entry = session.Day.Entry(pair.Key);
            if (entry is null) continue;
            buffer.Reset(entry.Runs);
            var box = pair.Value;
            if (!string.Equals(box.Text, buffer.Text, StringComparison.Ordinal))
            {
                var start = Math.Min(box.SelectionStart, box.SelectionEnd);
                var end = Math.Max(box.SelectionStart, box.SelectionEnd);
                suppress = true;
                try
                {
                    box.Text = buffer.Text;
                    box.SelectionStart = Math.Min(start, buffer.Text.Length);
                    box.SelectionEnd = Math.Min(end, buffer.Text.Length);
                }
                finally { suppress = false; }
            }
            UpdatePreview(pair.Key);
        }
    }

    private void ReleaseEmbeddedSettings()
    {
        embeddedSettings?.Dispose();
        embeddedSettings = null;
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (disposed)
        {
            return;
        }

        // 会话保证在 UI 线程触发；这里再兜一次底，控件更新绝不能在后台线程发生。
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ApplySessionChange);
            return;
        }

        ApplySessionChange();
    }

    private void ApplySessionChange()
    {
        if (disposed)
        {
            return;
        }

        if (!attached)
        {
            refreshPending = true;
            return;
        }

        Refresh();
    }

    private void OnSaveStatusChanged(object? sender, EventArgs e)
    {
        ApplyInteractionState();
        UpdateSaveLabel();
    }

    private void OnStopPreparationChanged(object? sender, EventArgs e)
    {
        if (disposed)
        {
            return;
        }

        var frozen = session.IsStopFrozen;
        mainSurface.IsEnabled = !frozen;
        ApplyInteractionState();
        if (frozen)
        {
            exportCancellation?.Cancel();
            SetStatus("正在保存最后的修改并准备退出，请稍候…");
        }
        else
        {
            UpdateSaveLabel();
        }
    }

    /// <summary>
    /// 只有影响编辑页结构的设置（当前日期、启用科目与显示名）才重建卡片。
    /// 字号等无关设置的 Changed 不再重建全部 TextBox，避免滑块拖动卡顿及光标/选区丢失。
    /// </summary>
    private string BuildEditorSignature()
    {
        var settings = session.Settings;
        var parts = new List<string> { HomeworkDay.Format(session.CurrentDate), "generation=" + session.DayGeneration.ToString(CultureInfo.InvariantCulture) };
        foreach (var id in settings.VisibleSubjects)
        {
            parts.Add(id + "=" + SubjectCatalog.DisplayName(settings, id));
        }

        return string.Join("|", parts);
    }

    private void Refresh()
    {
        if (disposed)
        {
            return;
        }

        var signature = BuildEditorSignature();
        var dateChanged = !renderedOnce || renderedDate != session.CurrentDate;
        if (renderedOnce && !dateChanged && string.Equals(signature, editorSignature, StringComparison.Ordinal))
        {
            UpdateSaveLabel();
            return;
        }

        var focusState = dateChanged ? null : CaptureEditorFocusState();
        var offset = entryScroller.Offset;

        suppress = true;
        try
        {
            editors.Clear();
            buffers.Clear();
            previews.Clear();
            previewToggles.Clear();
            entryPanel.Children.Clear();
            if (dateChanged)
            {
                selectionAnchors.Clear();
                previewing.Clear();
                activeSubject = null;
            }

            dateLabel.Text = DescribeDate(session.CurrentDate);
            previousDayButton.IsEnabled = HomeworkBoardSession.TryMoveDate(session.CurrentDate, -1, out _);
            nextDayButton.IsEnabled = HomeworkBoardSession.TryMoveDate(session.CurrentDate, 1, out _);
            AutomationProperties.SetName(dateButton, "当前日期 " + DescribeDate(session.CurrentDate) + "，打开日历选择日期");

            foreach (var subjectId in session.Settings.VisibleSubjects)
            {
                var subject = SubjectCatalog.Find(session.Settings, subjectId);
                if (subject is null)
                {
                    continue;
                }

                var entry = session.Day.Entry(subjectId) ?? new HomeworkEntry { SubjectId = subjectId };
                entryPanel.Children.Add(BuildEntryCard(subject, entry));
            }

            renderedDate = session.CurrentDate;
            editorSignature = signature;
            renderedOnce = true;
            statusLabel.Text = DefaultHelp;
        }
        finally
        {
            suppress = false;
        }

        ApplyInteractionState();
        UpdateSaveLabel();
        Dispatcher.UIThread.Post(
            () => RestoreAfterRefresh(offset, focusState, dateChanged),
            DispatcherPriority.Loaded);
    }

    private void RestoreAfterRefresh(Vector offset, EditorFocusState? focusState, bool dateChanged)
    {
        if (disposed)
        {
            return;
        }

        entryScroller.Offset = dateChanged ? default : offset;
        if (dateChanged)
        {
            return;
        }

        RestoreActiveSelectionRange();
        if (overlay.IsVisible)
        {
            return;
        }

        if (focusState is { } state && editors.TryGetValue(state.SubjectId, out var box))
        {
            box.Focus();
            ApplySelectionRange(box, state.Start, state.End);
        }
    }

    private EditorFocusState? CaptureEditorFocusState()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        if (focused is null)
        {
            return null;
        }

        foreach (var (subjectId, box) in editors)
        {
            if (ReferenceEquals(box, focused))
            {
                return new EditorFocusState(subjectId, box.SelectionStart, box.SelectionEnd);
            }
        }

        return null;
    }

    private void RestoreActiveSelectionRange()
    {
        if (activeSubject is { } id)
        {
            ApplyStoredSelection(id);
        }
    }

    private void ApplyStoredSelection(string subjectId)
    {
        if (selectionAnchors.TryGetValue(subjectId, out var range) && editors.TryGetValue(subjectId, out var box))
        {
            ApplySelectionRange(box, range.Start, range.End);
        }
    }

    private static void ApplySelectionRange(TextBox box, int start, int end)
    {
        var length = box.Text?.Length ?? 0;
        var begin = Math.Clamp(Math.Min(start, end), 0, length);
        var finish = Math.Clamp(Math.Max(start, end), 0, length);
        box.SelectionStart = begin;
        box.SelectionEnd = finish;
    }

    private Control BuildEntryCard(SchoolSubject subject, HomeworkEntry entry)
    {
        var subjectId = subject.Id;
        var buffer = new RichTextBuffer();
        buffer.Reset(entry.Runs);
        buffers[subjectId] = buffer;

        var accent = Color.Parse(subject.ColorHex);
        var box = new TextBox
        {
            Text = buffer.Text,
            AcceptsReturn = true,
            IsReadOnly = !session.IsContentWritable,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 68,
            FontSize = 20,
            FontFamily = EditorFont,
            VerticalContentAlignment = VerticalAlignment.Top,
            Watermark = "输入" + subject.Name + "作业内容…",
            Padding = new Thickness(10, 6),
        };
        AutomationProperties.SetName(box, subject.Name + " 作业内容");
        editors[subjectId] = box;
        box.GotFocus += (_, _) => activeSubject = subjectId;
        box.TextChanged += (_, _) => OnEntryTextChanged(subjectId, box);
        box.KeyUp += (_, _) => OnSelectionChanged(subjectId, box);
        box.LostFocus += (_, _) => CaptureSelection(subjectId, box);

        var preview = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontFamily = EditorFont,
            Foreground = PreviewForegroundBrush,
            MinHeight = 68,
            IsVisible = false,
        };
        previews[subjectId] = preview;

        var previewToggle = TouchStyles.Button(previewing.Contains(subjectId) ? "编辑" : "预览", 64, 36);
        previewToggle.FontSize = 14;
        previewToggle.Margin = new Thickness(8, 0, 0, 0);
        previewToggle.VerticalAlignment = VerticalAlignment.Top;
        previewToggle.Click += (_, _) => TogglePreview(subjectId);
        previewToggles[subjectId] = previewToggle;
        UpdatePreviewToggleLabel(subjectId);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        body.Children.Add(box);
        body.Children.Add(preview);
        Grid.SetColumn(previewToggle, 1);
        body.Children.Add(previewToggle);

        var label = new Border
        {
            Width = 88,
            Background = new SolidColorBrush(Color.FromArgb(40, accent.R, accent.G, accent.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(150, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(0, 0, 2, 0),
            CornerRadius = new CornerRadius(10, 0, 0, 10),
            Child = new TextBlock
            {
                Text = subject.Name,
                FontFamily = EditorFont,
                FontSize = subject.Name.Length <= 4 ? 22 : subject.Name.Length <= 8 ? 18 : 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(accent),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4),
            },
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("88,*") };
        grid.Children.Add(label);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);

        UpdatePreview(subjectId);

        return new Border
        {
            Background = new SolidColorBrush(Surface),
            BorderBrush = new SolidColorBrush(Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = grid,
        };
    }

    private void UpdatePreviewToggleLabel(string subjectId)
    {
        if (!previewToggles.TryGetValue(subjectId, out var toggle))
        {
            return;
        }

        var inPreview = previewing.Contains(subjectId);
        toggle.Content = inPreview ? "编辑" : "预览";
        AutomationProperties.SetName(toggle, (inPreview ? "切回编辑 " : "预览 ") + SubjectCatalog.DisplayName(session.Settings, subjectId));
        ToolTip.SetTip(toggle, inPreview ? "切回纯文本编辑" : "查看富文本预览");
    }

    private void TogglePreview(string subjectId)
    {
        if (previewing.Contains(subjectId))
        {
            previewing.Remove(subjectId);
        }
        else
        {
            previewing.Add(subjectId);
        }

        UpdatePreviewToggleLabel(subjectId);
        UpdatePreview(subjectId);

        if (!previewing.Contains(subjectId) && editors.TryGetValue(subjectId, out var box))
        {
            activeSubject = subjectId;
            ApplyStoredSelection(subjectId);
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (!disposed && !previewing.Contains(subjectId) && editors.TryGetValue(subjectId, out var current) && current.IsAttachedToVisualTree())
                    {
                        current.Focus();
                    }
                },
                DispatcherPriority.Input);
        }
    }

    private void UpdatePreview(string subjectId)
    {
        if (!previews.TryGetValue(subjectId, out var preview) || !buffers.TryGetValue(subjectId, out var buffer))
        {
            return;
        }

        var inPreview = previewing.Contains(subjectId);
        if (editors.TryGetValue(subjectId, out var box))
        {
            box.IsVisible = !inPreview;
        }

        preview.IsVisible = inPreview;
        if (!inPreview)
        {
            return;
        }

        if (buffer.Text.Length == 0)
        {
            preview.Foreground = MutedBrush;
            RichTextRenderer.Apply(preview, [new RichRun { Text = "此科目暂无内容。切回编辑后输入。" }], 20);
        }
        else
        {
            preview.Foreground = PreviewForegroundBrush;
            RichTextRenderer.Apply(preview, buffer.Runs, 20);
        }
    }

    /// <summary>按会话真实状态与本地导航冻结刷新编辑、格式、导航按钮；新代 Release 过渡后由 OnSaveStatusChanged 重新放行。</summary>
    private void ApplyInteractionState()
    {
        if (disposed)
        {
            return;
        }

        var transitioning = navigationHolds > 0 || session.IsTransitioning;
        var writable = session.IsContentWritable && !transitioning;
        foreach (var box in editors.Values)
        {
            box.IsReadOnly = !writable;
        }

        formatPanel.IsEnabled = writable;
        var navBlocked = transitioning || session.IsStopFrozen || !session.IsContentWritable;
        previousDayButton.IsEnabled = !navBlocked && HomeworkBoardSession.TryMoveDate(session.CurrentDate, -1, out _);
        nextDayButton.IsEnabled = !navBlocked && HomeworkBoardSession.TryMoveDate(session.CurrentDate, 1, out _);
        todayButton.IsEnabled = !navBlocked;
        dateButton.IsEnabled = !navBlocked;
    }

    /// <summary>切日前把输入框里已完成、但可能尚未通过 TextChanged 入缓冲的文本原样提交到当前日期，再由会话快照保存。</summary>
    private void FlushEditorInputsBeforeNavigation()
    {
        if (!session.IsContentWritable || session.IsStopFrozen)
        {
            return;
        }

        foreach (var pair in editors)
        {
            if (!buffers.TryGetValue(pair.Key, out var buffer))
            {
                continue;
            }
            if (string.Equals(buffer.Text, pair.Value.Text, StringComparison.Ordinal))
            {
                continue;
            }

            buffer.UpdateText(pair.Value.Text);
            SyncEntry(pair.Key, buffer);
            UpdatePreview(pair.Key);
            session.SaveDebounced();
        }
    }

    /// <summary>过渡期间输入框若仍收到未经会话接受的文本（例如迟到的输入事件），恢复为已提交缓冲内容，保持界面与数据一致。</summary>
    private void RevertUnacceptedText(TextBox box, string acceptedText)
    {
        if (string.Equals(box.Text, acceptedText, StringComparison.Ordinal))
        {
            return;
        }

        var start = Math.Min(box.SelectionStart, box.SelectionEnd);
        var end = Math.Max(box.SelectionStart, box.SelectionEnd);
        suppress = true;
        try
        {
            box.Text = acceptedText;
            box.SelectionStart = Math.Min(start, acceptedText.Length);
            box.SelectionEnd = Math.Min(end, acceptedText.Length);
        }
        finally
        {
            suppress = false;
        }
    }

    private void OnEntryTextChanged(string subjectId, TextBox box)
    {
        if (disposed || suppress || !editors.TryGetValue(subjectId, out var current) || !ReferenceEquals(current, box))
        {
            return;
        }

        if (!buffers.TryGetValue(subjectId, out var buffer))
        {
            return;
        }

        // TextBox 换模板/重建视觉树时可能对同一文本再发一次 TextChanged；没有真实修改就不能触发保存。
        if (string.Equals(buffer.Text, box.Text, StringComparison.Ordinal))
        {
            return;
        }

        if (navigationHolds > 0 || session.IsTransitioning || session.IsStopFrozen || !session.IsContentWritable)
        {
            // 冻结后到达的旧控件/迟到事件按当前代拒绝：不写入 buffer，不保存到新日，也把未接受的可见文字还原为已提交内容。
            RevertUnacceptedText(box, buffer.Text);
            return;
        }

        activeSubject = subjectId;
        selectionAnchors.Remove(subjectId);
        buffer.UpdateText(box.Text);
        SyncEntry(subjectId, buffer);
        UpdatePreview(subjectId);
        session.SaveDebounced();
    }

    private void OnSelectionChanged(string subjectId, TextBox box)
    {
        if (disposed || suppress || !editors.TryGetValue(subjectId, out var current) || !ReferenceEquals(current, box))
        {
            return;
        }

        var low = Math.Min(box.SelectionStart, box.SelectionEnd);
        var high = Math.Max(box.SelectionStart, box.SelectionEnd);
        if (high > low)
        {
            // Avalonia 允许反向拖选：起点可能大于终点，锚点始终存储并裁剪有序两端。
            selectionAnchors[subjectId] = new TextRange(low, high);
        }
        else if (box.IsFocused)
        {
            // 用户自己在编辑框里取消了选区：旧锚点作废，不能再悄悄作用于旧范围。
            selectionAnchors.Remove(subjectId);
        }
    }

    private void CaptureSelection(string subjectId, TextBox box)
    {
        if (disposed || suppress || !editors.TryGetValue(subjectId, out var current) || !ReferenceEquals(current, box))
        {
            return;
        }

        var low = Math.Min(box.SelectionStart, box.SelectionEnd);
        var high = Math.Max(box.SelectionStart, box.SelectionEnd);
        if (high > low)
        {
            selectionAnchors[subjectId] = new TextRange(low, high);
        }
        else
        {
            selectionAnchors.Remove(subjectId);
        }
    }

    /// <summary>鼠标按下格式按钮前先记下当前选区，之后按钮获得焦点、选区坍缩也不丢锚点。</summary>
    private void RememberActiveSelection()
    {
        if (disposed || activeSubject is not { } id || !editors.TryGetValue(id, out var box))
        {
            return;
        }

        var low = Math.Min(box.SelectionStart, box.SelectionEnd);
        var high = Math.Max(box.SelectionStart, box.SelectionEnd);
        if (high > low)
        {
            selectionAnchors[id] = new TextRange(low, high);
        }
        else if (box.IsFocused)
        {
            // 用户把选区收成了光标：旧的显式锚点立即作废，点击色块不能偷偷作用于旧范围。
            selectionAnchors.Remove(id);
        }
    }

    private void SyncEntry(string subjectId, RichTextBuffer buffer)
    {
        if (session.IsStopFrozen || !session.IsContentWritable)
        {
            return;
        }

        var entry = session.Day.Entry(subjectId);
        if (entry is null)
        {
            entry = new HomeworkEntry { SubjectId = subjectId };
            session.Day.Entries.Add(entry);
        }

        entry.Runs = buffer.Snapshot();
    }

    private void ApplyFormat(Func<RichTextBuffer, int, int, bool> apply)
    {
        if (disposed)
        {
            return;
        }
        if (navigationHolds > 0 || session.IsTransitioning)
        {
            SetStatus("正在切换日期，请稍候；格式修改尚未应用。");
            return;
        }
        if (session.IsStopFrozen)
        {
            SetStatus("正在准备保存并退出，请稍候；若保存失败可继续编辑。");
            return;
        }
        if (!session.IsContentWritable)
        {
            SetStatus("当前作业只读：请先重试读取，确认原始文件可用后再编辑。");
            return;
        }

        if (activeSubject is null)
        {
            SetStatus("请先点进一个科目的输入框，选中要设置的文字。");
            return;
        }

        if (!editors.TryGetValue(activeSubject, out var box) || !buffers.TryGetValue(activeSubject, out var buffer))
        {
            return;
        }

        if (!TryGetSelection(activeSubject, box, buffer, out var start, out var length))
        {
            return;
        }

        if (!apply(buffer, start, length))
        {
            SetStatus("所选文字已变化，请重新选中后再设置格式。");
            return;
        }

        SyncEntry(activeSubject, buffer);
        UpdatePreview(activeSubject);
        session.SaveDebounced();

        // 格式只改样式不改文本长度：把显式锚点写回编辑框，局部刷新后仍选着同一段。
        selectionAnchors[activeSubject] = new TextRange(start, start + length);
        if (!previewing.Contains(activeSubject))
        {
            // 格式按钮拿到焦点不等于用户换了选区：应用后把焦点与高亮选区还回文本框，
            // 这样选区可见，也能继续用相邻按钮叠加格式。
            box.Focus();
            ApplySelectionRange(box, start, start + length);
        }

        SetStatus("已应用到" + SubjectCatalog.DisplayName(session.Settings, activeSubject) + "第 "
            + (start + 1).ToString(CultureInfo.InvariantCulture) + " 字起共 "
            + length.ToString(CultureInfo.InvariantCulture) + " 字；不会自动作用于整段。");
    }

    private bool TryGetSelection(string subjectId, TextBox box, RichTextBuffer buffer, out int start, out int length)
    {
        start = 0;
        length = 0;
        var begin = box.SelectionStart;
        var end = box.SelectionEnd;

        if (end != begin)
        {
            var low = Math.Min(begin, end);
            var high = Math.Max(begin, end);
            selectionAnchors[subjectId] = new TextRange(low, high);
            begin = low;
            end = high;
        }
        else if (selectionAnchors.TryGetValue(subjectId, out var anchor))
        {
            begin = anchor.Start;
            end = anchor.End;
        }
        else
        {
            SetStatus("请先选中要设置的文字；无选区时不会默认作用于整段。");
            return false;
        }

        // 先计算有序 min/max 再裁剪，不能先重写 begin 让 Math.Max 丢掉反向选区。
        var clampBegin = Math.Clamp(Math.Min(begin, end), 0, buffer.Text.Length);
        var clampEnd = Math.Clamp(Math.Max(begin, end), 0, buffer.Text.Length);
        if (clampEnd <= clampBegin)
        {
            selectionAnchors.Remove(subjectId);
            SetStatus("请先选中要设置的文字；无选区时不会默认作用于整段。");
            return false;
        }

        start = clampBegin;
        length = clampEnd - clampBegin;
        return true;
    }

    private async Task<bool> NavigateToAsync(DateOnly date)
    {
        if (disposed || navigationHolds > 0 || session.IsTransitioning || session.IsStopFrozen) return false;
        if (date == session.CurrentDate) return true;
        if (!session.IsContentWritable || !session.IsSettingsWritable)
        {
            SetStatus("当前作业只读：请先重新载入或恢复数据后再切换日期。");
            return false;
        }

        // 在接受切日操作的同一 UI 时刻：提交已完成输入并同步冻结编辑、格式与重复导航。
        FlushEditorInputsBeforeNavigation();
        var focusBefore = CaptureEditorFocusState();
        SetStatus("正在保存当前日期并切换到 " + DescribeDate(date) + "…");
        var succeeded = false;
        string? failure = null;
        try
        {
            succeeded = await session.GoToDayAsync(date).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }
        finally
        {
            if (!disposed && !succeeded)
            {
                // 失败：原文、选区和可编辑性全部复原；会话已回到原日原代，新代控件不会被旧文本污染。
                suppress = true;
                try
                {
                    foreach (var pair in editors)
                    {
                        if (buffers.TryGetValue(pair.Key, out var buffer) && !string.Equals(pair.Value.Text, buffer.Text, StringComparison.Ordinal))
                        {
                            pair.Value.Text = buffer.Text;
                        }
                    }
                }
                finally
                {
                    suppress = false;
                }
            }
            if (!disposed) ApplyInteractionState();
        }

        if (!succeeded && !disposed)
        {
            if (focusBefore is { } state && editors.TryGetValue(state.SubjectId, out var box))
            {
                box.Focus();
                ApplySelectionRange(box, state.Start, state.End);
            }
            SetStatus("无法切换到 " + DescribeDate(date) + "：" + (failure ?? session.LastError ?? "当前日期保存失败，请先点重试。"));
        }
        return succeeded;
    }

    private async Task ShowFullScreenAsync()
    {
        await session.SaveAsync().ConfigureAwait(true);
        if (!disposed) windows.Show();
    }

    private void SetStatus(string text) => statusLabel.Text = text;

    // ---------------------------------------------------------------------
    // 弹层（日历 / 历史留档 / 设置）共用：固定标题、返回编辑、Esc 关闭、
    // Tab 循环、底层禁用、还焦与短窗内容滚动。
    // ---------------------------------------------------------------------

    private void PresentOverlay(string title, Control content, Control? initialFocus, double maxWidth)
    {
        if (disposed || session.IsStopFrozen || overlay.IsVisible)
        {
            return;
        }

        overlayFocusReturn = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        overlay.Children.Clear();

        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 26,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var close = TouchStyles.Button("返回编辑", 128, 48);
        AutomationProperties.SetName(close, "返回编辑，关闭弹层");
        close.Click += (_, _) => CloseOverlay();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(titleBlock);
        Grid.SetColumn(close, 1);
        header.Children.Add(close);
        header.Margin = new Thickness(0, 0, 0, 12);

        overlayMessage = new TextBlock
        {
            Foreground = DangerBrush,
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
            Margin = new Thickness(0, 8, 0, 0),
        };

        var shell = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        shell.Children.Add(header);
        Grid.SetRow(content, 1);
        shell.Children.Add(content);
        Grid.SetRow(overlayMessage, 2);
        shell.Children.Add(overlayMessage);

        var sheet = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#12121A")),
            BorderBrush = new SolidColorBrush(Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(24),
            Margin = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            MaxWidth = maxWidth,
            Child = shell,
        };
        KeyboardNavigation.SetTabNavigation(sheet, KeyboardNavigationMode.Cycle);
        overlay.Children.Add(sheet);
        overlay.IsVisible = true;
        mainSurface.IsEnabled = false;

        Dispatcher.UIThread.Post(
            () => FocusOverlayControl(initialFocus),
            DispatcherPriority.Input);
    }

    private void FocusOverlayControl(Control? preferred)
    {
        if (disposed || !overlay.IsVisible)
        {
            return;
        }

        if (preferred is { Focusable: true } && preferred.IsAttachedToVisualTree() && preferred.IsEffectivelyEnabled && preferred.Focus())
        {
            return;
        }

        foreach (var control in GetOverlayFocusables())
        {
            if (control.Focus())
            {
                return;
            }
        }
    }

    private List<Control> GetOverlayFocusables()
    {
        return overlay.GetVisualDescendants()
            .OfType<Control>()
            .Where(control => control.Focusable && control.IsEffectivelyEnabled && control.IsEffectivelyVisible)
            .ToList();
    }

    private void CloseOverlay()
    {
        if (!overlay.IsVisible)
        {
            return;
        }

        ReleaseEmbeddedSettings();
        overlay.Children.Clear();
        overlayMessage = null;
        overlay.IsVisible = false;
        mainSurface.IsEnabled = !session.IsStopFrozen;

        var restore = overlayFocusReturn;
        overlayFocusReturn = null;
        Dispatcher.UIThread.Post(
            () =>
            {
                if (disposed)
                {
                    return;
                }

                if (restore is Control target && target.IsAttachedToVisualTree() && target.IsEffectivelyEnabled)
                {
                    target.Focus();
                    RestoreActiveSelectionRange();
                    return;
                }

                if (activeSubject is { } id && editors.TryGetValue(id, out var box) && box.IsAttachedToVisualTree())
                {
                    box.Focus();
                    ApplyStoredSelection(id);
                    return;
                }

                dateButton.Focus();
            },
            DispatcherPriority.Input);
    }

    private void SetOverlayMessage(string? text)
    {
        if (overlayMessage is null)
        {
            return;
        }

        overlayMessage.Text = text ?? string.Empty;
        overlayMessage.IsVisible = !string.IsNullOrWhiteSpace(text);
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (disposed || !overlay.IsVisible)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseOverlay();
            return;
        }

        if (e.Key != Key.Tab)
        {
            return;
        }

        var focusables = GetOverlayFocusables();
        if (focusables.Count == 0)
        {
            e.Handled = true;
            return;
        }

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        var index = focused is null ? -1 : focusables.IndexOf(focused);
        var backwards = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        var next = index < 0
            ? (backwards ? focusables.Count - 1 : 0)
            : (index + (backwards ? -1 : 1) + focusables.Count) % focusables.Count;
        focusables[next].Focus();
        e.Handled = true;
    }

    // ---------------------------------------------------------------------
    // 日历
    // ---------------------------------------------------------------------

    private void ShowDatePicker()
    {
        if (disposed || overlay.IsVisible)
        {
            return;
        }

        ReleaseEmbeddedSettings();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var month = new DateOnly(session.CurrentDate.Year, session.CurrentDate.Month, 1);
        var monthLabel = new TextBlock
        {
            FontSize = 24,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0),
        };
        var daysHost = new StackPanel { Spacing = 4 };
        Button? focusTarget = null;

        var previousYear = TouchStyles.IconButton("«", "上一年", 48);
        var previousMonth = TouchStyles.IconButton("‹", "上个月", 48);
        var nextMonth = TouchStyles.IconButton("›", "下个月", 48);
        var nextYear = TouchStyles.IconButton("»", "下一年", 48);

        void Rebuild()
        {
            monthLabel.Text = month.ToString("yyyy 年 M 月", CultureInfo.InvariantCulture);
            daysHost.Children.Clear();
            focusTarget = null;

            var weekHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*") };
            var names = new[] { "一", "二", "三", "四", "五", "六", "日" };
            for (var i = 0; i < names.Length; i++)
            {
                var label = new TextBlock
                {
                    Text = names[i],
                    FontSize = 14,
                    Foreground = MutedBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                Grid.SetColumn(label, i);
                weekHeader.Children.Add(label);
            }

            daysHost.Children.Add(weekHeader);

            var offset = ((int)month.DayOfWeek + 6) % 7;
            var daysInMonth = DateTime.DaysInMonth(month.Year, month.Month);
            var rowCount = (offset + daysInMonth + 6) / 7;
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*") };
            for (var row = 0; row < rowCount; row++)
            {
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            }

            Button? firstDay = null;
            for (var day = 1; day <= daysInMonth; day++)
            {
                var cell = offset + day - 1;
                var target = new DateOnly(month.Year, month.Month, day);
                var isSelected = target == session.CurrentDate;
                var isToday = target == today;

                var dayButton = new Button
                {
                    Content = day.ToString(CultureInfo.InvariantCulture),
                    FontSize = 17,
                    MinHeight = 52,
                    Padding = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Background = isSelected ? SelectedFillBrush : DayFillBrush,
                    Foreground = isSelected ? Brushes.White : Brushes.White,
                    FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal,
                    BorderBrush = isToday ? TodayOutlineBrush : new SolidColorBrush(Border),
                    BorderThickness = isToday ? new Thickness(2) : new Thickness(1),
                    Margin = new Thickness(0),
                };
                AutomationProperties.SetName(
                    dayButton,
                    target.ToString("yyyy 年 M 月 d 日", CultureInfo.InvariantCulture) + " " + Weekday(target)
                    + (isToday ? "，今天" : string.Empty)
                    + (isSelected ? "，当前选定日期" : string.Empty));
                ToolTip.SetTip(
                    dayButton,
                    (isToday ? "今天 · " : string.Empty) + (isSelected ? "当前日期 · " : string.Empty)
                    + target.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

                var focusFrame = new Border
                {
                    BorderBrush = Brushes.Transparent,
                    BorderThickness = new Thickness(3),
                    CornerRadius = new CornerRadius(10),
                    Margin = new Thickness(2),
                    Child = dayButton,
                };
                dayButton.GotFocus += (_, _) => focusFrame.BorderBrush = AccentBrush;
                dayButton.LostFocus += (_, _) => focusFrame.BorderBrush = Brushes.Transparent;
                dayButton.Click += async (_, _) =>
                {
                    if (await NavigateToAsync(target).ConfigureAwait(true))
                    {
                        if (!disposed) CloseOverlay();
                    }
                    else if (!disposed)
                    {
                        SetOverlayMessage("无法切换到 " + DescribeDate(target) + "：" + (session.LastError ?? "当前日期保存失败，请先点“重试”。"));
                    }
                };

                var cellGrid = new Grid { Margin = new Thickness(2) };
                cellGrid.Children.Add(focusFrame);
                Grid.SetRow(focusFrame, 0);
                Grid.SetColumn(focusFrame, 0);
                grid.Children.Add(cellGrid);
                Grid.SetRow(cellGrid, cell / 7);
                Grid.SetColumn(cellGrid, cell % 7);
                firstDay ??= dayButton;
                if (isSelected)
                {
                    focusTarget = dayButton;
                }
            }

            focusTarget ??= firstDay;
            daysHost.Children.Add(grid);
            daysHost.Children.Add(new TextBlock
            {
                Text = "蓝色实底：当前日期　橙色轮廓：今天　蓝色外框：键盘焦点",
                FontSize = 13,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 8, 0, 0),
            });
        }

        void ChangeMonth(int delta)
        {
            SetOverlayMessage(null);
            try
            {
                month = month.AddMonths(delta);
            }
            catch (ArgumentOutOfRangeException)
            {
                return;
            }

            Rebuild();
            Dispatcher.UIThread.Post(
                () => { if (overlay.IsVisible) FocusOverlayControl(focusTarget); },
                DispatcherPriority.Input);
        }

        previousMonth.Click += (_, _) => ChangeMonth(-1);
        nextMonth.Click += (_, _) => ChangeMonth(1);
        previousYear.Click += (_, _) => ChangeMonth(-12);
        nextYear.Click += (_, _) => ChangeMonth(12);
        Rebuild();

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto") };
        top.Children.Add(previousYear);
        Grid.SetColumn(previousMonth, 1);
        top.Children.Add(previousMonth);
        Grid.SetColumn(monthLabel, 2);
        top.Children.Add(monthLabel);
        Grid.SetColumn(nextMonth, 3);
        top.Children.Add(nextMonth);
        Grid.SetColumn(nextYear, 4);
        top.Children.Add(nextYear);

        var page = new StackPanel { Spacing = 10 };
        page.Children.Add(top);
        page.Children.Add(daysHost);

        var scroll = new ScrollViewer
        {
            Content = page,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 10, 0),
        };

        PresentOverlay("选择日期", scroll, focusTarget, 760);
    }

    // ---------------------------------------------------------------------
    // 历史留档：只读展开查看；明确的「切到这一天」才改变当前日期。
    // ---------------------------------------------------------------------

    private void ShowHistoryOverlay()
    {
        if (disposed || overlay.IsVisible)
        {
            return;
        }

        ReleaseEmbeddedSettings();
        var dates = session.Store.ListArchivedDays();
        var list = new StackPanel { Spacing = 8 };
        Button? firstFocus = null;

        if (dates.Count == 0)
        {
            list.Children.Add(new TextBlock
            {
                Text = "暂无历史留档。编辑作业并保存后，这里会按日期列出；当前编辑中的内容不会因此改变。",
                FontSize = 18,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            foreach (var yearGroup in dates.GroupBy(date => date.Year))
            {
                list.Children.Add(new TextBlock
                {
                    Text = yearGroup.Key.ToString(CultureInfo.InvariantCulture) + " 年 · " + yearGroup.Count().ToString(CultureInfo.InvariantCulture) + " 天",
                    FontSize = 18,
                    FontWeight = FontWeight.SemiBold,
                    Margin = new Thickness(0, 4, 0, 0),
                });

                foreach (var date in yearGroup)
                {
                    var summary = session.Store.ReadArchivedSummary(date);
                    var isCurrent = date == session.CurrentDate;
                    var detailsHost = new StackPanel
                    {
                        Spacing = 6,
                        IsVisible = false,
                        Margin = new Thickness(0, 8, 0, 0),
                    };

                    var info = new StackPanel { Spacing = 2 };
                    var heading = new TextBlock
                    {
                        Text = date.ToString("yyyy 年 M 月 d 日", CultureInfo.InvariantCulture) + " " + Weekday(date)
                            + (summary is null
                                ? " · 读取失败"
                                : " · 已填 " + summary.FilledSubjects.ToString(CultureInfo.InvariantCulture) + " 科")
                            + (isCurrent ? " · 当前日期" : string.Empty),
                        FontSize = 17,
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                    };
                    info.Children.Add(heading);

                    var summaryText = new TextBlock
                    {
                        FontSize = 14,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = summary is null ? DangerBrush : MutedBrush,
                        Text = summary is null
                            ? "读取失败：文件损坏或无权限。不会把它当作空记录，也不会自动恢复或覆盖。"
                            : summary.FilledSubjects == 0
                                ? "这份存档没有已填的作业内容。"
                                : summary.Preview,
                    };
                    info.Children.Add(summaryText);

                    var actions = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        VerticalAlignment = VerticalAlignment.Top,
                    };
                    Button? switchButton = null;
                    if (summary is not null)
                    {
                        var expand = TouchStyles.Button("展开查看", 104, 44);
                        expand.FontSize = 14;
                        AutomationProperties.SetName(expand, "只读展开查看 " + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                        Button? switchRef = null;
                        var loaded = false;
                        expand.Click += (_, _) =>
                        {
                            if (loaded)
                            {
                                detailsHost.IsVisible = !detailsHost.IsVisible;
                                expand.Content = detailsHost.IsVisible ? "收起" : "展开查看";
                                return;
                            }

                            var day = session.Store.ReadArchivedDay(date, out var readError);
                            if (day is null)
                            {
                                detailsHost.Children.Clear();
                                detailsHost.Children.Add(new TextBlock
                                {
                                    Text = "无法读取这份存档：" + (readError ?? "未知错误") + "。不会自动用备份覆写。",
                                    FontSize = 14,
                                    Foreground = DangerBrush,
                                    TextWrapping = TextWrapping.Wrap,
                                });
                                detailsHost.IsVisible = true;
                                expand.Content = "重试读取";
                                if (switchRef is not null)
                                {
                                    switchRef.IsEnabled = false;
                                }

                                return;
                            }

                            loaded = true;
                            detailsHost.Children.Clear();
                            detailsHost.Children.Add(BuildArchivedDetails(day));
                            detailsHost.IsVisible = true;
                            expand.Content = "收起";
                            if (switchRef is not null)
                            {
                                switchRef.IsEnabled = true;
                            }
                        };
                        actions.Children.Add(expand);
                        firstFocus ??= expand;

                        if (!isCurrent)
                        {
                            switchButton = TouchStyles.Button("切到这一天编辑", 148, 44);
                            switchButton.FontSize = 14;
                            AutomationProperties.SetName(switchButton, "切换到 " + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 编辑");
                            switchButton.Click += async (_, _) =>
                            {
                                if (await NavigateToAsync(date).ConfigureAwait(true))
                                {
                                    if (!disposed) CloseOverlay();
                                }
                                else if (!disposed)
                                {
                                    SetOverlayMessage("无法切换到 " + DescribeDate(date) + "：" + (session.LastError ?? "当前日期保存失败，请先点重试。"));
                                }
                            };
                            switchRef = switchButton;
                            actions.Children.Add(switchButton);
                        }
                    }

                    var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                    top.Children.Add(info);
                    Grid.SetColumn(actions, 1);
                    top.Children.Add(actions);

                    var body = new StackPanel();
                    body.Children.Add(top);
                    body.Children.Add(detailsHost);

                    list.Children.Add(new Border
                    {
                        Background = new SolidColorBrush(Color.Parse("#1E1E26")),
                        BorderBrush = new SolidColorBrush(Border),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(12),
                        Child = body,
                    });
                }
            }
        }

        var scroll = new ScrollViewer
        {
            Content = list,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 10, 0),
        };
        PresentOverlay("历史留档", scroll, firstFocus, 940);
    }

    private Control BuildArchivedDetails(HomeworkDay day)
    {
        var panel = new StackPanel { Spacing = 6 };
        if (!string.IsNullOrWhiteSpace(day.ClassName))
        {
            panel.Children.Add(new TextBlock
            {
                Text = "存档中的班级：" + day.ClassName,
                FontSize = 13,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var ids = session.Settings.VisibleSubjects.ToList();
        foreach (var entry in day.Entries)
        {
            if (!ids.Contains(entry.SubjectId, StringComparer.Ordinal))
            {
                ids.Add(entry.SubjectId);
            }
        }

        var any = false;
        foreach (var id in ids)
        {
            var entry = day.Entry(id);
            if (entry is null || string.IsNullOrWhiteSpace(entry.PlainText))
            {
                continue;
            }

            any = true;
            var block = new StackPanel { Spacing = 2 };
            block.Children.Add(new TextBlock
            {
                Text = SubjectCatalog.DisplayName(session.Settings, id),
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = AccentBrush,
            });
            var body = new TextBlock
            {
                FontFamily = EditorFont,
                FontSize = 16,
                Foreground = PreviewForegroundBrush,
                TextWrapping = TextWrapping.Wrap,
            };
            RichTextRenderer.Apply(body, entry.Runs, 16);
            block.Children.Add(body);
            panel.Children.Add(block);
        }

        if (!any)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "这份存档没有可显示的作业内容。",
                FontSize = 14,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        return panel;
    }

    // ---------------------------------------------------------------------
    // 设置与导出
    // ---------------------------------------------------------------------

    private async Task ExportImageAsync()
    {
        if (exporting)
        {
            return;
        }

        exporting = true;
        var cancellation = new CancellationTokenSource();
        exportCancellation = cancellation;
        SetStatus("正在导出图片…");
        try
        {
            await session.SaveAsync().ConfigureAwait(true);
            var saveFailed = session.SaveStatus.Phase == HomeworkSavePhase.Failed;
            var result = await windows.ExportImageAsync(cancellation.Token);
            if (result.Errors.Count > 0)
            {
                session.Logger.Warning("作业看板导出图片失败：" + string.Join("；", result.Errors));
            }

            if (result.BatchDirectory is not null && Directory.Exists(result.BatchDirectory))
            {
                lastExportDirectory = result.BatchDirectory;
                if (openExportButton is not null)
                {
                    openExportButton.IsEnabled = true;
                }
            }

            var text = result.StatusText;
            SetStatus(saveFailed ? "作业保存失败，尚未落盘；" + text : text);
        }
        catch (Exception ex)
        {
            SetStatus("导出图片失败：" + ex.Message);
            session.Logger.Warning("作业看板导出图片失败：" + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(exportCancellation, cancellation))
            {
                exportCancellation = null;
            }

            cancellation.Dispose();
            exporting = false;
        }
    }

    private void OpenExportDirectory()
    {
        if (lastExportDirectory is null || !Directory.Exists(lastExportDirectory))
        {
            SetStatus("导出目录已不存在。");
            if (openExportButton is not null)
            {
                openExportButton.IsEnabled = false;
            }

            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(lastExportDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus("无法打开导出目录：" + ex.Message);
        }
    }

    /// <summary>
    /// P0-3 的显式恢复人工入口：仅当设置或当前日读取状态明确为损坏时出现。让用户主动选择可信的有效副本；
    /// 不自动接管损坏原件，不在占用/高版本状态下绕过保护，恢复成功后重新走真实 Load 解锁写权限。
    /// </summary>
    private async Task RecoverFromFileAsync()
    {
        if (disposed || recovering) return;
        var settingsCorrupt = session.SettingsLoadStatus == HomeworkReadStatus.Corrupt;
        var dayCorrupt = session.DayLoadStatus == HomeworkReadStatus.Corrupt;
        if (!settingsCorrupt && !dayCorrupt) return;
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null)
        {
            SetStatus("当前窗口不可用，无法打开文件选择器；数据未改变。");
            return;
        }

        recovering = true;
        recoveryButton.IsEnabled = false;
        try
        {
            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = settingsCorrupt ? "选择有效的设置副本" : "选择有效的当天作业副本",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("JSON 或备份副本") { Patterns = new[] { "*.json", "*.bak", "*.bad", "*.txt" } },
                    FilePickerFileTypes.All,
                },
            });
            var file = files.FirstOrDefault();
            if (file is null || disposed) return;
            if (!file.Path.IsFile)
            {
                SetStatus("所选位置不是本机文件，未作任何更改。");
                return;
            }

            var sourcePath = file.Path.LocalPath;
            var result = settingsCorrupt
                ? session.Store.TryRestoreSettingsFromFile(sourcePath)
                : session.Store.TryRestoreDayFromFile(session.CurrentDate, sourcePath);
            if (!result.Restored)
            {
                SetStatus(result.Error ?? "显式恢复未完成，数据未改变。");
                return;
            }

            var reloaded = session.Load();
            var preserved = new[] { result.PreservedMainPath, result.PreservedBackupPath }
                .Where(path => !string.IsNullOrEmpty(path))
                .Select(path => Path.GetFileName(path!))
                .ToArray();
            var message = settingsCorrupt ? "已从所选文件验证并恢复设置。" : "已从所选文件验证并恢复当天作业。";
            if (preserved.Length > 0)
                message += " 原损坏文件已另存：" + string.Join("、", preserved) + "。";
            if (!reloaded)
                message += " 对应文件已恢复，但仍有其他数据只读；请按新的状态提示处理。";
            SetStatus(message);
        }
        catch (Exception ex)
        {
            if (!disposed) SetStatus("显式恢复未完成：" + ex.Message);
        }
        finally
        {
            recovering = false;
            if (!disposed)
            {
                recoveryButton.IsEnabled = true;
                UpdateRecoveryButton();
            }
        }
    }

    private void UpdateRecoveryButton()
    {
        var settingsCorrupt = session.SettingsLoadStatus == HomeworkReadStatus.Corrupt;
        var dayCorrupt = session.DayLoadStatus == HomeworkReadStatus.Corrupt;
        recoveryButton.IsVisible = settingsCorrupt || dayCorrupt;
        if (!recoveryButton.IsVisible)
        {
            recoveryButton.Content = "恢复设置…";
            return;
        }

        recoveryButton.Content = settingsCorrupt ? "恢复设置…" : "恢复当天作业…";
        var name = settingsCorrupt ? "从用户选择的有效文件显式恢复设置" : "从用户选择的有效文件显式恢复当天作业";
        AutomationProperties.SetName(recoveryButton, name);
        ToolTip.SetTip(recoveryButton, "仅在明确选择有效副本后恢复；原损坏文件会另存保留。文件选择器取消不会改变数据。");
    }


    /// <summary>只读对照外部磁盘原文与内存完整草稿；三项操作都要用户明确点击，取消/失败不清草稿。</summary>
    private void ShowConflictOverlay()
    {
        if (disposed || overlay.IsVisible) return;
        var info = session.Conflict;
        if (info is null) { SetStatus("当前没有待处理的外部写入冲突。"); return; }
        var diskText = info.DiskKind switch
        {
            "file" => info.DiskText,
            "empty" => "（外部文件存在但为空，0 字节。）",
            "missing" => "（外部文件已删除，当前不存在。）",
            "directory" => "（目标路径是目录，不是作业文件。）",
            _ => info.DiskText,
        };
        var diskView = new TextBox { Text = diskText, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 310, FontSize = 13 };
        var draftView = new TextBox { Text = session.LocalDraftPreview, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 310, FontSize = 13 };
        AutomationProperties.SetName(diskView, "外部磁盘内容，只读");
        AutomationProperties.SetName(draftView, "本地内存草稿，只读");
        var compare = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Height = 350 };
        var left = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        left.Children.Add(new TextBlock { Text = "外部磁盘版本（只读）", FontSize = 16, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        left.Children.Add(diskView);
        var right = new StackPanel { Margin = new Thickness(6, 0, 0, 0) };
        right.Children.Add(new TextBlock { Text = "内存草稿（尚未落盘，只读）", FontSize = 16, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        right.Children.Add(draftView);
        Grid.SetColumn(right, 1);
        compare.Children.Add(left); compare.Children.Add(right);
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock { Text = "外部内容与本地草稿不同，普通保存已停止。请先对照；以下选择不会自动发生。", TextWrapping = TextWrapping.Wrap });
        if (info.DiskKind is "file" or "empty") content.Children.Add(new TextBlock { Text = "外部现场 " + (info.DiskKind == "empty" ? "为空，未被复制为非空副本。" : (info.PreservedCopyPath is null ? "未能另存：" + (info.PreservationError ?? "原因未知") : "已另存为：" + info.PreservedCopyPath)), TextWrapping = TextWrapping.Wrap });
        else content.Children.Add(new TextBlock { Text = info.PreservationError ?? info.DiskText, TextWrapping = TextWrapping.Wrap });
        if (info.DiskKind == "missing")
            content.Children.Add(new TextBlock
            {
                Text = "确认接受删除只放弃当前日期的内存正文，仍保留设置修改。执行前会核对旧 .bak；若有，会将原文无覆盖归档到自动恢复范围外的 " + session.Store.RecoveryArchiveDirectory + "，之后重开不会恢复旧内容，归档文件仍可按路径找回。主档意外缺失仍会从有效备份自动恢复。归档失败或确认期间备份变化时不会解除草稿保护。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = MutedBrush,
            });
        content.Children.Add(compare);
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        var save = TouchStyles.Button("另存本地草稿…", 164, 48);
        var confirm = TouchStyles.Button("确认用草稿覆盖", 164, 48);
        var reload = TouchStyles.Button("放弃草稿并重载外部", 196, 48);
        save.Margin = new Thickness(0, 0, 8, 6); confirm.Margin = new Thickness(0, 0, 8, 6); reload.Margin = new Thickness(0, 0, 0, 6);
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false; confirm.IsEnabled = false; reload.IsEnabled = false;
            try
            {
                var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
                if (provider is not { CanSave: true }) { SetOverlayMessage("当前没有可用的保存文件选择器；草稿仍在内存，未改变任何文件。"); return; }
                var suggested = session.Store.SuggestedConflictDraftPath(session.CurrentDate);
                var file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "另存本地完整草稿（新文件）", SuggestedFileName = Path.GetFileName(suggested), DefaultExtension = "json", FileTypeChoices = new[] { new FilePickerFileType("完整作业草稿 JSON") { Patterns = new[] { "*.json" } } } });
                if (file is null || disposed) return;
                if (!file.Path.IsFile) { SetOverlayMessage("所选位置不是本机文件路径，未另存；草稿仍在内存。"); return; }
                var result = await session.SaveLocalDraftCopyAsync(file.Path.LocalPath).ConfigureAwait(true);
                if (disposed) return;
                if (!result.Saved) { SetOverlayMessage(result.Error ?? "草稿另存未完成，内存草稿仍保留。"); return; }
                SetOverlayMessage("草稿已完整另存并回读验证：" + result.Path + "。当前编辑与冲突仍未放弃；不会因另存而自动退出或解除保护。");
                SetStatus("本地草稿已另存并回读验证；正式数据仍未改写。");
            }
            catch (Exception ex) { if (!disposed) SetOverlayMessage("草稿另存未完成：" + ex.Message + "；内存草稿仍保留。"); }
            finally { if (!disposed) { save.IsEnabled = true; confirm.IsEnabled = true; reload.IsEnabled = true; } }
        };
        confirm.Click += async (_, _) =>
        {
            save.IsEnabled = false; confirm.IsEnabled = false; reload.IsEnabled = false;
            try
            {
                if (!await session.ConfirmConflictRecoveryAsync().ConfigureAwait(true))
                {
                    if (disposed) return;
                    if (!session.HasConflict)
                    {
                        // 正文已确认并回读落盘，仅设置未保存：不能说成整体成功，也不能再展示已解除的旧冲突。
                        CloseOverlay();
                        SetStatus("已确认用内存草稿恢复当前日期，正文已回读落盘；设置修改仍未保存：" + (session.SaveStatus.Error ?? session.LastError ?? "请稍后重试。"));
                        return;
                    }
                    SetOverlayMessage(session.LastError ?? "确认未完成，草稿仍在内存且未放弃。");
                    ShowConflictOverlayForChangedBaseline();
                    return;
                }
                if (disposed) return;
                CloseOverlay(); SetStatus("已确认用内存草稿恢复当前日期，并完成回读保存。");
            }
            catch (Exception ex) { if (!disposed) SetOverlayMessage("确认未完成：" + ex.Message + "；内存草稿仍保留。"); }
            finally { if (!disposed) { save.IsEnabled = true; confirm.IsEnabled = true; reload.IsEnabled = true; } }
        };
        var acceptExternalDeletion = false;
        reload.Click += async (_, _) =>
        {
            save.IsEnabled = false; confirm.IsEnabled = false; reload.IsEnabled = false;
            try
            {
                var before = session.Conflict;
                var confirmingDeletion = acceptExternalDeletion && before?.DiskKind == "missing";
                if (!await session.ReloadAfterConflictAsync(confirmingDeletion).ConfigureAwait(true))
                {
                    if (disposed) return;
                    var after = session.Conflict;
                    if (before is not null && after is not null && after.Revision != before.Revision)
                    {
                        ShowConflictOverlayForChangedBaseline();
                        return;
                    }
                    if (after?.DiskKind == "missing" && !acceptExternalDeletion)
                    {
                        acceptExternalDeletion = true;
                        reload.Content = "确认接受删除并清空草稿（旧备份另归档）";
                    }
                    SetOverlayMessage(session.LastError ?? "重新载入未完成，内存草稿未被放弃。");
                    return;
                }
                if (disposed) return;
                CloseOverlay();
                if (confirmingDeletion)
                {
                    var archived = session.LastArchivedBackupPath;
                    SetStatus("已确认接受外部删除并清空该日正文；"
                        + (archived is null ? "没有需要归档的旧备份；" : "旧备份已原样无覆盖归档到自动恢复范围外：" + archived + "；")
                        + "仍保留设置修改，之后的新写入会建立新版本。");
                }
                else SetStatus("已明确放弃该日内存草稿并重新载入外部版本；仍保留设置修改。");
            }
            catch (Exception ex) { if (!disposed) SetOverlayMessage("重新载入未完成：" + ex.Message + "；内存草稿仍保留。"); }
            finally { if (!disposed) { save.IsEnabled = true; confirm.IsEnabled = true; reload.IsEnabled = true; } }
        };
        actions.Children.Add(save); actions.Children.Add(confirm); actions.Children.Add(reload);
        content.Children.Add(actions);
        content.Children.Add(new TextBlock { Text = "确认覆盖前会再次读取并逐字节核对首次现场；如果期间再变化，会重新展示对照并继续阻止自动覆盖。", TextWrapping = TextWrapping.Wrap, Foreground = MutedBrush });
        PresentOverlay("保存冲突：磁盘版本与本地草稿", content, save, 1040);
    }

    private void ShowConflictOverlayForChangedBaseline()
    {
        if (disposed || !overlay.IsVisible) return;
        // 旧 TextBox/按钮不可继续使用；重新打开只读对照（保留原草稿），不把失败当作确认成功。
        CloseOverlay();
        ShowConflictOverlay();
    }

    private void ShowSettingsOverlay()
    {
        if (disposed || overlay.IsVisible)
        {
            return;
        }

        ReleaseEmbeddedSettings();
        var content = new HomeworkSettingsPage(session, showPageTitle: false);
        embeddedSettings = content;
        PresentOverlay("作业设置", content, initialFocus: null, 1100);
    }

    // ---------------------------------------------------------------------
    // 保存状态（按日期）。
    // ---------------------------------------------------------------------

    private void UpdateSaveLabel()
    {
        if (disposed)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateSaveLabel);
            return;
        }

        if (!attached)
        {
            refreshPending = true;
            return;
        }

        UpdateSaveLabelCore();
    }

    private void UpdateSaveLabelCore()
    {
        UpdateRecoveryButton();
        RefreshConflictButton();
        var status = session.SaveStatus;
        if (status.Date != session.CurrentDate)
        {
            saveLabel.Foreground = MutedBrush;
            saveLabel.Text = "正在切换日期…";
            ToolTip.SetTip(saveLabel, null);
            retryButton.IsVisible = false;
            return;
        }

        if (!session.IsContentWritable || !session.IsSettingsWritable)
        {
            var readError = status.Error ?? session.LastError ?? "数据读取失败，当前仅可只读查看。";
            saveLabel.Foreground = DangerBrush;
            saveLabel.Text = "读取失败：" + ShortenError(readError);
            ToolTip.SetTip(saveLabel, readError);
            retryButton.IsVisible = true;
            return;
        }

        switch (status.Phase)
        {
            case HomeworkSavePhase.Failed:
                var error = status.Error ?? session.LastError ?? "保存失败。";
                saveLabel.Foreground = DangerBrush;
                saveLabel.Text = "保存失败：" + ShortenError(error);
                ToolTip.SetTip(saveLabel, error);
                RefreshConflictButton();
                retryButton.IsVisible = !conflictButton.IsVisible;
                break;
            case HomeworkSavePhase.Pending:
                saveLabel.Foreground = MutedBrush;
                saveLabel.Text = "正在保存…";
                ToolTip.SetTip(saveLabel, null);
                retryButton.IsVisible = false;
                break;
            case HomeworkSavePhase.Saved:
                saveLabel.Foreground = MutedBrush;
                saveLabel.Text = status.SavedAt is { } saved
                    ? "已保存 " + saved.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                    : "已保存";
                ToolTip.SetTip(saveLabel, null);
                retryButton.IsVisible = false;
                break;
            default:
                saveLabel.Foreground = MutedBrush;
                saveLabel.Text = "尚未保存";
                ToolTip.SetTip(saveLabel, null);
                retryButton.IsVisible = false;
                break;
        }
    }

    /// <summary>刷新冲突入口但不取得可能被慢写长期占用的磁盘闸门；保存结束后的状态通知负责最终收敛。</summary>
    private void RefreshConflictButton()
    {
        if (session.TryObserveConflictWithoutBlocking(out var blocked)) conflictButton.IsVisible = blocked;
    }

    /// <summary>异常原文可能很长，界面只留前 120 字符，完整内容在 Tooltip 里。</summary>
    private static string ShortenError(string error)
    {
        const int limit = 120;
        return error.Length <= limit ? error : error[..limit] + "…";
    }

    private static string DescribeDate(DateOnly date) =>
        date.ToString("yyyy 年 M 月 d 日", CultureInfo.InvariantCulture) + "  " + Weekday(date);

    private static string Weekday(DateOnly date) => date.DayOfWeek switch
    {
        DayOfWeek.Monday => "星期一",
        DayOfWeek.Tuesday => "星期二",
        DayOfWeek.Wednesday => "星期三",
        DayOfWeek.Thursday => "星期四",
        DayOfWeek.Friday => "星期五",
        DayOfWeek.Saturday => "星期六",
        _ => "星期日",
    };

    private readonly record struct TextRange(int Start, int End);

    private sealed record EditorFocusState(string SubjectId, int Start, int End);
}
