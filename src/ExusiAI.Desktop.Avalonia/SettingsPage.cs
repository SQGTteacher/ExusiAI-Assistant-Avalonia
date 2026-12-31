using System;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Runtime;
using ExusiAI.Infrastructure;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// 应用设置：单列分区布局，每项都是“标题 + 说明 + 控件”三段式，
/// 行在窄宽度下自动改为上下排列，反馈留在页面内。
/// </summary>
internal sealed class SettingsPage : UserControl, IPageActivated
{
    private const double StackedRowBreakpoint = 600;
    private readonly AppSettings settings;
    private readonly StackPanel sections = new() { Spacing = 24 };
    private readonly TextBlock pageStatus = new() { IsVisible = false };
    private readonly TextBlock runtimeSummary = new TextBlock
    {
        VerticalAlignment = VerticalAlignment.Center,
    }.WithClass("secondary");
    private readonly WrapPanel runtimeRow = new()
    {
        Orientation = Orientation.Horizontal,
        ItemSpacing = 8,
        LineSpacing = 6,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private TextBlock? backdropStatus;
    private EventHandler? entriesChanged;

    public SettingsPage(AppSettings settings)
    {
        this.settings = settings;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        pageStatus.IsVisible = false;
        pageStatus.Margin = new Thickness(28, 0, 28, 8);
        pageStatus.WithClass("secondary");

        var scroller = Body();
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        root.Children.Add(Header());
        Grid.SetRow(pageStatus, 1);
        root.Children.Add(pageStatus);
        Grid.SetRow(scroller, 2);
        root.Children.Add(scroller);
        Content = root;
    }

    private Control Header()
    {
        var header = new StackPanel
        {
            Margin = new Thickness(28, 24, 28, 16),
            Spacing = 2,
            Children =
            {
                Ui.Label("应用设置", "pageTitle"),
                Ui.Label("这些设置只影响 ExusiAI 外壳。ClassIsland 的设置在左侧「ClassIsland」页。", "secondary"),
            },
        };
        return header;
    }

    private Control Body()
    {
        sections.Children.Add(GeneralSection());
        sections.Children.Add(StartupAndWindowSection());
        sections.Children.Add(AppearanceSection());
        sections.Children.Add(NotificationSection());
        sections.Children.Add(AboutSection());

        return new ScrollViewer
        {
            Name = "SettingsScroller",
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Margin = new Thickness(28, 0, 28, 24),
                Spacing = 24,
                Children = { sections },
            },
        };
    }

    /// <summary>切回设置页时重新读取实际生效的背板材质和插件运行状态。</summary>
    public void OnActivated()
    {
        UpdateBackdropStatus();
        RefreshRuntimeStatus();
    }

    protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // 进入页面就把“当前系统不支持该背板”这件事显示出来，
        // 而不是让用户选完发现外观没变、页面却一声不吭。
        UpdateBackdropStatus();
        RefreshRuntimeStatus();
        if (entriesChanged is null && App.Runtime is { } runtime)
        {
            entriesChanged = (_, _) => Dispatcher.UIThread.Post(RefreshRuntimeStatus);
            runtime.EntriesChanged += entriesChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (entriesChanged is not null && App.Runtime is { } runtime)
        {
            runtime.EntriesChanged -= entriesChanged;
        }

        entriesChanged = null;
    }

    private StackPanel GeneralSection()
    {
        return Section("通用",
            SettingRow("界面语言", "当前版本只内置简体中文，暂不提供切换。",
                new TextBlock { Text = "简体中文", VerticalAlignment = VerticalAlignment.Center }.WithClass("secondary")));
    }

    private StackPanel StartupAndWindowSection()
    {
        var restore = new ToggleSwitch
        {
            IsChecked = settings.RestoreGeometry,
            OnContent = "开启",
            OffContent = "关闭",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(restore, "启动时恢复上次窗口尺寸");
        restore.IsCheckedChanged += (_, _) =>
        {
            settings.RestoreGeometry = restore.IsChecked == true;
            AppSettingsStore.SaveDebounced(settings);
            ShowPageStatus(restore.IsChecked == true ? "下次启动会恢复当前窗口尺寸。" : "下次启动使用默认窗口尺寸。");
        };

        var deskTop = global::ClassIsland.Platforms.Abstraction.PlatformServices.DesktopService;
        var autoStartStatus = new TextBlock { Margin = new Thickness(0, 4, 0, 0), IsVisible = false }.WithClass("secondary");
        var autoStart = new ToggleSwitch
        {
            IsChecked = deskTop?.IsAutoStartEnabled == true,
            IsEnabled = deskTop is not null,
            OnContent = "开启",
            OffContent = "关闭",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(autoStart, "开机自启动");
        autoStart.IsCheckedChanged += (_, _) =>
        {
            if (deskTop is null)
            {
                autoStartStatus.Text = "当前平台不支持管理启动项。";
                autoStartStatus.IsVisible = true;
                return;
            }

            try
            {
                var wanted = autoStart.IsChecked == true;
                deskTop.IsAutoStartEnabled = wanted;
                // 用真实的最终状态回读，避免界面显示成功而实际没写进去。
                var actual = deskTop.IsAutoStartEnabled;
                autoStartStatus.Text = actual == wanted
                    ? (wanted ? "已添加到当前用户的启动文件夹。" : "已从启动文件夹移除。")
                    : "启动项显示已设置，但回读状态不一致，请检查启动文件夹权限。";
                autoStartStatus.IsVisible = true;
            }
            catch (Exception exception)
            {
                autoStartStatus.Text = "设置启动项失败：" + exception.Message;
                autoStartStatus.IsVisible = true;
            }
        };

        var highPriority = new ToggleSwitch
        {
            IsChecked = settings.HighPriorityStartup,
            OnContent = "开启",
            OffContent = "关闭",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(highPriority, "以高优先级启动");
        highPriority.IsCheckedChanged += (_, _) =>
        {
            settings.HighPriorityStartup = highPriority.IsChecked == true;
            AppSettingsStore.SaveDebounced(settings);
        };

        var topmost = new ToggleSwitch
        {
            IsChecked = settings.Topmost,
            OnContent = "开启",
            OffContent = "关闭",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(topmost, "窗口置顶");
        topmost.IsCheckedChanged += (_, _) =>
        {
            (TopLevel.GetTopLevel(this) as MainWindow)?.ApplyTopmost(topmost.IsChecked == true);
        };

        var tray = new ToggleSwitch
        {
            IsChecked = settings.MinimizeToTrayOnClose,
            OnContent = "开启",
            OffContent = "关闭",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(tray, "关闭窗口时最小化到托盘");
        tray.IsCheckedChanged += (_, _) =>
        {
            settings.MinimizeToTrayOnClose = tray.IsChecked == true;
            AppSettingsStore.SaveDebounced(settings);
        };

        return Section("启动与窗口",
            SettingRow("启动时恢复上次窗口尺寸",
                "关闭后每次都用默认窗口大小启动。修改需重启 ExusiAI 后生效。", restore),
            SettingRow("开机自启动",
                "与 ClassIsland 的「随 ExusiAI 启动」写同一个启动项，两处状态天然一致。", autoStart, autoStartStatus),
            SettingRow("以高优先级启动",
                "提高进程优先级，可能影响其它程序的调度公平性。修改需重启后生效。", highPriority),
            SettingRow("窗口置顶", "让主窗口始终显示在其它窗口之上。", topmost),
            SettingRow("关闭窗口时最小化到托盘", "关闭后应用继续在托盘运行，插件服务不受影响。", tray));
    }

    private StackPanel AppearanceSection()
    {
        // 主题切换是运行时的：ThemeService 会替换 Application.Resources 里的颜色令牌，
        // 已绑定的控件自动重绘，不需要重建窗口或页面。
        var theme = new ComboBox
        {
            ItemsSource = new[] { "深色", "浅色", "跟随系统" },
            SelectedIndex = ThemeService.Parse(settings.Theme) switch
            {
                HostTheme.Light => 1,
                HostTheme.System => 2,
                _ => 0,
            },
            Width = 200,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(theme, "外观主题");
        theme.SelectionChanged += (_, _) =>
        {
            var selected = theme.SelectedIndex switch
            {
                1 => HostTheme.Light,
                2 => HostTheme.System,
                _ => HostTheme.Dark,
            };
            ThemeService.Apply(selected);
            settings.Theme = ThemeService.ToSetting(selected);
            AppSettingsStore.SaveDebounced(settings);
        };

        var backdrop = new ComboBox
        {
            ItemsSource = new[] { "Mica（云母）", "模糊（Blur）", "纯色" },
            SelectedIndex = settings.Backdrop switch { "blur" => 1, "solid" => 2, _ => 0 },
            Width = 200,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(backdrop, "窗口背板");
        backdropStatus = new TextBlock { Margin = new Thickness(0, 4, 0, 0) }.WithClass("secondary");
        backdrop.SelectionChanged += (_, _) =>
        {
            (TopLevel.GetTopLevel(this) as MainWindow)?.ApplyBackdrop(backdrop.SelectedIndex);
            // ActualTransparencyLevel 可能要到下一次布局后才反映新的提示，延后回读。
            Dispatcher.UIThread.Post(UpdateBackdropStatus, DispatcherPriority.Background);
        };

        var accentSwatch = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
        }.Themed(Border.BackgroundProperty, "ExusiAccentBrush");

        var accentRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        accentRow.Children.Add(accentSwatch);
        accentRow.Children.Add(new TextBlock { Text = "跟随设计令牌，暂无界面自定义", VerticalAlignment = VerticalAlignment.Center }.WithClass("secondary"));

        return Section("外观",
            SettingRow("窗口背板",
                "Mica 背板依赖 Windows 合成；不支持时会自动回退为纯色。", backdrop, backdropStatus),
            SettingRow("外观主题",
                "深色 / 浅色 / 跟随系统。切换立即生效，内嵌的 ClassIsland 页面会一起跟随。", theme),
            SettingRow("强调色", "颜色由主题令牌统一管理，未提供界面自定义。", accentRow));
    }

    private void UpdateBackdropStatus()
    {
        if (backdropStatus is null)
        {
            return;
        }

        var window = TopLevel.GetTopLevel(this);
        var requested = settings.Backdrop switch { "blur" => 1, "solid" => 2, _ => 0 };
        if (window is null)
        {
            backdropStatus.Text = string.Empty;
            return;
        }

        var actual = window.ActualTransparencyLevel;
        // WindowTransparencyLevel 是结构体，不能用 is-pattern 匹配常量。
        var supportsEffect = actual == WindowTransparencyLevel.AcrylicBlur
            || actual == WindowTransparencyLevel.Blur
            || actual == WindowTransparencyLevel.Mica;

        if (requested != 2 && !supportsEffect)
        {
            backdropStatus.Text = "当前系统未启用窗口合成，已按纯色显示（该选择会被记住，但外观不变）。";
            return;
        }

        backdropStatus.Text = requested switch
        {
            0 => "已请求 Mica 材质，实际生效：" + actual + "。",
            1 => "已请求模糊材质，实际生效：" + actual + "。",
            _ => "使用不透明纯色背景。",
        };
    }

    private StackPanel NotificationSection()
    {
        var notificationStatus = new TextBlock { IsVisible = false, Margin = new Thickness(0, 4, 0, 0) }.WithClass("secondary");
        var test = new Button { Content = "发送测试通知", VerticalAlignment = VerticalAlignment.Center }.WithClass("accent");
        AutomationProperties.SetName(test, "发送测试通知");
        test.Click += async (_, _) =>
        {
            test.IsEnabled = false;
            notificationStatus.Classes.Remove("danger");
            notificationStatus.Text = "正在发送测试通知…";
            notificationStatus.IsVisible = true;
            try
            {
                var shown = await Notifier.Notify("ExusiAI 测试通知",
                    "这是应用内浮层通知，会显示在屏幕右下角并在 6 秒后自动消失。");
                notificationStatus.Text = shown
                    ? "测试通知已显示在屏幕右下角。"
                    : "发送测试通知失败，详情见运行日志。";
                if (!shown)
                {
                    notificationStatus.Classes.Add("danger");
                }
            }
            catch (Exception exception)
            {
                App.Logger?.LogWarning(exception, "Failed to run the notification test from settings.");
                notificationStatus.Text = "发送测试通知失败，详情见运行日志。";
                notificationStatus.Classes.Add("danger");
            }
            finally
            {
                test.IsEnabled = true;
            }
        };

        return Section("通知",
            SettingRow("发送测试通知",
                "通知由 ExusiAI 自绘窗口弹出，不走系统通知中心，因此不会进入系统通知历史；显示时不抢键盘焦点。", test, notificationStatus),
            SettingRow("多条通知", "同时出现多条时会在右下角向上堆叠，不会互相遮挡。", new TextBlock { Text = "自动", VerticalAlignment = VerticalAlignment.Center }.WithClass("secondary")));
    }

    private StackPanel AboutSection()
    {
        RefreshRuntimeStatus();
        var settingsPath = AppSettingsStore.LoadedFrom
            ?? System.IO.Path.Combine(AppSettingsStore.Directories[0], "settings.json");
        var logsDirectory = new AppPaths().LogsDirectory;

        var openSettings = new Button { Content = "打开设置目录" };
        openSettings.Click += async (_, _) => await ShellHelper.OpenWithFallbackAsync(openSettings, FolderOf(settingsPath), pageStatus);

        var openLogs = new Button { Content = "打开日志目录" };
        openLogs.Click += async (_, _) => await ShellHelper.OpenWithFallbackAsync(openLogs, logsDirectory, pageStatus);

        var openLogsPage = new Button { Content = "查看运行日志" };
        openLogsPage.Click += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is MainWindow window)
            {
                window.NavigateTo("logs");
            }
            else
            {
                ShowPageStatus("主窗口尚未就绪，暂时无法跳转。", isError: true);
            }
        };

        var copySettings = new Button { Content = "复制设置路径" };
        copySettings.Click += async (_, _) => await CopyPathAsync(copySettings, "设置路径", settingsPath);

        var copyLogs = new Button { Content = "复制日志路径" };
        copyLogs.Click += async (_, _) => await CopyPathAsync(copyLogs, "日志路径", logsDirectory);

        var actions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 8,
        };
        actions.Children.Add(openSettings);
        actions.Children.Add(openLogs);
        actions.Children.Add(openLogsPage);
        actions.Children.Add(copySettings);
        actions.Children.Add(copyLogs);

        var settingsDescription = AppSettingsStore.IsUsingFallback
            ? settingsPath + "\n主目录当前不可写，正在使用临时回退副本；恢复写入后保存会迁移回主目录。"
            : settingsPath;
        return Section("关于",
            SettingRow("版本", "构建来源：" + Assembly.GetEntryAssembly()?.GetName().Name,
                new TextBlock { Text = VersionText(), VerticalAlignment = VerticalAlignment.Center }.WithClass("body")),
            SettingRow("插件运行时", "宿主加载的插件包与实际运行状态。", runtimeRow),
            SettingRow("设置文件", settingsDescription, actions));
    }

    private void RefreshRuntimeStatus()
    {
        var runtime = App.Runtime;
        var entries = runtime?.Entries ?? ImmutableArray<ExtensionRuntimeEntry>.Empty;
        var running = entries.Count(entry => entry.State == PackageState.Running);
        runtimeSummary.Text = runtime is null
            ? "插件运行时尚未就绪"
            : entries.Count == 0
                ? "运行时已就绪，未发现插件"
                : "已加载 " + entries.Count + " 个，运行中 " + running + " 个";

        runtimeRow.Children.Clear();
        runtimeRow.Children.Add(runtimeSummary);
        if (runtime is null)
        {
            runtimeRow.Children.Add(Ui.Pill("未就绪", "ExusiTextSecondaryBrush"));
        }
        else if (entries.Count == 0)
        {
            runtimeRow.Children.Add(Ui.Pill("就绪", "ExusiSuccessBrush"));
        }
        else
        {
            var anyFailed = entries.Any(entry => entry.State == PackageState.Failed);
            runtimeRow.Children.Add(Ui.Pill(anyFailed ? "有异常" : "正常", anyFailed ? "ExusiDangerBrush" : "ExusiSuccessBrush"));
        }
    }

    private async Task CopyPathAsync(Control owner, string label, string path)
    {
        var copied = await ShellHelper.TryCopyAsync(owner, path);
        ShowPageStatus(copied ? "已复制" + label + "：" + path : "复制" + label + "失败：剪贴板不可用。", !copied);
    }

    private static string VersionText()
    {
        try
        {
            var assembly = typeof(SettingsPage).Assembly;
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                var plus = informational.IndexOf('+');
                return plus > 0 ? informational[..plus] : informational;
            }

            return assembly.GetName().Version?.ToString() ?? "未知版本";
        }
        catch (Exception)
        {
            return "未知版本";
        }
    }

    private static string FolderOf(string path)
    {
        try
        {
            return System.IO.Path.GetDirectoryName(path) ?? path;
        }
        catch (Exception)
        {
            return path;
        }
    }

    private void ShowPageStatus(string message, bool isError = false)
    {
        pageStatus.Text = message;
        pageStatus.Classes.Remove("secondary");
        pageStatus.Classes.Remove("danger");
        pageStatus.Classes.Add(isError ? "danger" : "secondary");
        pageStatus.IsVisible = true;
    }

    private static StackPanel Section(string title, params Control[] rows)
    {
        var section = new StackPanel { Spacing = 8 };
        section.Children.Add(Ui.Label(title, "sectionTitle"));
        foreach (var row in rows)
        {
            section.Children.Add(row);
        }

        return section;
    }

    /// <summary>一行设置：左侧标题与说明，右侧控件；控件区较窄时改为上下排列。</summary>
    private static Border SettingRow(string title, string description, Control control, Control? extra = null)
    {
        var text = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                Ui.Label(title, "cardTitle"),
                Ui.Label(description, "secondary"),
            },
        };

        var actions = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        control.VerticalAlignment = VerticalAlignment.Center;
        actions.Children.Add(control);
        if (extra is not null)
        {
            extra.VerticalAlignment = VerticalAlignment.Center;
            actions.Children.Add(extra);
        }

        return Ui.Card(new ResponsiveSettingRow(text, control, actions));
    }

    private sealed class ResponsiveSettingRow : Grid
    {
        private readonly Control primary;
        private readonly StackPanel actions;
        private bool stacked;

        public ResponsiveSettingRow(Control text, Control primary, StackPanel actions)
        {
            this.primary = primary;
            this.actions = actions;
            Children.Add(text);
            Children.Add(actions);
            ApplyLayout();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var shouldStack = double.IsFinite(availableSize.Width) && availableSize.Width < StackedRowBreakpoint;
            if (shouldStack != stacked)
            {
                stacked = shouldStack;
                ApplyLayout();
            }

            return base.MeasureOverride(availableSize);
        }

        private void ApplyLayout()
        {
            ColumnDefinitions = new ColumnDefinitions(stacked ? "*" : "*,Auto");
            RowDefinitions = new RowDefinitions(stacked ? "Auto,Auto" : "Auto");
            ColumnSpacing = stacked ? 0 : 16;
            RowSpacing = stacked ? 12 : 0;
            Grid.SetColumn(actions, stacked ? 0 : 1);
            Grid.SetRow(actions, stacked ? 1 : 0);
            actions.HorizontalAlignment = stacked ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
            actions.MaxWidth = stacked ? double.PositiveInfinity : 360;
            primary.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        }
    }
}
