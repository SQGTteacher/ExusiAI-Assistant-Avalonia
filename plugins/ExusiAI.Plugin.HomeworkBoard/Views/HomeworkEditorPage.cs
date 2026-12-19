using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ExusiAI.Plugin.HomeworkBoard.Editing;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Views;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>
/// 编辑页：内嵌在 ExusiAI 主窗口的插件工作台里。
/// 顶部日期条、中部科目编辑卡片、常驻格式工具条、底部固定大按钮栏（全屏展示 / 切换日期 / 设置），
/// 全部尺寸按触控大屏设计。
/// </summary>
internal sealed class HomeworkEditorPage : UserControl, IDisposable
{
    private static readonly FontFamily EditorFont = new("Microsoft YaHei UI");
    private static readonly Color Muted = Color.Parse("#A8A8B2");

    // 保存状态标签每写盘一次就刷新，画刷复用，别在热路径里反复 new。
    private static readonly IBrush MutedBrush = new SolidColorBrush(Muted);
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#E96060"));
    private static readonly Color Surface = Color.Parse("#24242D");
    private static readonly Color Border = Color.Parse("#35353D");

    private static readonly string[] TextColors =
        ["#E96060", "#E8A248", "#6EC88C", "#5CA0F0", "#AC84E8", "#E8E8EC"];

    private static readonly string[] HighlightColors =
        ["#5A3A10", "#10405A", "#3A1030", "#103A20"];

    private readonly HomeworkBoardSession session;
    private readonly TextBlock dateLabel;
    private readonly TextBlock statusLabel;
    private readonly TextBlock saveLabel;
    private readonly StackPanel entryPanel;
    private readonly Dictionary<string, TextBox> editors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RichTextBuffer> buffers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> previews = new(StringComparer.Ordinal);
    private readonly Grid overlay;
    private readonly HomeworkBoardWindowHost windows;
    private ScrollViewer? hostScroller;
    private string? activeSubject;
    private bool suppress;
    private bool exporting;

    // 页面被宿主缓存起来时会离开视觉树（再导航回来会重新挂上），
    // 断开期间跳过控件更新，重新挂载时统一补一次刷新。
    private bool attached = true;

    // 离开视觉树期间错过的数据/保存状态变化，重新挂载时补一次刷新。
    private bool refreshPending;

    // 浮层里临时创建的设置页会订阅 session：重新打开或本页释放时必须显式 Dispose，
    // 否则旧实例会一直被事件表持有（表现为每打开一次设置就多一份订阅）。
    private HomeworkSettingsPage? embeddedSettings;

    // 宿主淘汰缓存或插件停用时调用 Dispose，此后任何后台保存通知都不能再碰控件。
    private bool disposed;

    public HomeworkEditorPage(HomeworkBoardSession session)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        windows = new HomeworkBoardWindowHost(session);

        dateLabel = new TextBlock { FontSize = 28, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };

        var previous = TouchStyles.IconButton("‹", "前一天", 56);
        previous.FontSize = 26;
        previous.Click += (_, _) => session.MoveDays(-1);

        var next = TouchStyles.IconButton("›", "后一天", 56);
        next.FontSize = 26;
        next.Click += (_, _) => session.MoveDays(1);

        var today = TouchStyles.Button("今天", 96, 56);
        today.Click += (_, _) => session.GoToToday();

        // 保存失败时这里会显示 Windows 异常全文（可能上百字符）。不限宽会把"今天"按钮
        // 挤压变形甚至重叠——实测过。所以固定上限 + 单行省略，完整文本放进 Tooltip。
        saveLabel = new TextBlock
        {
            FontSize = 15,
            Foreground = new SolidColorBrush(Muted),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 340,
        };
        statusLabel = new TextBlock { FontSize = 15, Foreground = new SolidColorBrush(Muted), TextWrapping = TextWrapping.Wrap };

        var dateBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto"),
            Margin = new Thickness(0, 0, 0, 12),
        };
        dateBar.Children.Add(previous);
        Grid.SetColumn(next, 1);
        dateBar.Children.Add(next);
        Grid.SetColumn(dateLabel, 2);
        dateLabel.Margin = new Thickness(16, 0, 16, 0);
        dateBar.Children.Add(dateLabel);
        Grid.SetColumn(today, 3);
        today.HorizontalAlignment = HorizontalAlignment.Left;
        dateBar.Children.Add(today);
        Grid.SetColumn(saveLabel, 4);
        dateBar.Children.Add(saveLabel);

        entryPanel = new StackPanel { Spacing = 12 };

        var scroller = new ScrollViewer
        {
            Content = entryPanel,
            Padding = new Thickness(0, 0, 12, 12),
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };

        var formatBar = BuildFormatBar();
        var bottomBar = BuildBottomBar();

        overlay = new Grid
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.Parse("#CC0F0F14")),
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto") };
        root.Children.Add(dateBar);
        Grid.SetRow(scroller, 1);
        root.Children.Add(scroller);
        Grid.SetRow(formatBar, 2);
        root.Children.Add(formatBar);
        Grid.SetRow(bottomBar, 3);
        root.Children.Add(bottomBar);
        Grid.SetRow(overlay, 0);
        Grid.SetRowSpan(overlay, 4);
        root.Children.Add(overlay);
        Content = root;

        this.session.Changed += OnSessionChanged;
        this.session.SaveStateChanged += OnSaveStateChanged;
        Refresh();
    }

    // 宿主把插件页放进它自己的 ScrollViewer，子控件拿到的是无限高度，
    // 直接布局会把底部操作栏顶到视口之外。这里把页面高度钉到宿主视口高度，
    // 让底部「全屏展示 / 切换日期 / 设置」始终可见，内容区自己滚动。
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        hostScroller = this.FindAncestorOfType<ScrollViewer>();
        if (hostScroller is not null)
        {
            hostScroller.SizeChanged += OnHostScrollerSizeChanged;
            Dispatcher.UIThread.Post(SyncHeightToHost, DispatcherPriority.Loaded);
        }
        else
        {
            Dispatcher.UIThread.Post(FallbackHeightFromTopLevel, DispatcherPriority.Loaded);
        }

        // 离开视觉树期间可能错过了数据变化，重新挂载时补一次完整刷新。
        if (refreshPending)
        {
            refreshPending = false;
            Refresh();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        if (hostScroller is not null)
        {
            hostScroller.SizeChanged -= OnHostScrollerSizeChanged;
            hostScroller = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// 宿主淘汰页面缓存或插件停用时调用：解订阅并关掉全屏看板窗口。
    /// 之后即使还有排队中的保存通知进来，也会因为 disposed 直接跳过，而不是操作已失效的控件。
    /// </summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        session.Changed -= OnSessionChanged;
        session.SaveStateChanged -= OnSaveStateChanged;
        if (hostScroller is not null)
        {
            hostScroller.SizeChanged -= OnHostScrollerSizeChanged;
            hostScroller = null;
        }

        ReleaseEmbeddedSettings();
        // 页面被缓存淘汰、插件停用、应用退出都会走到这里。必须在这里落盘一次：
        // 否则最后一笔只存在于 500ms 防抖窗口里，而宿主退出链可能在插件 StopAsync
        // 之前就被 6 秒兜底 Kill 打断，那一笔就永久丢了。
        session.Save();
        windows.Dispose();
    }

    private void ReleaseEmbeddedSettings()
    {
        embeddedSettings?.Dispose();
        embeddedSettings = null;
    }

    private void OnHostScrollerSizeChanged(object? sender, SizeChangedEventArgs e) => SyncHeightToHost();

    private void SyncHeightToHost()
    {
        if (hostScroller is null)
        {
            FallbackHeightFromTopLevel();
            return;
        }

        var padding = hostScroller.Padding;
        var available = hostScroller.Bounds.Height - padding.Top - padding.Bottom;
        ApplyHeight(available);
    }

    private void FallbackHeightFromTopLevel()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null)
        {
            return;
        }

        var available = top.ClientSize.Height - 220;
        ApplyHeight(available);
    }

    private void ApplyHeight(double available)
    {
        // Height 初始是 NaN（Auto），NaN 参与比较恒为 false，必须单独判断
        if (available > 280 && (!double.IsFinite(Height) || Math.Abs(Height - available) > 1))
        {
            Height = available;
        }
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

    /// <summary>
    /// 页面在宿主缓存里时可能并不在视觉树上：此时只记账不重建控件，
    /// 等重新挂载时补一次刷新，省掉一次看不见的控件重建。
    /// </summary>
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

    private void OnSaveStateChanged(object? sender, EventArgs e) => UpdateSaveLabel();

    private void Refresh()
    {
        if (disposed)
        {
            return;
        }

        suppress = true;
        editors.Clear();
        buffers.Clear();
        previews.Clear();
        entryPanel.Children.Clear();

        dateLabel.Text = session.CurrentDate.ToString("yyyy 年 M 月 d 日", CultureInfo.InvariantCulture) + "  " + Weekday(session.CurrentDate);

        foreach (var subjectId in session.Settings.VisibleSubjects)
        {
            var subject = SubjectCatalog.Find(subjectId);
            if (subject is null)
            {
                continue;
            }

            var entry = session.Day.Entry(subjectId) ?? new HomeworkEntry { SubjectId = subjectId };
            entryPanel.Children.Add(BuildEntryCard(subject, entry));
        }

        statusLabel.Text = session.LastError ?? "内容随改随存；选中文字后点下面按钮设置格式。";
        suppress = false;
        UpdateSaveLabel();
    }

    private Control BuildEntryCard(SchoolSubject subject, HomeworkEntry entry)
    {
        var buffer = new RichTextBuffer();
        buffer.Reset(entry.Runs);
        buffers[subject.Id] = buffer;

        var accent = Color.Parse(subject.ColorHex);
        var box = new TextBox
        {
            Text = buffer.Text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 96,
            FontSize = 20,
            FontFamily = EditorFont,
            VerticalContentAlignment = VerticalAlignment.Top,
            Watermark = "输入" + subject.Name + "作业内容…",
        };
        AutomationProperties.SetName(box, subject.Name + " 作业内容");
        editors[subject.Id] = box;
        box.GotFocus += (_, _) => activeSubject = subject.Id;
        box.TextChanged += (_, _) => OnEntryTextChanged(subject.Id, box);

        var preview = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontFamily = EditorFont,
            Foreground = new SolidColorBrush(Color.Parse("#D8D8DE")),
            Margin = new Thickness(2, 8, 0, 0),
            IsVisible = false,
        };
        previews[subject.Id] = preview;

        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(box);
        body.Children.Add(preview);

        var label = new Border
        {
            Width = 96,
            Background = new SolidColorBrush(Color.FromArgb(40, accent.R, accent.G, accent.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(150, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(0, 0, 2, 0),
            CornerRadius = new CornerRadius(10, 0, 0, 10),
            Child = new TextBlock
            {
                Text = subject.Name,
                FontFamily = EditorFont,
                FontSize = 22,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(accent),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("96,*") };
        grid.Children.Add(label);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);

        UpdatePreview(subject.Id);

        return new Border
        {
            Background = new SolidColorBrush(Surface),
            BorderBrush = new SolidColorBrush(Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = grid,
        };
    }

    private void OnEntryTextChanged(string subjectId, TextBox box)
    {
        if (suppress || !buffers.TryGetValue(subjectId, out var buffer))
        {
            return;
        }

        buffer.UpdateText(box.Text);
        SyncEntry(subjectId, buffer);
        UpdatePreview(subjectId);
        session.SaveDebounced();
    }

    private void SyncEntry(string subjectId, RichTextBuffer buffer)
    {
        var entry = session.Day.Entry(subjectId);
        if (entry is null)
        {
            entry = new HomeworkEntry { SubjectId = subjectId };
            session.Day.Entries.Add(entry);
        }

        entry.Runs = buffer.Snapshot();
    }

    private void UpdatePreview(string subjectId)
    {
        if (!previews.TryGetValue(subjectId, out var preview) || !buffers.TryGetValue(subjectId, out var buffer))
        {
            return;
        }

        var hasFormat = buffer.Runs.Any(run =>
            run.Bold
            || !string.IsNullOrWhiteSpace(run.Color)
            || !string.IsNullOrWhiteSpace(run.Highlight)
            || Math.Abs(run.Scale - 1.0) > 0.001);

        preview.IsVisible = hasFormat && buffer.Text.Length > 0;
        if (preview.IsVisible)
        {
            RichTextRenderer.Apply(preview, buffer.Runs, 18);
        }
    }

    private Control BuildFormatBar()
    {
        // 只保留触屏上最常用的字号调节；加粗、文字色、高亮统一收进「作业设置」，
        // 编辑页保持干净，底部按钮区域留给全屏展示/切换日期/设置。
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(FormatTag("字号："));
        panel.Children.Add(FormatButton("A+", "增大字号", (buffer, start, length) => buffer.ApplyScale(start, length, 1.15)));
        panel.Children.Add(FormatButton("A-", "减小字号", (buffer, start, length) => buffer.ApplyScale(start, length, 0.87)));

        var more = TouchStyles.Button("加粗 / 文字色 / 高亮…", 260);
        more.Margin = new Thickness(12, 0, 0, 0);
        more.Click += (_, _) => ShowSettingsOverlay();
        AutomationProperties.SetName(more, "更多文字格式");
        panel.Children.Add(more);
        panel.Children.Add(FormatTag("（选中文字后点按钮，或在设置里调整）"));

        return new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1B1B20")),
            BorderBrush = new SolidColorBrush(Border),
            BorderThickness = new Thickness(0, 1, 0, 1),
            Padding = new Thickness(4, 8, 4, 8),
            Margin = new Thickness(0, 8, 0, 8),
            Child = panel,
        };
    }

    private Button FormatButton(string text, string automationName, Func<RichTextBuffer, int, int, bool> apply, double width = TouchStyles.TargetSize)
    {
        var button = TouchStyles.IconButton(text, automationName, TouchStyles.TargetSize);
        button.Width = width;
        button.MinWidth = width;
        button.Margin = new Thickness(0, 0, 8, 0);
        button.FontSize = 16;
        button.Click += (_, _) => ApplyFormat(apply);
        return button;
    }

    private Control ColorSwatch(string colorHex, string automationName, Func<RichTextBuffer, int, int, bool> apply)
    {
        var color = Color.Parse(colorHex);
        var swatch = new Border
        {
            Width = TouchStyles.TargetSize,
            Height = TouchStyles.TargetSize,
            Margin = new Thickness(0, 0, 8, 0),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(color),
            BorderBrush = new SolidColorBrush(Border),
            BorderThickness = new Thickness(1),
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        AutomationProperties.SetName(swatch, automationName);
        swatch.PointerPressed += (_, _) => ApplyFormat(apply);
        return swatch;
    }

    private static TextBlock FormatTag(string text) => new()
    {
        Text = text,
        FontSize = 14,
        Foreground = new SolidColorBrush(Muted),
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(4, 0, 8, 0),
    };

    private void ApplyFormat(Func<RichTextBuffer, int, int, bool> apply)
    {
        if (activeSubject is null)
        {
            SetStatus("请先点进一个科目的输入框，选中要设置的文字。");
            return;
        }

        if (!editors.TryGetValue(activeSubject, out var box) || !buffers.TryGetValue(activeSubject, out var buffer))
        {
            return;
        }

        var start = box.SelectionStart;
        var length = box.SelectionEnd - start;
        if (length <= 0)
        {
            // 没有选区时对整段生效，触屏上省一次拖动。
            start = 0;
            length = buffer.Text.Length;
        }

        if (length <= 0)
        {
            SetStatus("这个科目还没有内容。");
            return;
        }

        if (!apply(buffer, start, length))
        {
            return;
        }

        SyncEntry(activeSubject, buffer);
        UpdatePreview(activeSubject);
        session.SaveDebounced();
        SetStatus("已应用到 " + buffer.Text.Length + " 字中的第 " + (start + 1) + " 字起共 " + length + " 字。");
    }

    private Control BuildBottomBar()
    {
        var fullScreen = TouchStyles.PrimaryButton("全屏展示");
        fullScreen.Click += (_, _) => ShowFullScreen();
        AutomationProperties.SetName(fullScreen, "全屏展示");

        var export = TouchStyles.PrimaryButton("导出图片");
        export.Click += async (_, _) => await ExportImageAsync();

        var history = TouchStyles.PrimaryButton("历史留档");
        history.Click += (_, _) => ShowHistoryOverlay();

        var pickDate = TouchStyles.PrimaryButton("切换日期");
        pickDate.Click += (_, _) => ShowDatePicker();

        var settings = TouchStyles.PrimaryButton("设置");
        settings.Click += (_, _) => ShowSettingsOverlay();

        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto,Auto"), Margin = new Thickness(0, 8, 0, 0) };
        bar.Children.Add(statusLabel);
        Grid.SetColumn(fullScreen, 1);
        fullScreen.Margin = new Thickness(8, 0, 0, 0);
        bar.Children.Add(fullScreen);
        Grid.SetColumn(export, 2);
        export.Margin = new Thickness(8, 0, 0, 0);
        bar.Children.Add(export);
        Grid.SetColumn(history, 3);
        history.Margin = new Thickness(8, 0, 0, 0);
        bar.Children.Add(history);
        Grid.SetColumn(pickDate, 4);
        pickDate.Margin = new Thickness(8, 0, 0, 0);
        bar.Children.Add(pickDate);
        Grid.SetColumn(settings, 5);
        settings.Margin = new Thickness(8, 0, 0, 0);
        bar.Children.Add(settings);

        return new Border
        {
            Padding = new Thickness(0, 8, 0, 0),
            Child = bar,
        };
    }

    private void ShowFullScreen()
    {
        session.Save();
        windows.Show();
    }

    private void ShowDatePicker()
    {
        overlay.Children.Clear();
        ReleaseEmbeddedSettings();
        var current = session.CurrentDate;
        var month = new DateOnly(current.Year, current.Month, 1);

        var header = new TextBlock
        {
            Text = month.ToString("yyyy 年 M 月", CultureInfo.InvariantCulture),
            FontSize = 26,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        var gridHost = new StackPanel { Spacing = 6 };

        var previous = TouchStyles.IconButton("‹", "上个月", 56);
        previous.Click += (_, _) =>
        {
            month = month.AddMonths(-1);
            DrawCalendarGrid(month, header, gridHost);
        };

        var nextMonth = TouchStyles.IconButton("›", "下个月", 56);
        nextMonth.Click += (_, _) =>
        {
            month = month.AddMonths(1);
            DrawCalendarGrid(month, header, gridHost);
        };

        DrawCalendarGrid(month, header, gridHost);

        var close = TouchStyles.Button("取消", 120, 56);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Click += (_, _) => overlay.IsVisible = false;

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        top.Children.Add(previous);
        Grid.SetColumn(header, 1);
        top.Children.Add(header);
        Grid.SetColumn(nextMonth, 2);
        top.Children.Add(nextMonth);

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = "切换日期", FontSize = 22, FontWeight = FontWeight.SemiBold });
        panel.Children.Add(top);
        panel.Children.Add(gridHost);
        panel.Children.Add(close);

        overlay.Children.Add(new Border
        {
            Background = new SolidColorBrush(Surface),
            BorderBrush = new SolidColorBrush(Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(24),
            MaxWidth = 660,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = panel,
        });
        overlay.IsVisible = true;
    }

    private void DrawCalendarGrid(DateOnly month, TextBlock header, StackPanel host)
    {
        header.Text = month.ToString("yyyy 年 M 月", CultureInfo.InvariantCulture);
        host.Children.Clear();

        var weekHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*") };
        var names = new[] { "一", "二", "三", "四", "五", "六", "日" };
        for (var i = 0; i < names.Length; i++)
        {
            var label = new TextBlock
            {
                Text = names[i],
                FontSize = 14,
                Foreground = new SolidColorBrush(Muted),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Grid.SetColumn(label, i);
            weekHeader.Children.Add(label);
        }

        host.Children.Add(weekHeader);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*") };
        var rowCount = 6;
        for (var r = 0; r < rowCount; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        }

        var offset = ((int)month.DayOfWeek + 6) % 7;
        var days = DateTime.DaysInMonth(month.Year, month.Month);
        for (var day = 1; day <= days; day++)
        {
            var cell = offset + day - 1;
            var button = TouchStyles.Button(day.ToString(CultureInfo.InvariantCulture), TouchStyles.TargetSize, TouchStyles.TargetSize);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Margin = new Thickness(2);
            var target = new DateOnly(month.Year, month.Month, day);
            if (target == session.CurrentDate)
            {
                button.FontWeight = FontWeight.SemiBold;
            }

            button.Click += (_, _) =>
            {
                overlay.IsVisible = false;
                session.GoToDay(target);
            };
            Grid.SetRow(button, cell / 7);
            Grid.SetColumn(button, cell % 7);
            grid.Children.Add(button);
        }

        host.Children.Add(grid);
    }

    private void ShowHistoryOverlay()
    {
        overlay.Children.Clear();
        ReleaseEmbeddedSettings();

        var dates = session.Store.ListArchivedDays();
        var list = new StackPanel { Spacing = 6 };
        if (dates.Count == 0)
        {
            list.Children.Add(new TextBlock
            {
                Text = "暂无历史留档。编辑作业并保存后，这里会按日期列出。",
                FontSize = 18,
                Foreground = new SolidColorBrush(Muted),
            });
        }

        foreach (var date in dates)
        {
            var summary = session.Store.ReadArchivedSummary(date);
            var heading = date.ToString("M月d日", CultureInfo.InvariantCulture) + " 周" + "日一二三四五六"[(int)date.DayOfWeek];
            if (date == session.CurrentDate)
            {
                heading += "（当前）";
            }

            if (summary is { FilledSubjects: > 0 })
            {
                heading += " · 已填 " + summary.FilledSubjects + " 科";
                if (summary.Preview.Length > 0)
                {
                    heading += " · " + summary.Preview;
                }
            }
            else
            {
                heading += " · 暂无内容";
            }

            var item = TouchStyles.Button(heading, 560, 56);
            item.HorizontalAlignment = HorizontalAlignment.Stretch;
            item.HorizontalContentAlignment = HorizontalAlignment.Left;
            item.Click += (_, _) =>
            {
                overlay.IsVisible = false;
                session.GoToDay(date);
            };
            list.Children.Add(item);
        }

        var scroller = new ScrollViewer
        {
            Content = list,
            MaxHeight = 470,
            Padding = new Thickness(0, 0, 10, 0),
        };

        var title = new TextBlock
        {
            Text = "历史留档",
            FontSize = 26,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var close = TouchStyles.Button("返回编辑", 168, 56);
        close.Click += (_, _) => overlay.IsVisible = false;

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
        };
        header.Children.Add(title);
        Grid.SetColumn(close, 1);
        header.Children.Add(close);

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(header);
        panel.Children.Add(scroller);

        overlay.Children.Add(new Border
        {
            Background = new SolidColorBrush(Surface),
            BorderBrush = new SolidColorBrush(Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(24),
            MaxWidth = 700,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = panel,
        });
        overlay.IsVisible = true;
    }

    private async Task ExportImageAsync()
    {
        if (exporting)
        {
            return;
        }

        exporting = true;
        SetStatus("正在导出图片…");
        try
        {
            session.Save();
            var path = await windows.ExportImageAsync();
            SetStatus("已导出图片：" + path);
        }
        catch (Exception ex)
        {
            SetStatus("导出图片失败：" + ex.Message);
            session.Logger.Warning("作业看板导出图片失败：" + ex.Message);
        }
        finally
        {
            exporting = false;
        }
    }

    private void ShowSettingsOverlay()
    {
        overlay.Children.Clear();
        ReleaseEmbeddedSettings();

        var close = TouchStyles.Button("返回编辑", 168, 56);
        close.Click += (_, _) => overlay.IsVisible = false;

        var title = new TextBlock
        {
            Text = "作业设置",
            FontSize = 26,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 16),
        };
        header.Children.Add(title);
        Grid.SetColumn(close, 1);
        header.Children.Add(close);

        var content = new HomeworkSettingsPage(session, showPageTitle: false, applyFormat: ApplyFormat);
        embeddedSettings = content;
        var host = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        host.Children.Add(header);
        Grid.SetRow(content, 1);
        host.Children.Add(content);

        overlay.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.Parse("#12121A")),
            Padding = new Thickness(28),
            Child = host,
        });
        overlay.IsVisible = true;
    }

    private void SetStatus(string text) => statusLabel.Text = text;

    /// <summary>
    /// 保存状态可能由后台写盘任务的收尾触发：控件更新必须回到 UI 线程；
    /// 已经在 UI 线程上时直接更新，不做无条件 Post，避免标签闪烁。
    /// </summary>
    private void UpdateSaveLabel()
    {
        if (disposed)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            // 重新进 UI 线程后会走下面的已挂载判断，不会递归投递。
            Dispatcher.UIThread.Post(UpdateSaveLabel);
            return;
        }

        if (!attached)
        {
            // 页面已离开视觉树，等重新挂载时 Refresh 会补上正确状态。
            refreshPending = true;
            return;
        }

        UpdateSaveLabelCore();
    }

    private void UpdateSaveLabelCore()
    {
        if (session.LastError is { } error)
        {
            saveLabel.Foreground = DangerBrush;
            saveLabel.Text = "保存失败：" + ShortenError(error);
            ToolTip.SetTip(saveLabel, error);
            return;
        }

        ToolTip.SetTip(saveLabel, null);

        saveLabel.Foreground = MutedBrush;
        saveLabel.Text = session.LastSavedAt is { } saved
            ? "已保存 " + saved.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            : "尚未保存";
    }

    /// <summary>异常原文可能很长，界面只留前 120 字符，完整内容在 Tooltip 里。</summary>
    private static string ShortenError(string error)
    {
        const int limit = 120;
        return error.Length <= limit ? error : error[..limit] + "…";
    }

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
}
