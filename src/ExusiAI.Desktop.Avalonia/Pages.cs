using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.Runtime;
using ExusiAI.Infrastructure;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// 首页：只展示真实运行时状态。统计来自内存中的插件运行时，
/// 日志索引在后台线程采集，构造函数里不做任何磁盘扫描。
/// </summary>
internal sealed class HomePage : UserControl, IPageActivated, IPageDeactivated
{
    private readonly Action<string> navigate;
    private readonly IReadOnlyList<string> packages;
    private readonly global::Avalonia.Controls.Primitives.UniformGrid toolGrid = new() { Columns = 2 };
    private readonly StackPanel runtimeList = new() { Spacing = 4 };
    private readonly StackPanel logList = new() { Spacing = 2 };
    private readonly TextBlock metricSummary = Ui.Label(string.Empty, "body");
    private readonly TextBlock metricsDetail = Ui.Label(string.Empty, "secondary");
    private EventHandler? entriesChanged;
    private CancellationTokenSource? lifetime;
    /// <summary>页面是否处于前台。隐藏时停止刷新，避免常驻页面持续消耗 UI 线程。</summary>
    private bool active;
    private bool metricsQueued;

    public HomePage(Action<string> navigate, IReadOnlyList<string> packages)
    {
        this.navigate = navigate;
        this.packages = packages;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                Ui.Label("首页", "pageTitle"),
                Ui.Label("ExusiAI 总览", "secondary"),
            },
        });

        var openWorkspace = new Button { Content = "插件管理", VerticalAlignment = VerticalAlignment.Center }.WithClass("accent");
        openWorkspace.Click += (_, _) => this.navigate("workspace");
        Grid.SetColumn(openWorkspace, 1);
        header.Children.Add(openWorkspace);

        var manage = new Button { Content = "管理" };
        manage.Click += (_, _) => this.navigate("workspace");

        var logs = new Button { Content = "运行日志" };
        logs.Click += (_, _) => this.navigate("logs");

        metricsDetail.IsVisible = false;
        var summaryPanel = new StackPanel
        {
            Spacing = 4,
            Children = { metricSummary, metricsDetail },
        };

        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Margin = new Thickness(28, 24, 28, 24),
                Spacing = 24,
                Children =
                {
                    header,
                    Ui.Card(summaryPanel),
                    Section("常用教学工具"),
                    toolGrid,
                    Section("插件运行状态", manage),
                    Ui.Card(runtimeList),
                    Section("最近日志", logs),
                    Ui.Card(logList),
                },
            },
        };
    }

    private static StackPanel Section(string title, Control? action = null)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { Ui.Label(title, "sectionTitle") },
        };

        if (action is not null)
        {
            action.VerticalAlignment = VerticalAlignment.Center;
            action.Margin = new Thickness(8, 0, 0, 0);
            row.Children.Add(action);
        }

        return row;
    }

    /// <summary>
    /// 合并刷新请求。首次显示会依次经过构造、Attached、OnActivated 三个入口，
    /// 旧实现每次都同步重算一遍（遍历包清单 + 重建指标 UI），首帧无谓多算两次。
    /// </summary>
    private void QueueMetricsRefresh()
    {
        if (metricsQueued)
        {
            return;
        }

        metricsQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            metricsQueued = false;
            if (active)
            {
                RefreshMetrics();
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>切回首页时刷新指标与最近活动；页面常驻后不会再走 Attached。</summary>
    public void OnActivated()
    {
        active = true;
        QueueMetricsRefresh();
        if (lifetime is { IsCancellationRequested: false } source)
        {
            _ = LoadLogsAsync(source.Token);
        }
    }

    /// <summary>切走后停止响应插件状态变更；切回时 OnActivated 会整体重算，不会丢状态。</summary>
    public void OnDeactivated() => active = false;

    protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        lifetime = new CancellationTokenSource();
        entriesChanged = (_, _) =>
        {
            if (!active)
            {
                return;
            }

            QueueMetricsRefresh();
        };
        if (App.Runtime is { } runtime)
        {
            runtime.EntriesChanged += entriesChanged;
        }

        QueueMetricsRefresh();
        _ = LoadLogsAsync(lifetime.Token);
    }

    protected override void OnDetachedFromVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (entriesChanged is not null && App.Runtime is { } runtime)
        {
            runtime.EntriesChanged -= entriesChanged;
        }

        entriesChanged = null;
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;
    }

    private void RefreshMetrics()
    {
        var entries = App.Runtime?.Entries ?? System.Collections.Immutable.ImmutableArray<ExtensionRuntimeEntry>.Empty;
        var enabled = packages.Count(PluginState.IsEnabled);
        var running = entries.Count(entry => entry.State == PackageState.Running);
        var failed = entries.Where(entry => entry.State == PackageState.Failed).ToArray();
        var classIsland = entries.FirstOrDefault(entry => string.Equals(
            entry.Package.Manifest.Id, "exusiai.classisland", StringComparison.OrdinalIgnoreCase));

        metricSummary.Text = "已启用 " + enabled + " / " + packages.Count + " · 运行中 " + running + " / " + packages.Count;
        metricsDetail.IsVisible = failed.Length > 0;
        metricsDetail.Text = failed.Length == 0
            ? string.Empty
            : "异常 " + failed.Length + " 个：" + string.Join("、", failed.Select(FriendlyName)) + "。请在「插件管理」查看原因。";

        toolGrid.Children.Clear();
        foreach (var (tag, title) in PluginPageEntries())
        {
            if (toolGrid.Children.Count >= 3)
            {
                break;
            }

            toolGrid.Children.Add(Tile(title, "插件提供的工具", () => this.navigate(tag)));
        }

        if (toolGrid.Children.Count < 4)
        {
            var hint = classIsland is null ? "未安装" : DescribeState(classIsland.State);
            toolGrid.Children.Add(Tile("课程与信息岛", hint, () => this.navigate("classisland-settings")));
        }

        if (toolGrid.Children.Count < 4)
        {
            toolGrid.Children.Add(Tile("更多工具", "在插件管理导入或启用插件", () => this.navigate("workspace")));
        }

        runtimeList.Children.Clear();
        if (entries.Count == 0)
        {
            runtimeList.Children.Add(Ui.Label("插件运行时尚未就绪。", "secondary"));
        }
        else
        {
            foreach (var entry in entries.OrderBy(entry => entry.Package.Manifest.Id, StringComparer.OrdinalIgnoreCase))
            {
                runtimeList.Children.Add(RuntimeRow(entry));
            }
        }
    }

    private IReadOnlyList<(string Tag, string Title)> PluginPageEntries()
    {
        var result = new List<(string, string)>();
        var entries = App.Runtime?.Entries ?? System.Collections.Immutable.ImmutableArray<ExtensionRuntimeEntry>.Empty;
        foreach (var entry in entries)
        {
            if (entry.State != PackageState.Running || entry.Instance is not IAvaloniaExtension extension)
            {
                continue;
            }

            try
            {
                foreach (var page in extension.GetPages())
                {
                    // 由父页内按钮打开的隐藏子页（如作业设置）不是首页的快捷工具。
                    if (!string.IsNullOrWhiteSpace(page.ParentTag))
                    {
                        continue;
                    }

                    result.Add((page.Tag, page.Title));
                }
            }
            catch (Exception exception)
            {
                App.Logger?.LogWarning(exception, "Failed to enumerate pages of {Package}.", entry.Package.Manifest.Id);
            }
        }

        return result;
    }

    private static Button Tile(string title, string hint, Action action)
    {
        var panel = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = title }.WithClass("cardTitle"),
                Ui.Label(hint, "secondary"),
            },
        };

        // 用 Button 而不是带 PointerPressed 的 Border：键盘 Tab/Enter/Space 与读屏都能操作，
        // 悬停/聚焦视觉交给 Fluent 的 Button 模板（旧 Border 永远拿不到键盘焦点）。
        var tile = new Button
        {
            Content = panel,
            MinHeight = 76,
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 12, 12),
        }.Themed(global::Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty, "ExusiSurfaceBrush")
         .Themed(global::Avalonia.Controls.Primitives.TemplatedControl.BorderBrushProperty, "ExusiDividerBrush");
        tile.Click += (_, _) => action();
        global::Avalonia.Automation.AutomationProperties.SetName(tile, title);
        return tile;
    }

    private static string FriendlyName(ExtensionRuntimeEntry entry) =>
        string.IsNullOrWhiteSpace(entry.Package.Manifest.DisplayName)
            ? entry.Package.Manifest.Id
            : entry.Package.Manifest.DisplayName;

    private static Control RuntimeRow(ExtensionRuntimeEntry entry)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4) };
        var lines = new StackPanel { Spacing = 2 };
        lines.Children.Add(new TextBlock { Text = FriendlyName(entry) }.WithClass("body"));
        lines.Children.Add(Ui.Label(entry.Package.Manifest.Id + " · " + DescribeState(entry.State), "secondary"));
        if (!string.IsNullOrWhiteSpace(entry.FailureMessage))
        {
            lines.Children.Add(Ui.Label(entry.FailureMessage!, "secondary"));
        }

        grid.Children.Add(lines);
        var pill = Ui.Pill(DescribeState(entry.State), BrushForState(entry.State));
        Grid.SetColumn(pill, 1);
        grid.Children.Add(pill);
        return grid;
    }

    private async Task LoadLogsAsync(CancellationToken token)
    {
        try
        {
            var scan = await Task.Run(LogFileIndex.Snapshot, token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                logList.Children.Clear();
                if (scan.Files.Count == 0)
                {
                    logList.Children.Add(Ui.Label(
                        scan.Errors.Count == 0 ? "暂无日志。" : "读取日志目录失败：" + string.Join("；", scan.Errors),
                        "secondary"));
                    return;
                }

                foreach (var file in scan.Files.Take(4))
                {
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4) };
                    row.Children.Add(new TextBlock
                    {
                        Text = Path.GetFileName(file.Path),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    }.WithClass("body"));
                    var time = Ui.Label(file.WrittenAt.ToLocalTime().ToString("MM-dd HH:mm:ss"), "secondary");
                    Grid.SetColumn(time, 1);
                    row.Children.Add(time);
                    logList.Children.Add(row);
                }

                if (scan.Errors.Count > 0)
                {
                    logList.Children.Add(Ui.Label("有日志目录无法读取，列表可能不完整。", "secondary"));
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            App.Logger?.LogWarning(exception, "Failed to index log files for the home page.");
        }
    }

    internal static string DescribeState(PackageState state) => state switch
    {
        PackageState.Running => "运行中",
        PackageState.Disabled => "已禁用",
        PackageState.Discovered or PackageState.Validated or PackageState.Loaded or PackageState.Initialized => "启动中",
        PackageState.Stopping => "停止中",
        PackageState.Stopped => "已停止",
        PackageState.Failed => "异常",
        _ => state.ToString(),
    };

    internal static string BrushForState(PackageState state) => state switch
    {
        PackageState.Running => "ExusiSuccessBrush",
        PackageState.Failed => "ExusiDangerBrush",
        PackageState.Stopping => "ExusiWarningBrush",
        PackageState.Discovered or PackageState.Validated or PackageState.Loaded or PackageState.Initialized => "ExusiWarningBrush",
        _ => "ExusiTextSecondaryBrush",
    };
}

internal sealed record PluginPackage(string Id, string Name, string Version, string Description);

internal sealed record LogFileEntry(string Path, DateTime WrittenAt, long Size);

/// <summary>日志索引结果：目录读不到不再等同于“没有日志”。</summary>
internal sealed record LogFileScanResult(IReadOnlyList<LogFileEntry> Files, IReadOnlyList<string> Errors);

/// <summary>日志目录索引：一次枚举拿到元数据，避免逐文件 stat。</summary>
internal static class LogFileIndex
{
    public static LogFileScanResult Snapshot()
    {
        var paths = new AppPaths();
        var directories = new[] { paths.LogsDirectory, DataRootFallback.GetLogsDirectory(paths) };
        var result = new List<LogFileEntry>();
        var errors = new List<string>();
        foreach (var directory in directories)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                foreach (var info in new DirectoryInfo(directory).EnumerateFiles("*.log"))
                {
                    result.Add(new LogFileEntry(info.FullName, info.LastWriteTime, info.Length));
                }
            }
            catch (Exception exception)
            {
                // 过去这里静默跳过，权限失败会被误显示成“还没有日志”。
                errors.Add(directory + "（" + exception.Message + "）");
            }
        }

        result.Sort((left, right) => right.WrittenAt.CompareTo(left.WrittenAt));
        return new LogFileScanResult(result, errors);
    }
}

internal static class PluginPackages
{
    public static IReadOnlyList<PluginPackage> Load(IReadOnlyList<string> ids)
    {
        var packagesDirectory = new AppPaths().PackagesDirectory;
        var list = new List<PluginPackage>();
        foreach (var id in ids)
        {
            var manifest = Path.Combine(packagesDirectory, id, "package.json");
            try
            {
                if (File.Exists(manifest))
                {
                    var node = JsonNode.Parse(File.ReadAllText(manifest)) as JsonObject;
                    list.Add(new PluginPackage(
                        id,
                        node?["name"]?.GetValue<string>() ?? id,
                        node?["version"]?.GetValue<string>() ?? "?",
                        node?["description"]?.GetValue<string>() ?? string.Empty));
                    continue;
                }
            }
            catch (Exception)
            {
            }

            list.Add(new PluginPackage(id, id, "?", string.Empty));
        }

        return list;
    }
}

/// <summary>
/// 插件工作台：工具栏 + 可筛选列表。所有磁盘操作（枚举清单、解压、打包、删除）
/// 都在线程池执行，UI 线程只负责渲染；卸载必须二次确认。
/// </summary>
internal sealed class WorkspacePage : UserControl, IPageActivated, IPageDeactivated
{
    private readonly List<string> packageIds;
    private readonly ObservableCollection<PluginPackage> visible = new();
    private readonly TextBox search = new TextBox { Width = 220 }.WithClass("search");
    private readonly ComboBox filter = new ComboBox { Width = 132 }.WithClass("filter");
    private readonly TextBlock summary = new TextBlock { VerticalAlignment = VerticalAlignment.Center }.WithClass("secondary");
    private readonly TextBlock statusText = new TextBlock();
    private readonly Border statusBar;
    private readonly Button importButton;
    private readonly Button clearFilter = new() { Content = "清除搜索与筛选", HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock emptyState = new TextBlock
    {
        Margin = new Thickness(0, 24),
        HorizontalAlignment = HorizontalAlignment.Center,
        IsVisible = false,
    }.WithClass("secondary");

    private readonly CancellationTokenSource lifetime = new();
    private IReadOnlyList<PluginPackage> all = Array.Empty<PluginPackage>();
    private EventHandler? entriesChanged;
    private IDisposable? statusTimer;
    private bool loading;
    /// <summary>页面是否处于前台。隐藏时不处理插件状态变更。</summary>
    private bool active;

    public WorkspacePage(IReadOnlyList<string> packages)
    {
        packageIds = packages.ToList();
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        filter.Items.Add("全部");
        filter.Items.Add("已启用");
        filter.Items.Add("已禁用");
        filter.Items.Add("运行中");
        filter.Items.Add("异常");
        // SelectedIndex 必须在条目存在之后再设，否则初始化器里设的值会被清空。
        filter.SelectedIndex = 0;

        importButton = new Button { Content = "导入插件 .zip" }.WithClass("accent");
        importButton.Click += async (_, _) => await ImportAsync();

        var openFolder = new Button { Content = "打开插件目录" };
        openFolder.Click += async (_, _) => await ShellHelper.OpenWithFallbackAsync(openFolder, RootDirectory, statusText);

        // 旧 Grid 在 760 DIP 最小窗口（页内容约 456 DIP）下固定宽度合计 >600，会直接裁掉右侧按钮。
        var toolbar = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        toolbar.Children.Add(search);
        toolbar.Children.Add(filter);
        toolbar.Children.Add(new Border { Height = 34, Child = summary });
        toolbar.Children.Add(openFolder);
        toolbar.Children.Add(importButton);

        clearFilter.Click += (_, _) =>
        {
            search.Text = string.Empty;
            filter.SelectedIndex = 0;
        };

        statusText.WithClass("secondary");
        statusBar = new Border
        {
            Child = statusText,
            IsVisible = false,
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 8, 0, 0),
        }.Themed(Border.BackgroundProperty, "ExusiSurfaceBrush");

        var list = new ListBox
        {
            ItemsSource = visible,
            MaxHeight = 640,
            Background = global::Avalonia.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 12, 0, 0),
        };
        list.ItemTemplate = new FuncDataTemplate<PluginPackage>((package, _) => Row(package), supportsRecycling: true);

        search.TextChanged += (_, _) => ApplyFilter();
        filter.SelectionChanged += (_, _) => ApplyFilter();

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                Ui.Label("插件管理", "pageTitle"),
                Ui.Label("开关记录启用偏好，运行状态以实际为准；禁用即停止插件服务。多数页面来自插件贡献。", "secondary"),
            },
        });

        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Margin = new Thickness(28, 24, 28, 24),
                Spacing = 16,
                Children = { header, toolbar, statusBar, list, emptyState, clearFilter },
            },
        };

        _ = RefreshAsync();
    }

    private static string RootDirectory => new AppPaths().PackagesDirectory;

    /// <summary>切回工作台时重新读取插件状态。</summary>
    public void OnActivated()
    {
        active = true;
        _ = RefreshAsync();
    }

    /// <summary>切走后停止响应插件状态变更，切回时由 OnActivated 重新读取。</summary>
    public void OnDeactivated() => active = false;

    protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        entriesChanged = (_, _) =>
        {
            if (!active)
            {
                return;
            }

            Dispatcher.UIThread.Post(() => { ApplyFilter(); UpdateSummary(); });
        };
        if (App.Runtime is { } runtime)
        {
            runtime.EntriesChanged += entriesChanged;
        }

        ApplyFilter();
        UpdateSummary();
    }

    protected override void OnDetachedFromVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (entriesChanged is not null && App.Runtime is { } runtime)
        {
            runtime.EntriesChanged -= entriesChanged;
        }

        entriesChanged = null;
        statusTimer?.Dispose();
        statusTimer = null;
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private async Task RefreshAsync()
    {
        if (loading)
        {
            return;
        }

        loading = true;
        try
        {
            var ids = packageIds.ToArray();
            var loaded = await Task.Run(() => PluginPackages.Load(ids), lifetime.Token).ConfigureAwait(true);
            all = loaded;
            ApplyFilter();
            UpdateSummary();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowStatus("读取插件列表失败：" + exception.Message, isError: true);
        }
        finally
        {
            loading = false;
        }
    }

    private ExtensionRuntimeEntry? EntryFor(string id) =>
        App.Runtime?.Entries.FirstOrDefault(entry =>
            string.Equals(entry.Package.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));

    private void UpdateSummary()
    {
        var enabled = packageIds.Count(PluginState.IsEnabled);
        var running = packageIds.Count(id => EntryFor(id)?.State == PackageState.Running);
        summary.Text = "已安装 " + packageIds.Count + " · 已启用 " + enabled + " · 运行中 " + running;
    }

    private void ApplyFilter()
    {
        var keyword = search.Text?.Trim() ?? string.Empty;
        var mode = filter.SelectedIndex;
        visible.Clear();
        foreach (var package in all)
        {
            if (keyword.Length > 0 &&
                package.Name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                package.Id.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            var entry = EntryFor(package.Id);
            var enabledPreference = PluginState.IsEnabled(package.Id);
            var keep = mode switch
            {
                // 前两项按“启用偏好”，后两项按“运行时实际状态”，不要把两者混成同一个词。
                1 => enabledPreference,
                2 => !enabledPreference,
                3 => entry?.State == PackageState.Running,
                4 => entry?.State == PackageState.Failed,
                _ => true,
            };
            if (keep)
            {
                visible.Add(package);
            }
        }

        emptyState.Text = all.Count == 0
            ? "还没有安装任何插件。点击「导入插件 .zip」添加，或把插件包解压到 " + RootDirectory
            : "没有符合当前筛选条件的插件。";
        emptyState.IsVisible = visible.Count == 0;
        clearFilter.IsVisible = visible.Count == 0 && all.Count > 0;
    }

    private void ShowStatus(string message, bool isError)
    {
        statusText.Text = message;
        statusText.Classes.Remove("danger");
        if (isError)
        {
            statusText.Classes.Add("danger");
        }

        statusBar.IsVisible = true;
        statusTimer?.Dispose();
        // 状态自己收起来，避免一直占着一行并挤动列表。
        statusTimer = DispatcherTimer.RunOnce(() => statusBar.IsVisible = false, TimeSpan.FromSeconds(6));
    }

    private Control Row(PluginPackage package)
    {
        var entry = EntryFor(package.Id);
        var runtimeLabel = entry is null
            ? (App.Runtime is null ? "运行时未就绪" : "未加载")
            : HomePage.DescribeState(entry.State);

        var avatar = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = string.IsNullOrEmpty(package.Name) ? "?" : package.Name[..1].ToUpperInvariant(),
                FontSize = 18,
                FontWeight = global::Avalonia.Media.FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            }.Themed(TextBlock.ForegroundProperty, "ExusiAccentTextBrush"),
        }.Themed(Border.BackgroundProperty, "ExusiSurfaceHoverBrush");

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        nameRow.Children.Add(new TextBlock { Text = package.Name }.WithClass("cardTitle"));
        var pill = Ui.Pill(runtimeLabel, entry is null ? "ExusiTextSecondaryBrush" : HomePage.BrushForState(entry.State));
        nameRow.Children.Add(pill);

        var info = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                nameRow,
                Ui.Label(package.Id + " · " + package.Version, "secondary"),
                new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(package.Description) ? "无描述" : package.Description,
                    MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                }.WithClass("secondary"),
            },
        };

        var updating = false;
        var toggle = new ToggleSwitch
        {
            // 开关表达“启用偏好”，状态徽标表达运行时实际结果，两者不能互相硬凑。
            IsChecked = PluginState.IsEnabled(package.Id),
            OnContent = "启用",
            OffContent = "禁用",
            MinWidth = 88,
            VerticalAlignment = VerticalAlignment.Center,
        };
        global::Avalonia.Automation.AutomationProperties.SetName(toggle, "插件开关 " + package.Id);

        void SetToggle(bool value)
        {
            updating = true;
            toggle.IsChecked = value;
            updating = false;
        }

        toggle.IsCheckedChanged += async (_, _) =>
        {
            if (updating)
            {
                return;
            }

            var on = toggle.IsChecked == true;
            // 同一张卡片的连点锁住开关；跨卡片的启停与导入/导出/卸载由事务服务的同一把 gate 串行化。
            toggle.IsEnabled = false;
            try
            {
                var result = await PluginPackageTransactions.Current.SetEnabledAsync(package.Id, on);
                SetToggle(result.Enabled);
                if (!result.Success)
                {
                    ShowStatus(package.Name + " " + (result.FailureMessage ?? "切换失败，已保持原状态。"), isError: true);
                }
                else
                {
                    ShowStatus(package.Name + (result.Enabled ? " 已启用。" : " 已禁用。"), isError: false);
                }

                UpdateSummary();
                ApplyFilter();
            }
            catch (Exception exception)
            {
                SetToggle(!on);
                ShowStatus(package.Name + " 切换失败：" + exception.Message, isError: true);
            }
            finally
            {
                toggle.IsEnabled = true;
            }
        };

        var menu = new MenuFlyout();
        var export = new MenuItem { Header = "导出 .zip" };
        export.Click += async (_, _) => await ExportAsync(package);
        var open = new MenuItem { Header = "打开目录" };
        open.Click += async (_, _) => await ShellHelper.OpenWithFallbackAsync(this, PluginState.PackageDirectory(package.Id), statusText);
        var uninstall = new MenuItem { Header = "卸载插件…" }.WithClass("danger");
        uninstall.Click += async (_, _) => await UninstallAsync(package);
        menu.Items.Add(export);
        menu.Items.Add(open);
        menu.Items.Add(new Separator());
        menu.Items.Add(uninstall);

        var more = new Button
        {
            Content = "⋯",
            Width = 36,
            Height = 32,
            Flyout = menu,
            VerticalAlignment = VerticalAlignment.Center,
        };
        global::Avalonia.Automation.AutomationProperties.SetName(more, "更多操作 " + package.Id);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { toggle, more },
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12 };
        grid.Children.Add(avatar);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        var card = Ui.Card(grid);
        card.Padding = new Thickness(14, 10);
        card.Margin = new Thickness(0, 0, 0, 8);
        card.MinHeight = 88;
        return card;
    }

    private async Task UninstallAsync(PluginPackage package)
    {
        if (!await ConfirmAsync(this, "卸载插件",
                "将停止 " + package.Name + "，并把它从插件根目录原子移入事务回收站后清理。此操作不可撤销；若文件仍被占用，原目录会完整保留并保持禁用。",
                "卸载"))
        {
            return;
        }

        try
        {
            var result = await PluginPackageTransactions.Current.UninstallAsync(package.Id, lifetime.Token);
            if (result.Success)
            {
                packageIds.RemoveAll(id => string.Equals(id, package.Id, StringComparison.OrdinalIgnoreCase));
                all = all.Where(item => !string.Equals(item.Id, package.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
            }

            // 失败可能只停掉了运行时或已改禁用偏好；无论成功失败都按真实状态刷新列表。
            ApplyFilter();
            UpdateSummary();
            ShowStatus(package.Name + " " + result.Message, isError: !result.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowStatus(package.Name + " 卸载失败：" + exception.Message, isError: true);
        }
    }

    private async Task ImportAsync()
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null)
            {
                return;
            }

            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入插件包",
                AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("插件包") { Patterns = new[] { "*.zip" } } },
            });
            var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            importButton.IsEnabled = false;
            var outcome = await PluginPackageTransactions.Current.ImportAsync(
                path,
                async (staged, existing) =>
                {
                    var installed = existing is null
                        ? string.Empty
                        : "当前已安装 " + existing.DisplayName + " " + existing.Version + "。";
                    return await ConfirmAsync(this, "替换插件",
                        installed + "将先完整停止旧版本，再用 " + staged.DisplayName + " " + staged.Version +
                        " 替换其插件目录。旧版本会保留到替换成功；任何一步失败都会保持或恢复旧文件与原启用偏好。" +
                        "替换完成后需重启 ExusiAI 才会加载新版本。",
                        "停止并替换");
                },
                lifetime.Token);
            if (outcome.Canceled)
            {
                ShowStatus(outcome.Message, isError: false);
                return;
            }

            if (!outcome.Success)
            {
                ShowStatus(outcome.Message, isError: true);
                return;
            }

            var id = outcome.PackageId!;
            if (!packageIds.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                packageIds.Add(id);
            }

            await RefreshAsync();
            UpdateSummary();
            ApplyFilter();
            // 运行时只在启动时注册插件包；替换后新版本也必须重启才会进入导航。
            ShowStatus(outcome.Message, isError: false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowStatus("导入失败：" + exception.Message, isError: true);
        }
        finally
        {
            importButton.IsEnabled = true;
        }
    }

    private async Task ExportAsync(PluginPackage package)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top is null)
            {
                return;
            }

            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出插件包",
                SuggestedFileName = package.Id + ".zip",
                FileTypeChoices = new[] { new FilePickerFileType("插件包") { Patterns = new[] { "*.zip" } } },
            });
            var path = file?.TryGetLocalPath();
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            var result = await PluginPackageTransactions.Current.ExportAsync(package.Id, path, lifetime.Token);
            ShowStatus(result.Message, isError: !result.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowStatus("导出失败：" + exception.Message, isError: true);
        }
    }

    /// <summary>破坏性操作的二次确认；返回用户是否确认。</summary>
    private static async Task<bool> ConfirmAsync(Control anchor, string title, string message, string confirmText)
    {
        var owner = TopLevel.GetTopLevel(anchor) as Window;
        var confirmed = false;

        var confirm = new Button { Content = confirmText, HorizontalAlignment = HorizontalAlignment.Right }.WithClass("danger");
        var cancel = new Button { Content = "取消", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, confirm },
        };

        var dialog = new Window
        {
            Title = title,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(24),
                Spacing = 16,
                Children = { new TextBlock { Text = message }.WithClass("body"), buttons },
            },
        };

        confirm.Click += (_, _) =>
        {
            confirmed = true;
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();

        if (owner is not null)
        {
            await dialog.ShowDialog(owner);
        }
        else
        {
            dialog.Show();
        }

        return confirmed;
    }
}
