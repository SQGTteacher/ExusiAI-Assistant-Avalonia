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
    private readonly global::Avalonia.Controls.Primitives.UniformGrid metricRow = new() { Columns = 3 };
    private readonly global::Avalonia.Controls.Primitives.UniformGrid toolGrid = new() { Columns = 2 };
    private readonly StackPanel runtimeList = new() { Spacing = 4 };
    private readonly StackPanel logList = new() { Spacing = 2 };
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

        var openWorkspace = new Button { Content = "打开插件工作台", VerticalAlignment = VerticalAlignment.Center }.WithClass("accent");
        openWorkspace.Click += (_, _) => this.navigate("workspace");
        Grid.SetColumn(openWorkspace, 1);
        header.Children.Add(openWorkspace);

        var manage = new Button { Content = "管理" };
        manage.Click += (_, _) => this.navigate("workspace");

        var logs = new Button { Content = "运行日志" };
        logs.Click += (_, _) => this.navigate("logs");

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
                    metricRow,
                    Section("常用教学工具"),
                    toolGrid,
                    Section("插件运行状态", manage),
                    Ui.Card(runtimeList),
                    Section("最近活动", logs),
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
        var classIsland = entries.FirstOrDefault(entry => string.Equals(
            entry.Package.Manifest.Id, "exusiai.classisland", StringComparison.OrdinalIgnoreCase));

        metricRow.Children.Clear();
        metricRow.Children.Add(MetricCard("插件状态", enabled + " / " + packages.Count, "已启用 / 已安装", "ExusiAccentBrush"));
        metricRow.Children.Add(MetricCard("运行中", running + " / " + packages.Count, "插件服务正在运行", "ExusiSuccessBrush"));
        metricRow.Children.Add(classIsland is null
            ? MetricCard("ClassIsland", "未安装", "找不到 exusiai.classisland 插件包", "ExusiWarningBrush")
            : MetricCard("ClassIsland", DescribeState(classIsland.State),
                classIsland.FailureMessage ?? "课表 · 组件 · 自动化", BrushForState(classIsland.State)));

        toolGrid.Children.Clear();
        var classIslandTile = Tile("课程与信息岛", classIsland is null ? "未安装" : DescribeState(classIsland.State), () => this.navigate("classisland-settings"));
        toolGrid.Children.Add(classIslandTile);

        foreach (var (tag, title) in PluginPageEntries())
        {
            if (toolGrid.Children.Count >= 4)
            {
                break;
            }

            toolGrid.Children.Add(Tile(title, "插件提供的工具", () => this.navigate(tag)));
        }

        if (toolGrid.Children.Count < 4)
        {
            toolGrid.Children.Add(Tile("更多工具", "在插件工作台导入或启用插件", () => this.navigate("workspace")));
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

    private static Border MetricCard(string title, string value, string hint, string brushKey)
    {
        var panel = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                Ui.Label(title, "secondary"),
                new TextBlock { Text = value }.WithClass("metric").Themed(TextBlock.ForegroundProperty, brushKey),
                Ui.Label(hint, "secondary"),
            },
        };

        var card = Ui.Card(panel);
        card.Margin = new Thickness(0, 0, 12, 0);
        return card;
    }

    private static Border Tile(string title, string hint, Action action)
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

        var tile = new Border
        {
            Child = panel,
            MinHeight = 76,
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 12, 12),
            VerticalAlignment = VerticalAlignment.Top,
            Cursor = new global::Avalonia.Input.Cursor(global::Avalonia.Input.StandardCursorType.Hand),
        }.Themed(Border.BackgroundProperty, "ExusiSurfaceBrush")
         .Themed(Border.BorderBrushProperty, "ExusiDividerBrush");
        tile.PointerPressed += (_, _) => action();
        global::Avalonia.Automation.AutomationProperties.SetName(tile, title);
        return tile;
    }

    private static Control RuntimeRow(ExtensionRuntimeEntry entry)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4) };
        grid.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = entry.Package.Manifest.Id }.WithClass("body"),
                string.IsNullOrWhiteSpace(entry.FailureMessage)
                    ? Ui.Label(DescribeState(entry.State), "secondary")
                    : Ui.Label(entry.FailureMessage!, "secondary"),
            },
        });

        var pill = Ui.Pill(DescribeState(entry.State), BrushForState(entry.State));
        Grid.SetColumn(pill, 1);
        grid.Children.Add(pill);
        return grid;
    }

    private async Task LoadLogsAsync(CancellationToken token)
    {
        try
        {
            var files = await Task.Run(LogFileIndex.Snapshot, token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                logList.Children.Clear();
                if (files.Count == 0)
                {
                    logList.Children.Add(Ui.Label("暂无日志。", "secondary"));
                    return;
                }

                foreach (var file in files.Take(4))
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

/// <summary>日志目录索引：一次枚举拿到元数据，避免逐文件 stat。</summary>
internal static class LogFileIndex
{
    public static IReadOnlyList<LogFileEntry> Snapshot()
    {
        var paths = new AppPaths();
        var directories = new[] { paths.LogsDirectory, Path.Combine(Path.GetTempPath(), "ExusiAI", "logs") };
        var result = new List<LogFileEntry>();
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
            catch (Exception)
            {
                // 目录不可读时跳过：首页只是索引，不值得因此报错。
            }
        }

        result.Sort((left, right) => right.WrittenAt.CompareTo(left.WrittenAt));
        return result;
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
        filter.Items.Add("异常");
        // SelectedIndex 必须在条目存在之后再设，否则初始化器里设的值会被清空。
        filter.SelectedIndex = 0;

        importButton = new Button { Content = "导入插件 .zip" }.WithClass("accent");
        importButton.Click += async (_, _) => await ImportAsync();

        var openFolder = new Button { Content = "打开插件目录" };
        openFolder.Click += async (_, _) => await ShellHelper.OpenWithFallbackAsync(openFolder, RootDirectory, statusText);

        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"), ColumnSpacing = 8 };
        toolbar.Children.Add(search);
        Grid.SetColumn(filter, 1);
        toolbar.Children.Add(filter);
        Grid.SetColumn(summary, 2);
        toolbar.Children.Add(summary);
        Grid.SetColumn(openFolder, 3);
        toolbar.Children.Add(openFolder);
        Grid.SetColumn(importButton, 4);
        toolbar.Children.Add(importButton);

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
                Ui.Label("插件工作台", "pageTitle"),
                Ui.Label("启用即启动插件服务，禁用即停止；单个插件异常不会影响宿主。", "secondary"),
            },
        });

        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Margin = new Thickness(28, 24, 28, 24),
                Spacing = 16,
                Children = { header, toolbar, statusBar, list, emptyState },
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
        summary.Text = "已安装 " + packageIds.Count + " · 已启用 " + enabled;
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
            var state = entry?.State ?? PackageState.Disabled;
            var keep = mode switch
            {
                1 => state == PackageState.Running,
                2 => state != PackageState.Running && state != PackageState.Failed,
                3 => state == PackageState.Failed,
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
    }

    private void ShowStatus(string message, bool isError)
    {
        statusText.Text = message;
        statusText.WithClass(isError ? "danger" : "secondary");
        statusBar.IsVisible = true;
        statusTimer?.Dispose();
        // 状态自己收起来，避免一直占着一行并挤动列表。
        statusTimer = DispatcherTimer.RunOnce(() => statusBar.IsVisible = false, TimeSpan.FromSeconds(6));
    }

    private Control Row(PluginPackage package)
    {
        var entry = EntryFor(package.Id);
        var state = entry?.State ?? PackageState.Disabled;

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
            }.Themed(TextBlock.ForegroundProperty, "ExusiAccentBrush"),
        }.Themed(Border.BackgroundProperty, "ExusiSurfaceHoverBrush");

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        nameRow.Children.Add(new TextBlock { Text = package.Name }.WithClass("cardTitle"));
        var pill = Ui.Pill(HomePage.DescribeState(state), HomePage.BrushForState(state));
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
            IsChecked = state == PackageState.Running || (entry is null && PluginState.IsEnabled(package.Id)),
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
            // 连点会把两次切换交错，先锁住开关、完成后再放开。
            toggle.IsEnabled = false;
            try
            {
                if (App.Runtime is not { } runtime)
                {
                    SetToggle(!on);
                    ShowStatus("插件运行时尚未就绪，请稍后再试。", isError: true);
                    return;
                }

                await runtime.SetEnabledAsync(package.Id, on);
                var after = EntryFor(package.Id);
                var actual = after?.State ?? PackageState.Disabled;
                if (on && actual != PackageState.Running)
                {
                    PluginState.SetEnabled(package.Id, false);
                    SetToggle(false);
                    ShowStatus(package.Name + " 启用失败，已保持禁用。" +
                               (after?.FailureMessage is { } message ? "原因：" + message : string.Empty), isError: true);
                }
                else
                {
                    PluginState.SetEnabled(package.Id, on);
                    ShowStatus(package.Name + (on ? " 已启用。" : " 已禁用。"), isError: false);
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
                "将停止并永久删除 " + package.Name + " 的插件目录，此操作不可撤销。", "卸载"))
        {
            return;
        }

        try
        {
            var runtime = App.Runtime;
            // 先停止插件：程序集仍被进程占用时目录删不掉。并且必须在删除成功后才
            // Forget / 移出列表——目录还在盘上时 Forget 会抹掉禁用状态、把插件从列表移除，
            // 下次启动发现阶段又会把它当作正常安装重新启用（旧实现就是这样“卸载失败即复活”）。
            var entry = runtime?.Entries.FirstOrDefault(item =>
                string.Equals(item.Package.Manifest.Id, package.Id, StringComparison.OrdinalIgnoreCase));
            var pluginEntry = entry is not null && entry.Package.Manifest.Type == PackageType.Plugin;
            if (pluginEntry)
            {
                await runtime!.SetEnabledAsync(package.Id, false);
            }
            else if (runtime is not null && entry is not null)
            {
                await runtime.RemoveAsync(package.Id);
                entry = null;
            }

            var directory = PluginState.PackageDirectory(package.Id);
            var deleted = true;
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (IOException)
            {
                deleted = false;
            }
            catch (UnauthorizedAccessException)
            {
                deleted = false;
            }

            if (!deleted)
            {
                // 目录仍在盘上：保留禁用状态（持久化），不 Forget、不移出列表。
                // 这样下次启动不会把残留包重新启用，用户也能看到失败并重试卸载。
                PluginState.SetEnabled(package.Id, false);
                UpdateSummary();
                ApplyFilter();
                ShowStatus(package.Name + " 卸载未完成：插件文件仍被占用，已保持禁用；请关闭占用程序后重试。", isError: true);
                return;
            }

            if (runtime is not null && entry is not null)
            {
                await runtime.RemoveAsync(package.Id);
            }

            PluginState.Forget(package.Id);
            packageIds.RemoveAll(id => string.Equals(id, package.Id, StringComparison.OrdinalIgnoreCase));
            all = all.Where(item => !string.Equals(item.Id, package.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
            ApplyFilter();
            UpdateSummary();
            ShowStatus(package.Name + " 已卸载，插件文件已删除。", isError: false);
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
            var result = await Task.Run(() => ImportCore(path), lifetime.Token);
            if (result is null)
            {
                ShowStatus("导入失败：压缩包里没有可识别的 package.json。", isError: true);
                return;
            }

            if (!packageIds.Contains(result, StringComparer.OrdinalIgnoreCase))
            {
                packageIds.Add(result);
            }

            await RefreshAsync();
            // 运行时只在启动时注册插件包，新导入的包要重启后才会出现在导航里。
            ShowStatus("已导入 " + result + "。重启 ExusiAI 后该插件才会被加载。", isError: false);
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

    private static string? ImportCore(string archivePath)
    {
        var temp = Path.Combine(new AppPaths().TempDirectory, "import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            System.IO.Compression.ZipFile.ExtractToDirectory(archivePath, temp);
            // 只认层级最浅的 package.json：压缩包里可能夹带示例或 node_modules。
            var manifest = Directory.GetFiles(temp, "package.json", SearchOption.AllDirectories)
                .OrderBy(item => item.Count(character => character == Path.DirectorySeparatorChar))
                .FirstOrDefault();
            if (manifest is null)
            {
                return null;
            }

            var node = JsonNode.Parse(File.ReadAllText(manifest)) as JsonObject;
            var id = node?["id"]?.GetValue<string>();
            // 这里不能只判空：清单里写 "../settings" 会让 PackageDirectory 解析到
            // packages 目录之外，随后的递归删除会直接抹掉应用设置。
            if (id is null || !ManifestValidator.IsValidPackageId(id))
            {
                return null;
            }

            var source = Path.GetDirectoryName(manifest)!;
            var target = PluginState.PackageDirectory(id);
            var staging = target + ".staging-" + Guid.NewGuid().ToString("N")[..6];
            CopyDirectory(source, staging);
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            Directory.Move(staging, target);
            return id;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            try
            {
                Directory.Delete(temp, recursive: true);
            }
            catch (Exception)
            {
            }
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

            var source = PluginState.PackageDirectory(package.Id);
            if (!Directory.Exists(source))
            {
                ShowStatus("导出失败：插件目录不存在。", isError: true);
                return;
            }

            await Task.Run(() =>
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                System.IO.Compression.ZipFile.CreateFromDirectory(source, path);
            }, lifetime.Token);
            ShowStatus("已导出 " + Path.GetFileName(path) + "。", isError: false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowStatus("导出失败：" + exception.Message, isError: true);
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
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
