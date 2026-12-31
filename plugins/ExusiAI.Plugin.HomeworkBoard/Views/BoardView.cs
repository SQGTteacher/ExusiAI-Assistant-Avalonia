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
/// 全屏看板视图：按真实 TextLayout 测量生成页，再逐页渲染。
/// 屏幕与导出共用同一个 BoardView（离屏实例），展示期间没有动画、位图或 WebView。
/// 继承 Decorator 而不是 UserControl：UserControl 的内容要靠 ControlTemplate 呈现，
/// 未挂到可视树（离屏导出）时模板不会创建，RenderTargetBitmap 只会得到全透明空白图。
/// </summary>
internal sealed class BoardView : Decorator
{
    private static readonly FontFamily BoardFont = BoardTypography.FontFamily;
    private static readonly Color HeaderBlue = Color.Parse("#1F4E79");
    private static readonly Color LabelGray = Color.Parse("#D9D9D9");
    private static readonly Color CellWhite = Color.Parse("#FFFFFF");
    private static readonly Color Ink = Color.Parse("#000000");
    private static readonly Color PageBack = Color.Parse("#FFFFFF");

    /// <summary>表格分隔线：浅灰细线，不用黑框。</summary>
    private static readonly Color GridLine = Color.Parse("#E4E4E4");

    private static readonly IBrush GridBrush = new SolidColorBrush(GridLine);

    private readonly HomeworkBoardSession? session;
    private BoardPresentationSnapshot? exportSnapshot;
    private readonly AvaloniaBoardTextMeasurer textMeasurer = new();
    private readonly Grid root;
    private readonly Grid content;
    private readonly Grid header;
    private readonly Border headerLeft;
    private readonly Border headerRight;
    private readonly TextBlock subjectTitle;
    private readonly TextBlock dateText;
    private readonly Grid footer;
    private readonly TextBlock pageText;
    private readonly Border exitButton;
    private readonly TextBlock exitHint;
    private readonly DispatcherTimer exitTimer;
    private DisplayPlan? plan;
    private Size lastSize;
    private DateOnly lastDate;
    private bool lastHeader;
    private bool detached;
    private bool exportMode;
    private int pageIndex;
    /// <summary>隐藏期间错过了内容变化：重新可见时必须强制重建，不能只走尺寸/日期缓存。</summary>
    private bool stale;

    // 滑动翻页：只记录起点与 pointer，抬手时再判定。
    private IPointer? swipePointer;
    private Point swipeStart;

    public BoardView(HomeworkBoardSession session) : this(session, null)
    {
    }

    /// <summary>导出实例固定使用冻结输入，不订阅实时会话。</summary>
    internal BoardView(BoardPresentationSnapshot snapshot) : this(null, snapshot ?? throw new ArgumentNullException(nameof(snapshot)))
    {
    }

    private BoardView(HomeworkBoardSession? session, BoardPresentationSnapshot? snapshot)
    {
        this.session = session;
        exportSnapshot = snapshot;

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
            BorderThickness = new Thickness(0, 0, 0, 0.8),
            Child = subjectTitle,
        };

        headerRight = new Border
        {
            Background = new SolidColorBrush(HeaderBlue),
            BorderBrush = GridBrush,
            BorderThickness = new Thickness(0, 0, 0, 0.8),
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
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 32, 0),
            Opacity = 0.92,
            Child = exitHint,
        };
        exitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        exitTimer.Tick += OnExitTimerTick;
        AttachExitGesture(exitButton);

        pageText = new TextBlock
        {
            FontFamily = BoardFont,
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#333333")),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(32, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };

        footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Height = LayoutSolver.FooterHeight,
        };
        footer.Children.Add(pageText);
        Grid.SetColumn(exitButton, 1);
        footer.Children.Add(exitButton);

        root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Background = new SolidColorBrush(PageBack),
        };
        root.Children.Add(header);
        Grid.SetRow(content, 1);
        root.Children.Add(content);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        Child = root;

        SizeChanged += OnViewSizeChanged;
        if (session is not null)
        {
            session.Changed += OnSessionChanged;
            // 编辑文本/格式只走防抖写盘，写完后会话只发 SaveStateChanged；看板必须跟着刷新，
            // 否则退出展示、编辑后再打开时 ShowCompletely 只恢复位置，看到的仍是旧内容。
            session.SaveStateChanged += OnSessionChanged;
        }
        AttachedToVisualTree += OnAttachedToTree;
        DetachedFromVisualTree += OnDetachedFromTree;
        PointerPressed += OnSwipePointerPressed;
        PointerReleased += OnSwipePointerReleased;
        PointerCaptureLost += OnSwipePointerCaptureLost;
    }

    /// <summary>当前页的页数；窗口的方向键/滑动翻页由它决定走翻页还是原改日期行为。</summary>
    internal int PageCount => plan is { IsComplete: true } ? plan.PageCount : 0;

    /// <summary>当前展示页下标（从 0 起），导出与测试可读。</summary>
    internal int PageIndex => pageIndex;

    /// <summary>正文真实测量次数；切页不得重新排版。</summary>
    internal int ContentMeasureCalls => textMeasurer.ContentMeasureCalls;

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
            Dispatcher.UIThread.Post(() =>
            {
                var force = stale;
                stale = false;
                Rebuild(force);
            });
        }
    }

    private void OnDetachedFromTree(object? sender, VisualTreeAttachmentEventArgs e) => Detach();

    /// <summary>显式断开所有外部强引用。窗口关闭时由 HomeworkBoardWindow 调用。</summary>
    public void Detach()
    {
        if (detached)
        {
            return;
        }

        detached = true;
        if (session is not null)
        {
            session.Changed -= OnSessionChanged;
            session.SaveStateChanged -= OnSessionChanged;
        }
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

    /// <summary>导出实例用：退出胶囊不参与离屏渲染；屏幕实例始终不受影响。</summary>
    internal void SetExportMode(bool enabled)
    {
        exportMode = enabled;
        exitButton.IsVisible = enabled ? false : CurrentPresentation().ShowExitButton;
    }

    /// <summary>
    /// 供离屏导出使用：按指定目标 DIP 尺寸构造排版，不依赖 Bounds，也不触发全屏窗口。
    /// 调用后由 Host Measure/Arrange 该控件并 RenderTargetBitmap.Render。
    /// </summary>
    internal DisplayPlan PrepareForExport(Size size)
    {
        var snapshot = CurrentPresentation();
        exportSnapshot = snapshot;
        var result = BuildPlan(snapshot, size);
        plan = result;
        lastSize = size;
        lastDate = snapshot.Date;
        lastHeader = snapshot.ShowHeader;
        pageIndex = 0;
        Render(snapshot, result);
        return result;
    }

    internal void ShowExportPage(int index)
    {
        if (plan is null || plan.PageCount == 0)
        {
            return;
        }

        pageIndex = Math.Clamp(index, 0, plan.PageCount - 1);
        Render(exportSnapshot ?? CurrentPresentation(), plan);
    }

    private void Rebuild(bool force)
    {
        if (detached)
        {
            return;
        }

        var size = Bounds.Size;
        if (!(size.Width > 0) || !(size.Height > 0))
        {
            return;
        }

        var snapshot = CurrentPresentation();
        var showHeader = snapshot.ShowHeader;
        var previous = plan;
        if (!force
            && previous is not null
            && Math.Abs(lastSize.Width - size.Width) < 0.5
            && Math.Abs(lastSize.Height - size.Height) < 0.5
            && lastDate == snapshot.Date
            && lastHeader == showHeader)
        {
            return;
        }

        var resetPage = previous is null || lastDate != snapshot.Date;
        lastSize = size;
        lastDate = snapshot.Date;
        lastHeader = showHeader;
        plan = BuildPlan(snapshot, size);
        pageIndex = resetPage ? 0 : Math.Clamp(pageIndex, 0, Math.Max(0, plan.PageCount - 1));
        Render(snapshot, plan);
    }

    private BoardPresentationSnapshot CurrentPresentation() =>
        exportSnapshot ?? session?.CapturePresentationSnapshot()
        ?? throw new InvalidOperationException("看板缺少展示数据。");

    private DisplayPlan BuildPlan(BoardPresentationSnapshot snapshot, Size size)
    {
        // 准 4K（3840x2160）与 1080p 共用同一套基准：宽高取较小比例；超宽屏按 16:9 收敛。
        var scale = LayoutSolver.FontScaleFor(size.Width, size.Height);
        var baseFont = 78 * snapshot.FontScale * Math.Clamp(scale, 0.75, 2.4);
        var effectiveWidth = LayoutSolver.EffectiveWidth(size.Width, size.Height);
        return LayoutSolver.Solve(snapshot.Items, effectiveWidth, size.Height, snapshot.Template, baseFont,
            snapshot.ShowHeader, textMeasurer);
    }

    private void Render(BoardPresentationSnapshot snapshot, DisplayPlan current)
    {
        var dateString = snapshot.Date.ToString("yyyy年M月d日", CultureInfo.InvariantCulture);
        var className = snapshot.ClassName;
        dateText.Text = string.IsNullOrEmpty(className) ? dateString : className + "　" + dateString;
        dateText.FontSize = Math.Max(26, current.HeaderHeight * 0.32);
        subjectTitle.FontSize = Math.Max(26, current.HeaderHeight * 0.36);

        var marginX = current.Width * LayoutSolver.SafetyMarginRatio;
        var marginY = current.Height * LayoutSolver.SafetyMarginRatio;
        var tableWidth = Math.Max(200, current.Width - 2 * marginX);

        header.IsVisible = snapshot.ShowHeader;
        if (snapshot.ShowHeader)
        {
            header.Height = current.HeaderHeight;
            header.Width = tableWidth;
            header.HorizontalAlignment = HorizontalAlignment.Center;
            header.Margin = new Thickness(0, marginY, 0, 0);
            ApplyHeaderLayout(current);
        }

        footer.Height = current.FooterHeight;
        footer.IsVisible = current.FooterHeight > 0;
        exitButton.IsVisible = snapshot.ShowExitButton && !exportMode;
        pageText.IsVisible = !current.IsComplete || current.PageCount > 1;
        pageText.Text = !current.IsComplete
            ? current.IncompleteReason ?? "看板未能完整排版，已停止显示。"
            : current.PageCount > 1
            ? "第 " + (pageIndex + 1).ToString(CultureInfo.InvariantCulture) + " / "
              + current.PageCount.ToString(CultureInfo.InvariantCulture) + " 页"
            : string.Empty;

        content.Children.Clear();
        content.Width = tableWidth;
        content.HorizontalAlignment = HorizontalAlignment.Center;
        content.Margin = new Thickness(0, 0, 0, marginY);

        if (!current.IsComplete || current.PageCount == 0 || pageIndex < 0 || pageIndex >= current.PageCount)
        {
            return;
        }

        var page = current.Pages[pageIndex];
        var columns = LayoutTemplates.Columns(current.Template);
        var rowHeights = new List<string>(page.Rows.Count);
        foreach (var row in page.Rows)
        {
            rowHeights.Add(row.Height.ToString("0.###", CultureInfo.InvariantCulture) + "*");
        }

        var table = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("*", columns))),
            RowDefinitions = new RowDefinitions(string.Join(",", rowHeights)),
        };
        if (columns > 1)
        {
            table.ColumnSpacing = LayoutSolver.ColumnGap;
        }

        for (var rowIndex = 0; rowIndex < page.Rows.Count; rowIndex++)
        {
            foreach (var cell in page.Rows[rowIndex].Cells)
            {
                var control = BuildCell(current, cell);
                Grid.SetColumn(control, cell.SubjectIndex % columns);
                Grid.SetRow(control, rowIndex);
                table.Children.Add(control);
            }
        }

        content.Children.Add(table);
    }

    private void ApplyHeaderLayout(DisplayPlan current)
    {
        var columns = LayoutTemplates.Columns(current.Template);
        if (columns > 1)
        {
            // 多科列时不再放孤立的「科目」表头：只留班级+日期，跨满整行。
            headerLeft.IsVisible = false;
            header.ColumnDefinitions = new ColumnDefinitions("*");
            Grid.SetColumn(headerRight, 0);
        }
        else
        {
            headerLeft.IsVisible = true;
            var ratio = Math.Clamp(current.LabelRatio, 0.05, 0.5);
            header.ColumnDefinitions = new ColumnDefinitions(
                (ratio * 100).ToString("0.##", CultureInfo.InvariantCulture) + "*," +
                ((1 - ratio) * 100).ToString("0.##", CultureInfo.InvariantCulture) + "*");
            Grid.SetColumn(headerRight, 1);
        }
    }

    private Control BuildCell(DisplayPlan current, PlannedCell cell)
    {
        var displayLabel = cell.IsContinuation ? cell.Label + "（续）" : cell.Label;
        var labelFont = cell.LabelFontSize;
        if (cell.IsContinuation)
        {
            labelFont = LayoutSolver.LabelFontFor(cell.FontSize, displayLabel);
            var maxWidth = Math.Max(1, cell.LabelWidth - 2 * LayoutSolver.LabelPaddingX);
            var height = textMeasurer.MeasureLabel(displayLabel, labelFont, maxWidth).Height + 2 * LayoutSolver.LabelPaddingY;
            while (height > cell.LabelHeight + 0.01 && labelFont > LayoutSolver.LabelMinFontSize)
            {
                labelFont = Math.Max(LayoutSolver.LabelMinFontSize, labelFont - 1);
                height = textMeasurer.MeasureLabel(displayLabel, labelFont, maxWidth).Height + 2 * LayoutSolver.LabelPaddingY;
            }
        }

        var label = new Border
        {
            Background = new SolidColorBrush(LabelGray),
            BorderBrush = GridBrush,
            BorderThickness = cell.LabelOnTop
                ? new Thickness(0, 0, 0, LayoutSolver.TableLine)
                : new Thickness(0, 0, LayoutSolver.TableLine, 0),
            Padding = new Thickness(LayoutSolver.LabelPaddingX, LayoutSolver.LabelPaddingY),
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = new TextBlock
            {
                Text = displayLabel,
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
            FontSize = cell.FontSize,
            Foreground = new SolidColorBrush(Ink),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(LayoutSolver.CellPadding),
        };
        if (cell.Runs.Count > 0)
        {
            RichTextRenderer.Apply(body, cell.Runs, cell.FontSize, whiteboard: true);
        }

        var inner = new Grid();
        if (cell.LabelOnTop)
        {
            label.Height = cell.LabelHeight;
            inner.RowDefinitions = new RowDefinitions("Auto,*");
            inner.Children.Add(label);
            Grid.SetRow(label, 0);
            inner.Children.Add(body);
            Grid.SetRow(body, 1);
        }
        else
        {
            inner.ColumnDefinitions = new ColumnDefinitions(
                cell.LabelWidth.ToString("0.##", CultureInfo.InvariantCulture) + ",*");
            inner.Children.Add(label);
            inner.Children.Add(body);
            Grid.SetColumn(body, 1);
        }

        return new Border
        {
            Background = new SolidColorBrush(CellWhite),
            BorderBrush = GridBrush,
            BorderThickness = new Thickness(0, 0, 0, LayoutSolver.TableLine),
            ClipToBounds = true,
            Child = inner,
        };
    }

    /// <summary>翻页；只换当前页并重建该页控件，不重新测量。返回是否真的换了页。</summary>
    internal bool TryMovePage(int delta)
    {
        if (detached || plan is not { IsComplete: true } || plan.PageCount <= 1)
        {
            return false;
        }

        var next = Math.Clamp(pageIndex + delta, 0, plan.PageCount - 1);
        if (next == pageIndex)
        {
            return false;
        }

        pageIndex = next;
        Render(exportSnapshot ?? CurrentPresentation(), plan);
        return true;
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
        // 退出必须走窗口的 ExitRequested，由宿主复位 onScreen 并落盘。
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
            // 捕获指针：滑出按钮后释放必须收到 PointerReleased/CaptureLost，不能继续计时误退出。
            e.Pointer.Capture(target);
            e.Handled = true;
        };

        target.PointerReleased += (_, e) =>
        {
            exitPressed = false;
            exitTimer.Stop();
            exitHint.Text = "长按退出";
            target.Opacity = 0.92;
            e.Pointer.Capture(null);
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
        var position = e.GetPosition(this);
        var delta = SwipeGesture.DateDelta(position.X - swipeStart.X, position.Y - swipeStart.Y);
        if (delta == 0)
        {
            return;
        }

        var snapshot = exportSnapshot ?? session?.CapturePresentationSnapshot();
        if (snapshot is null)
        {
            return;
        }

        var action = BoardNavigation.ResolveHorizontal(plan?.PageCount ?? 0, pageIndex, delta,
            snapshot.AllowSwipeDate, snapshot.Date);
        switch (action)
        {
            case BoardNavigationAction.PreviousPage:
            case BoardNavigationAction.NextPage:
                TryMovePage(delta);
                break;
            case BoardNavigationAction.PreviousDate:
            case BoardNavigationAction.NextDate:
                if (session is not null) _ = MoveDaysSafelyAsync(delta);
                break;
        }
    }

    private async Task MoveDaysSafelyAsync(int delta)
    {
        try { await session!.MoveDaysAsync(delta).ConfigureAwait(true); }
        catch (Exception ex) { session?.Logger.Warning("看板切换日期失败：" + ex.Message); }
    }

    private void OnSwipePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => swipePointer = null;
}
