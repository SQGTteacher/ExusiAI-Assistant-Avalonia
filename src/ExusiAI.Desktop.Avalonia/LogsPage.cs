using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ExusiAI.Infrastructure;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// 运行日志：紧凑虚拟化列表 + 后台扫描。
/// 旧实现每次导航都在 UI 线程枚举目录并逐文件 stat，还把每行做成独立描边卡片（行高 ~68 DIP）。
/// </summary>
internal sealed class LogsPage : UserControl, IPageActivated
{
    private readonly ObservableCollection<LogFileEntry> files = new();
    private readonly ListBox list;
    private readonly TextBlock summary = new TextBlock { VerticalAlignment = VerticalAlignment.Center }.WithClass("secondary");
    private readonly TextBlock empty = new TextBlock
    {
        Margin = new Thickness(0, 24),
        HorizontalAlignment = HorizontalAlignment.Center,
        IsVisible = false,
    }.WithClass("secondary");
    private readonly TextBlock statusText = new TextBlock();
    private readonly Border statusBar;
    private readonly Button refresh;
    private readonly List<Grid> rowGrids = new();

    private const string WideColumns = "*,140,88,72,Auto";
    private const string CompactColumns = "*,112,64,56,Auto";
    private const double CompactThreshold = 620;

    private CancellationTokenSource? lifetime;
    private IDisposable? statusTimer;
    private bool loading;
    private Grid? columnHeaderGrid;
    private double layoutWidth;

    public LogsPage()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        refresh = new Button { Content = "刷新" };
        refresh.Click += async (_, _) => await ReloadAsync(force: true);

        var openFolder = new Button { Content = "打开日志文件夹" }.WithClass("accent");
        openFolder.Click += async (_, _) => await ShellHelper.OpenWithFallbackAsync(openFolder, LogsDirectory, statusText);

        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        toolbar.Children.Add(summary);
        Grid.SetColumn(refresh, 1);
        toolbar.Children.Add(refresh);
        Grid.SetColumn(openFolder, 2);
        toolbar.Children.Add(openFolder);

        statusText.WithClass("secondary");
        statusBar = new Border
        {
            Child = statusText,
            IsVisible = false,
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(6),
        }.Themed(Border.BackgroundProperty, "ExusiSurfaceBrush");

        list = new ListBox
        {
            ItemsSource = files,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        list.ItemTemplate = new FuncDataTemplate<LogFileEntry>((entry, _) => Row(entry), supportsRecycling: true);
        // 双击直接打开日志文件，是最常用的动作。
        list.DoubleTapped += async (_, _) =>
        {
            if (list.SelectedItem is LogFileEntry entry)
            {
                await ShellHelper.OpenWithFallbackAsync(this, entry.Path, statusText);
            }
        };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                Ui.Label("运行日志", "pageTitle"),
                Ui.Label("宿主与插件的运行时日志写进同一个会话文件，每次启动一个、保留最近 10 次；插件故障报告不自动清理。双击行可打开文件。", "secondary"),
            },
        });

        // 每个子元素都必须显式设置行号，否则会全部落在第 0 行并与页头重叠。
        var columnHeader = ColumnHeader();
        var listHost = new Panel { Children = { list, empty } };

        var root = new Grid
        {
            Margin = new Thickness(28, 24, 28, 24),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*"),
            RowSpacing = 12,
        };
        root.Children.Add(header);
        Grid.SetRow(toolbar, 1);
        root.Children.Add(toolbar);
        Grid.SetRow(statusBar, 2);
        root.Children.Add(statusBar);
        Grid.SetRow(columnHeader, 3);
        root.Children.Add(columnHeader);
        Grid.SetRow(listHost, 4);
        root.Children.Add(listHost);
        root.SizeChanged += (_, _) =>
        {
            layoutWidth = root.Bounds.Width;
            ApplyColumnLayout();
        };
        Content = root;
    }

    private static string LogsDirectory => new AppPaths().LogsDirectory;

    private Grid ColumnHeader()
    {
        // 列宽必须与数据行的 ColumnDefinitions 完全一致，否则表头与内容对不齐。
        var grid = new Grid
        {
            ColumnDefinitions = ColumnsForCurrentWidth(),
            ColumnSpacing = CurrentColumnSpacing(),
            Margin = new Thickness(12, 0, 12, 0),
        };
        columnHeaderGrid = grid;
        grid.Children.Add(Ui.Label("文件", "secondary"));
        var time = Ui.Label("时间", "secondary");
        Grid.SetColumn(time, 1);
        grid.Children.Add(time);
        var size = Ui.Label("大小", "secondary");
        size.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);
        var source = Ui.Label("来源", "secondary");
        source.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(source, 3);
        grid.Children.Add(source);
        var action = Ui.Label("操作", "secondary");
        action.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(action, 4);
        grid.Children.Add(action);
        return grid;
    }

    private bool IsCompact => layoutWidth > 0 && layoutWidth < CompactThreshold;

    private ColumnDefinitions ColumnsForCurrentWidth() =>
        new(IsCompact ? CompactColumns : WideColumns);

    private double CurrentColumnSpacing() => IsCompact ? 8 : 12;

    private void ApplyColumnLayout()
    {
        if (columnHeaderGrid is not null)
        {
            columnHeaderGrid.ColumnDefinitions = ColumnsForCurrentWidth();
            columnHeaderGrid.ColumnSpacing = CurrentColumnSpacing();
        }

        foreach (var grid in rowGrids)
        {
            grid.ColumnDefinitions = ColumnsForCurrentWidth();
            grid.ColumnSpacing = CurrentColumnSpacing();
        }
    }

    protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        lifetime = new CancellationTokenSource();
        _ = ReloadAsync(force: false);
    }

    /// <summary>切回日志页时按防抖规则重新扫描。</summary>
    public void OnActivated() => _ = ReloadAsync(force: false);

    protected override void OnDetachedFromVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;
        statusTimer?.Dispose();
        statusTimer = null;
    }

    private async Task ReloadAsync(bool force)
    {
        if (loading)
        {
            return;
        }

        // 非强制刷新时 1.5 秒内不重复扫目录：导航来回切换不应该反复打盘。
        if (!force && lastScan is { } previous && DateTime.UtcNow - previous < TimeSpan.FromSeconds(1.5) && files.Count > 0)
        {
            return;
        }

        loading = true;
        refresh.IsEnabled = false;
        try
        {
            var scan = await Task.Run(LogFileIndex.Snapshot, lifetime?.Token ?? CancellationToken.None);
            if (lifetime is null || lifetime.IsCancellationRequested)
            {
                return;
            }

            lastScan = DateTime.UtcNow;
            rowGrids.Clear();
            files.Clear();
            foreach (var entry in scan.Files)
            {
                files.Add(entry);
            }

            summary.Text = "共 " + scan.Files.Count + " 个 · 最近扫描 " + DateTime.Now.ToString("HH:mm:ss");
            if (scan.Errors.Count > 0)
            {
                // 权限/IO 失败不能落成“还没有日志”：必须让用户看到是读不到。
                var message = string.Join("；", scan.Errors);
                empty.Text = "无法读取日志目录：" + message;
                empty.IsVisible = scan.Files.Count == 0;
                ShowStatus("部分日志目录无法读取：" + message, isError: true);
            }
            else
            {
                empty.Text = "日志目录里还没有文件。应用启动后会自动生成第一条日志。";
                empty.IsVisible = scan.Files.Count == 0;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowStatus("扫描日志失败：" + exception.Message, isError: true);
        }
        finally
        {
            loading = false;
            refresh.IsEnabled = true;
        }
    }

    private DateTime? lastScan;

    private Control Row(LogFileEntry entry)
    {
        var name = new TextBlock
        {
            Text = Path.GetFileName(entry.Path),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        }.WithClass("body");
        // 文件名普遍很长，把完整路径挂到提示上，省得用户去猜。
        ToolTip.SetTip(name, entry.Path);

        var time = new TextBlock
        {
            Text = entry.WrittenAt.ToLocalTime().ToString("MM-dd HH:mm:ss"),
            VerticalAlignment = VerticalAlignment.Center,
        }.WithClass("secondary");

        var size = new TextBlock
        {
            Text = FormatSize(entry.Size),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        }.WithClass("secondary");

        var source = Ui.Pill(SourceOf(entry.Path), SourceBrush(entry.Path));
        Grid.SetColumn(source, 3);
        source.HorizontalAlignment = HorizontalAlignment.Right;

        var open = new Button { Content = "打开", VerticalAlignment = VerticalAlignment.Center };
        open.Click += async (_, _) => await ShellHelper.OpenWithFallbackAsync(open, entry.Path, statusText);
        global::Avalonia.Automation.AutomationProperties.SetName(open, "打开日志 " + Path.GetFileName(entry.Path));

        var copy = new Button { Content = "复制", VerticalAlignment = VerticalAlignment.Center };
        copy.Click += async (_, _) =>
        {
            var copied = await ShellHelper.TryCopyAsync(copy, entry.Path);
            ShowStatus(copied ? "已复制日志路径：" + entry.Path : "复制失败：剪贴板不可用。", isError: !copied);
        };
        global::Avalonia.Automation.AutomationProperties.SetName(copy, "复制日志路径 " + Path.GetFileName(entry.Path));

        var grid = new Grid
        {
            ColumnDefinitions = ColumnsForCurrentWidth(),
            ColumnSpacing = CurrentColumnSpacing(),
        };
        grid.Children.Add(name);
        Grid.SetColumn(time, 1);
        grid.Children.Add(time);
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);
        grid.Children.Add(source);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { open, copy },
        };
        Grid.SetColumn(actions, 4);
        grid.Children.Add(actions);
        rowGrids.Add(grid);

        return new Border
        {
            Child = grid,
            MinHeight = 46,
            Padding = new Thickness(12, 4),
            Background = Brushes.Transparent,
        };
    }

    private static string FormatSize(long bytes) => bytes >= 1024 * 1024
        ? (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB"
        : (bytes / 1024.0).ToString("0.0") + " KB";

    private static string SourceOf(string path)
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith("exusiai-", StringComparison.OrdinalIgnoreCase))
        {
            return "会话";
        }

        return name.StartsWith("plugin-", StringComparison.OrdinalIgnoreCase) ? "故障报告" : "其它";
    }

    private static string SourceBrush(string path) =>
        Path.GetFileName(path).StartsWith("exusiai-", StringComparison.OrdinalIgnoreCase)
            ? "ExusiAccentBrush"
            : "ExusiTextSecondaryBrush";

    private void ShowStatus(string message, bool isError)
    {
        statusText.Text = message;
        statusBar.IsVisible = true;
        statusTimer?.Dispose();
        statusTimer = DispatcherTimer.RunOnce(() => statusBar.IsVisible = false, TimeSpan.FromSeconds(6));
        if (isError)
        {
            statusText.Classes.Add("danger");
        }
        else
        {
            statusText.Classes.Remove("danger");
        }
    }
}
