using System;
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

    private CancellationTokenSource? lifetime;
    private IDisposable? statusTimer;
    private bool loading;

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
                // 文案与真实剪枝口径一致：宿主日志按次轮转，插件日志目前不自动清理。
                Ui.Label("宿主日志每次启动一个文件，保留最近 10 次；插件日志不自动清理。双击行可打开文件。", "secondary"),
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
        Content = root;
    }

    private static string LogsDirectory => new AppPaths().LogsDirectory;

    private static Control ColumnHeader()
    {
        // 列宽必须与数据行的 ColumnDefinitions 完全一致，否则表头与内容对不齐。
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,140,88,72,Auto"),
            ColumnSpacing = 12,
            Margin = new Thickness(12, 0, 12, 0),
        };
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
        return grid;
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
            var snapshot = await Task.Run(LogFileIndex.Snapshot, lifetime?.Token ?? CancellationToken.None);
            if (lifetime is null || lifetime.IsCancellationRequested)
            {
                return;
            }

            lastScan = DateTime.UtcNow;
            files.Clear();
            foreach (var entry in snapshot)
            {
                files.Add(entry);
            }

            summary.Text = "共 " + snapshot.Count + " 个 · 最近扫描 " + DateTime.Now.ToString("HH:mm:ss");
            empty.Text = "日志目录里还没有文件。应用启动后会自动生成第一条日志。";
            empty.IsVisible = snapshot.Count == 0;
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

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,140,88,72,Auto"),
            ColumnSpacing = 12,
        };
        grid.Children.Add(name);
        Grid.SetColumn(time, 1);
        grid.Children.Add(time);
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);
        grid.Children.Add(source);
        var action = open;
        Grid.SetColumn(action, 4);
        grid.Children.Add(action);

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
            return "宿主";
        }

        return name.StartsWith("plugin-", StringComparison.OrdinalIgnoreCase) ? "插件" : "其它";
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
