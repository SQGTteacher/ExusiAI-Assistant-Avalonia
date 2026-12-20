using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>
/// 全屏看板视图：按「科目 | 日期」表头 + 左灰右白表格渲染当日作业，
/// 与教室原有 PPT 表格保持同一视觉语言。只在尺寸或数据变化时重建一次控件树，
/// 展示期间没有任何动画、位图或 WebView，保证触控一体机上的流畅度。
/// </summary>
internal sealed class BoardView : UserControl
{
    private static readonly FontFamily BoardFont = new("Microsoft YaHei UI");
    private static readonly Color HeaderBlue = Color.Parse("#1F4E79");
    private static readonly Color LabelGray = Color.Parse("#D9D9D9");
    private static readonly Color CellWhite = Color.Parse("#FFFFFF");
    private static readonly Color Ink = Color.Parse("#000000");
    private static readonly Color PageBack = Color.Parse("#FFFFFF");

    /// <summary>表格分隔线：浅灰细线，不用黑框。</summary>
    private static readonly Color GridLine = Color.Parse("#E4E4E4");

    private static readonly IBrush GridBrush = new SolidColorBrush(GridLine);

    /// <summary>表格线宽（像素）。</summary>
    private const double TableLine = 0.8;

    private readonly HomeworkBoardSession session;
    private readonly Grid root;
    private readonly Grid content;
    private readonly Grid header;
    private readonly Border headerLeft;
    private readonly Border headerRight;
    private readonly TextBlock subjectTitle;
    private readonly TextBlock dateText;
    private readonly Border exitButton;
    private readonly TextBlock exitHint;
    private readonly DispatcherTimer exitTimer;
    private DisplayPlan? plan;
    private Size lastSize;
    private DateOnly lastDate;
    private bool lastHeader;
    private bool detached;
    /// <summary>隐藏期间错过了内容变化：重新可见时必须强制重建，不能只走尺寸/日期缓存。</summary>
    private bool stale;

    // 滑动切日期：只记录起点与 pointer，抬手时再判定，不改变按下滑动阈值之前的任何状态。
    private IPointer? swipePointer;
    private Point swipeStart;

    public BoardView(HomeworkBoardSession session)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));

        subjectTitle = new TextBlock
        {
            Text = "科目",
            FontFamily = BoardFont,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
        };

        dateText = new TextBlock
        {
            FontFamily = BoardFont,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
        };

        headerLeft = new Border
        {
            Background = new SolidColorBrush(HeaderBlue),
            BorderBrush = GridBrush,
            BorderThickness = new Thickness(0, 0, 0, TableLine),
            Child = subjectTitle,
        };

        headerRight = new Border
        {
            Background = new SolidColorBrush(HeaderBlue),
            BorderBrush = GridBrush,
            BorderThickness = new Thickness(0, 0, 0, TableLine),
            Child = dateText,
        };

        header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("22*,78*"),
            Children = { headerLeft },
        };
        Grid.SetColumn(headerRight, 1);
        header.Children.Add(headerRight);

        content = new Grid();

        exitHint = new TextBlock
        {
            Text = "长按退出",
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        exitButton = new Border
        {
            Width = 168,
            Height = 68,
            CornerRadius = new CornerRadius(34),
            Background = new SolidColorBrush(Color.Parse("#CC202028")),
            BorderThickness = new Thickness(2),
            BorderBrush = new SolidColorBrush(Color.Parse("#66FFFFFF")),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 40, 40),
            Opacity = 0.92,
            Child = exitHint,
        };
        exitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        exitTimer.Tick += OnExitTimerTick;
        AttachExitGesture(exitButton);

        root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Background = new SolidColorBrush(PageBack),
        };
        root.Children.Add(header);
        Grid.SetRow(content, 1);
        Grid.SetRow(content, 1);
        root.Children.Add(content);

        // 跨两行，保证按钮真正固定在整块屏幕的右下角，而不是表头那一行里
        Grid.SetRow(exitButton, 0);
        Grid.SetRowSpan(exitButton, 2);
        root.Children.Add(exitButton);
        Content = root;

        SizeChanged += OnViewSizeChanged;
        this.session.Changed += OnSessionChanged;
        // 编辑文本/格式只走防抖写盘，写完后会话只发 SaveStateChanged；看板必须跟着刷新，
        // 否则退出展示、编辑后再打开时 ShowCompletely 只恢复位置，看到的仍是旧内容。
        this.session.SaveStateChanged += OnSessionChanged;
        AttachedToVisualTree += OnAttachedToTree;
        DetachedFromVisualTree += OnDetachedFromTree;
        PointerPressed += OnSwipePointerPressed;
        PointerReleased += OnSwipePointerReleased;
        PointerCaptureLost += OnSwipePointerCaptureLost;
    }

    private void OnViewSizeChanged(object? sender, SizeChangedEventArgs e) => Rebuild(force: false);

    private void OnAttachedToTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        var force = stale;
        stale = false;
        Rebuild(force);
    }

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsVisible)
        {
            // 从隐藏恢复到显示：隐藏期间有内容变化（stale）时强制重建，
            // 否则才走尺寸/日期缓存判断。
            Dispatcher.UIThread.Post(() =>
            {
                var force = stale;
                stale = false;
                Rebuild(force);
            });
        }
    }

    private void OnDetachedFromTree(object? sender, VisualTreeAttachmentEventArgs e) => Detach();

    /// <summary>
    /// 显式断开所有外部强引用。窗口关闭时由 <see cref="HomeworkBoardWindow"/> 调用，
    /// 不依赖视觉树 detach 是否触发，避免 session（长生命周期）反向持有整棵看板视觉树。
    /// </summary>
    public void Detach()
    {
        if (detached)
        {
            return;
        }

        detached = true;
        session.Changed -= OnSessionChanged;
        session.SaveStateChanged -= OnSessionChanged;
        SizeChanged -= OnViewSizeChanged;
        AttachedToVisualTree -= OnAttachedToTree;
        DetachedFromVisualTree -= OnDetachedFromTree;
        PointerPressed -= OnSwipePointerPressed;
        PointerReleased -= OnSwipePointerReleased;
        PointerCaptureLost -= OnSwipePointerCaptureLost;
        exitTimer.Stop();
        exitTimer.Tick -= OnExitTimerTick;
        content.Children.Clear();
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (detached)
        {
            return;
        }

        // 会话事件也可能来自后台线程（防抖写盘结束后的通知），
        // 重建控件树必须回到 UI 线程；已在 UI 线程时直接重建，不做无条件 Post。
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Invalidate);
            return;
        }

        Invalidate();
    }

    private void Invalidate()
    {
        if (detached)
        {
            return;
        }

        // 窗口隐藏时不必重建整棵看板树，省掉无谓的布局与文本排版；
        // 但要记下这次失效，等重新可见/重新展示时强制重建一次。
        if (!IsEffectivelyVisible)
        {
            stale = true;
            return;
        }

        stale = false;
        Rebuild(force: true);
    }

    /// <summary>重新展示时由窗口调用：强制重建，覆盖停屏期间的内容与格式改动。</summary>
    public void RefreshContent()
    {
        stale = false;
        Rebuild(force: true);
    }

    private void Rebuild(bool force)
    {
        if (detached)
        {
            return;
        }

        var size = Bounds.Size;
        if (size.Width < 200 || size.Height < 200)
        {
            return;
        }

        var day = session.Day;
        var settings = session.Settings;
        var showHeader = settings.ShowHeader;
        if (!force
            && plan is not null
            && Math.Abs(lastSize.Width - size.Width) < 0.5
            && Math.Abs(lastSize.Height - size.Height) < 0.5
            && lastDate == session.CurrentDate
            && lastHeader == showHeader)
        {
            return;
        }

        lastSize = size;
        lastDate = session.CurrentDate;
        lastHeader = showHeader;
        plan = BuildPlan(day, settings, size, showHeader);
        Render(day, settings, plan);
    }

    private static DisplayPlan BuildPlan(HomeworkDay day, BoardSettings settings, Size size, bool showHeader)
    {
        // 准 4K（3840x2160）与 1080p 共用同一套基准：宽高取较小比例，
        // 超宽屏再按 16:9 收敛内容宽度，保证表格不会又扁又长。
        var scale = LayoutSolver.FontScaleFor(size.Width, size.Height);
        var baseFont = 78 * settings.FontScale * Math.Clamp(scale, 0.75, 2.4);
        var effectiveWidth = LayoutSolver.EffectiveWidth(size.Width, size.Height);
        var items = new List<BoardItem>();
        foreach (var subjectId in settings.VisibleSubjects)
        {
            var entry = day.Entry(subjectId);
            items.Add(new BoardItem(subjectId, entry?.PlainText ?? string.Empty));
        }

        return LayoutSolver.Solve(items, effectiveWidth, size.Height, settings.Template, baseFont, showHeader,
            (text, fontSize, availableWidth) => Measure(text, fontSize, availableWidth));
    }

    private static double Measure(string text, double fontSize, double availableWidth)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(BoardFont),
            fontSize,
            Brushes.Black)
        {
            MaxTextWidth = Math.Max(40, availableWidth),
        };
        return formatted.Height;
    }

    private void Render(HomeworkDay day, BoardSettings settings, DisplayPlan current)
    {
        var dateString = session.CurrentDate.ToString("yyyy年M月d日", CultureInfo.InvariantCulture);
        var className = settings.ClassName?.Trim() ?? string.Empty;
        dateText.Text = string.IsNullOrEmpty(className) ? dateString : className + "　" + dateString;
        dateText.FontSize = Math.Max(26, current.HeaderHeight * 0.32);
        subjectTitle.FontSize = Math.Max(26, current.HeaderHeight * 0.36);

        var marginX = current.Width * LayoutSolver.SafetyMarginRatio;
        var marginY = current.Height * LayoutSolver.SafetyMarginRatio;
        // current.Width 是收敛后的有效宽度；超宽屏上把表格居中，而不是贴左。
        var tableWidth = Math.Max(200, current.Width - 2 * marginX);

        header.IsVisible = settings.ShowHeader;
        exitButton.IsVisible = settings.ShowExitButton;
        header.Height = Math.Max(56, current.HeaderHeight);
        header.Width = tableWidth;
        header.HorizontalAlignment = HorizontalAlignment.Center;
        header.Margin = new Thickness(0, marginY, 0, 0);
        header.ColumnDefinitions = new ColumnDefinitions(
            (current.LabelRatio * 100).ToString(CultureInfo.InvariantCulture) + "*," +
            ((1 - current.LabelRatio) * 100).ToString(CultureInfo.InvariantCulture) + "*");

        content.Children.Clear();
        content.Width = tableWidth;
        content.HorizontalAlignment = HorizontalAlignment.Center;
        content.Margin = new Thickness(0, 0, 0, marginY);

        if (current.Rows.Count == 0)
        {
            return;
        }

        var columns = LayoutTemplates.Columns(current.Template);
        var rowCount = (current.Rows.Count + columns - 1) / columns;
        var rowHeights = new string[rowCount];
        for (var row = 0; row < rowCount; row++)
        {
            rowHeights[row] = current.Rows[Math.Min(row * columns, current.Rows.Count - 1)]
                .Height.ToString("0.##", CultureInfo.InvariantCulture);
        }

        var table = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("*", columns))),
            RowDefinitions = new RowDefinitions(string.Join(",", rowHeights)),
        };
        if (columns > 1)
        {
            table.ColumnSpacing = Math.Max(16, current.Gap * 2);
        }

        foreach (var row in current.Rows)
        {
            var cell = BuildCell(day, row, current, settings);
            Grid.SetColumn(cell, row.Index % columns);
            Grid.SetRow(cell, row.Index / columns);
            table.Children.Add(cell);
        }

        content.Children.Add(table);
    }

    private static Control BuildCell(HomeworkDay day, PlannedRow row, DisplayPlan plan, BoardSettings settings)
    {
        var subjectName = SubjectCatalog.DisplayName(settings, row.SubjectId);
        var entry = day.Entry(row.SubjectId);
        var labelFont = Math.Max(24, row.FontSize * 1.12);
        if (subjectName.Length > 4)
        {
            // 改名/自定义名称最多 12 字：长名按比例缩字号，仍放不下时靠下面的换行兜底。
            labelFont = Math.Max(24, labelFont * Math.Min(1, 4.0 / subjectName.Length));
        }

        var label = new Border
        {
            Background = new SolidColorBrush(LabelGray),
            BorderBrush = GridBrush,
            BorderThickness = new Thickness(0, 0, TableLine, 0),
            Child = new TextBlock
            {
                Text = subjectName,
                FontFamily = BoardFont,
                FontSize = labelFont,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Ink),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            },
        };

        var body = new TextBlock
        {
            FontFamily = BoardFont,
            FontSize = row.FontSize,
            Foreground = new SolidColorBrush(Ink),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = Math.Max(1, (int)Math.Floor((row.Height - 2 * LayoutSolver.CellPadding) / (row.FontSize * 1.45))),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(LayoutSolver.CellPadding, 0),
        };
        if (entry is not null && entry.Runs.Count > 0)
        {
            RichTextRenderer.Apply(body, entry.Runs, row.FontSize);
        }

        var inner = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(
                (plan.LabelRatio * 100).ToString(CultureInfo.InvariantCulture) + "*," +
                ((1 - plan.LabelRatio) * 100).ToString(CultureInfo.InvariantCulture) + "*"),
        };
        inner.Children.Add(label);
        Grid.SetColumn(body, 1);
        inner.Children.Add(body);

        return new Border
        {
            Background = new SolidColorBrush(CellWhite),
            BorderBrush = GridBrush,
            BorderThickness = new Thickness(0, 0, 0, TableLine),
            ClipToBounds = true,
            Child = inner,
        };
    }

    private bool exitPressed;

    private void OnExitTimerTick(object? sender, EventArgs e)
    {
        exitTimer.Stop();
        if (!exitPressed)
        {
            return;
        }

        exitPressed = false;
        exitHint.Text = "长按退出";
        // 退出必须走窗口的 ExitRequested，由宿主复位 onScreen 并落盘；
        // 直接 HideCompletely 会让宿主仍以为看板在屏上，下一次入口只再隐藏一次。
        (TopLevel.GetTopLevel(this) as HomeworkBoardWindow)?.RequestExit();
    }

    private void AttachExitGesture(Border target)
    {
        target.PointerPressed += (_, e) =>
        {
            exitPressed = true;
            exitHint.Text = "继续按住…";
            target.Opacity = 0.9;
            exitTimer.Start();
            e.Handled = true;
        };

        target.PointerReleased += (_, _) =>
        {
            exitPressed = false;
            exitTimer.Stop();
            exitHint.Text = "长按退出";
            target.Opacity = 0.92;
        };

        target.PointerCaptureLost += (_, _) =>
        {
            exitPressed = false;
            exitTimer.Stop();
            exitHint.Text = "长按退出";
            target.Opacity = 0.92;
        };
    }

    private void OnSwipePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!session.Settings.AllowSwipeDate)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        swipePointer = e.Pointer;
        swipeStart = point.Position;
    }

    private void OnSwipePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (swipePointer is null || !ReferenceEquals(swipePointer, e.Pointer))
        {
            return;
        }

        swipePointer = null;
        if (!session.Settings.AllowSwipeDate)
        {
            return;
        }

        var position = e.GetPosition(this);
        var delta = SwipeGesture.DateDelta(position.X - swipeStart.X, position.Y - swipeStart.Y);
        if (delta != 0)
        {
            session.MoveDays(delta);
        }
    }

    private void OnSwipePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => swipePointer = null;
}
