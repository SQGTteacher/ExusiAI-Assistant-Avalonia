using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.VisualTree;
using ClassIsland.Core.Controls;
using Microsoft.Extensions.Logging;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.Abstractions;
using FluentAvalonia.UI.Controls;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// ExusiAI 主窗口。外壳直接使用 ClassIsland 的窗口基类（AppWindow + Mica + 原版样式），
/// 导航使用与原版设置窗口同一套 FluentAvalonia NavigationView，从而整体风格与 ClassIsland 一致。
/// </summary>
public partial class MainWindow : MyWindow, IAvaloniaContributionHost
{
    bool IAvaloniaContributionHost.AddPluginPage(string packageId, AvaloniaPageContribution contribution) => AddPluginPage(packageId, contribution);
    bool IAvaloniaContributionHost.AddPluginTrayCommands(string packageId, IReadOnlyList<AvaloniaTrayCommand> commands) => AddPluginTrayCommands(packageId, commands);
    void IAvaloniaContributionHost.RemovePluginPages(string packageId) => RemovePluginPages(packageId);
    void IAvaloniaContributionHost.RemovePluginTrayCommands(string packageId) => RemovePluginTrayCommands(packageId);
    private readonly IReadOnlyList<string> packages;
    private readonly AppSettings settings;
    private readonly List<NavigationViewItem> items = new();
    private readonly Dictionary<string, NavigationViewItem> navItemsByTag = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PluginPageRegistration> pluginPages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<NativeMenuItem>> pluginTrayItems = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// 页面 LRU 上限。必须不小于内置页面数（6），否则在页面间轮转时每次切换都要重建控件树。
    /// 实测（100 次切页压测）：上限 3 时私有内存从 220 MB 抬到 356 MB；基线（完全无缓存）
    /// 是 218 MB 抬到 340 MB —— 说明 Avalonia 重建页面产生的渲染资源并不会及时回收，
    /// "淘汰后重建"只会持续抬高占用。缓存全部页面后重建次数降为 1 次，稳态占用更低。
    /// </summary>
    private const int MaxCachedPages = 10;
    /// <summary>低于此窗口宽度时导航收成 60 DIP 图标栏，给 760 DIP 最小窗口留下足够内容宽度。</summary>
    private const double CompactNavigationBreakpoint = 960;
    private static readonly bool NavDiagnostics =
        string.Equals(Environment.GetEnvironmentVariable("EXUSIAI_NAV_DIAG"), "1", StringComparison.Ordinal);

    /// <summary>内置页在导航中的位置；插件页通过贡献元数据插入同一张导航表。</summary>
    private static readonly NavigationEntry[] BuiltinNavigationEntries =
    [
        new("home", "首页", "Home", NavigationSections.Pinned, 0),
        new("classisland-settings", "ClassIsland", "Clock", NavigationSections.Teaching, 20),
        new("workspace", "插件管理", "AllApps", NavigationSections.Management, 0),
        new("gallery", "控件库", "Library", NavigationSections.Developer, 0),
        new("settings", "应用设置", "Settings", NavigationSections.System, 10),
        new("logs", "运行日志", "Document", NavigationSections.System, 20),
    ];

    private readonly Dictionary<string, Control> pageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> pageOrder = new();
    private Panel host = null!;
    private NavigationView nav = null!;
    private Grid? shellRoot;
    private string? currentTag;
    private bool? compactNavigation;
    private bool paneWasOpenBeforeCompact = true;
    private bool restartPreparationActive;
    private bool systemShutdownRequested;
    private long systemShutdownRequestSequence;
    private long activeSystemShutdownRequestId;
    private bool shutdownPreparationInProgress;
    private Task<bool>? shutdownPreparationTask;
    private static readonly TimeSpan ExtensionStopPreparationTimeout = TimeSpan.FromSeconds(5);

    public MainWindow() : this(Array.Empty<string>())
    {
    }

    public MainWindow(IReadOnlyList<string> packages)
    {
        this.packages = packages;
        settings = AppSettingsStore.Load();
        InitializeComponent();
        ApplyTitleBarColors();

        host = this.FindControl<Panel>("PageHost")!;
        nav = this.FindControl<NavigationView>("Nav")!;
        shellRoot = this.FindControl<Grid>("ShellRoot");
        nav.PropertyChanged += OnNavigationPropertyChanged;

        // 恢复历史尺寸时必须按当前屏幕工作区钳制：换到更小的屏幕、或缩放比变化后，
        // 旧尺寸会把窗口撑得几乎占满屏幕（实测 200% 缩放下 921 DIP 的高度占到工作区 93%，
        // 视觉上就是"上下顶满"。高 DPI 教学机上尤其明显）。
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        var scaling = screen?.Scaling is > 0 and var screenScaling ? screenScaling : 1.0;
        var workArea = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
        var maxWidth = workArea.Width / scaling * 0.90;
        var maxHeight = workArea.Height / scaling * 0.80;

        // 旧版本保存的尺寸可能偏小；低于阈值时按屏幕重新计算，保证内容不被挤扁。
        if (settings.RestoreGeometry && settings.Width >= 900 && settings.Height >= 600)
        {
            // 小屏幕或高缩放时 maxWidth/maxHeight 可能低于窗口下限（1366×768 在 100% 缩放下
            // maxHeight 只有 582.4）。Math.Clamp 在 max < min 时会抛 ArgumentException，
            // 主窗口构造直接中断、应用起不来。先把下界归一化到不超过上界。
            var minWidth = Math.Min(900, maxWidth);
            var minHeight = Math.Min(600, maxHeight);
            Width = Math.Clamp(settings.Width, minWidth, maxWidth);
            Height = Math.Clamp(settings.Height, minHeight, maxHeight);
        }

        // 默认窗口模式启动，不再强制最大化占满屏幕；
        // 用户手动调整过的尺寸会通过 RestoreGeometry 恢复（同样受上面的工作区上限约束）。
        WindowState = WindowState.Normal;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (Width < 900)
        {
            Width = 1080;
        }

        if (Height < 600)
        {
            Height = 720;
        }

        Width = Math.Min(Width, maxWidth);
        Height = Math.Min(Height, maxHeight);

        SizeChanged += (_, e) => UpdateNavigationLayout(e.NewSize.Width);
        UpdateNavigationLayout(Width);

        nav.ItemInvoked += (_, e) =>
        {
            if (e.InvokedItemContainer is NavigationViewItem { Tag: string tag })
            {
                ShowPage(tag);
            }
        };

        KeyDown += (_, e) =>
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            {
                return;
            }

            // Ctrl+数字 在输入框里是「跳转到第 N 个输入位置」等原生行为，
            // 窗口级快捷键必须让路，否则老师打字时会被导航打断。
            if (IsTextInput(e.Source))
            {
                return;
            }

            var index = e.Key - Key.D1;
            if (index >= 0 && index < items.Count)
            {
                var item = items[index];
                nav.SelectedItem = item;
                if (item.Tag is string tag)
                {
                    ShowPage(tag);
                }

                e.Handled = true;
            }
        };

        ApplyBackdrop(settings.Backdrop switch { "blur" => 1, "solid" => 2, _ => 0 }, persist: false);
        Topmost = settings.Topmost;






        StartupTrace.Mark("window-ctor");
        Opened += (_, _) => StartupTrace.Mark("window-opened");

        Closing += (_, e) =>
        {
            if (restartPreparationActive)
            {
                e.Cancel = true;
                return;
            }

            // 关闭到托盘：只保存状态并隐藏。教学服务、插件、信息岛都必须继续运行，
            // 所以这里不能走停机协议，也不能取消窗口对象本身。
            if (ShutdownPhase == HostShutdownPhase.Running && settings.MinimizeToTrayOnClose)
            {
                SaveGeometry();
                e.Cancel = true;
                Hide();
                return;
            }

            // 真正退出：先取消这次同步关闭，等待宿主设置与所有插件安全落盘；失败则恢复窗口继续使用。
            // 系统注销不在这里做长时间等待，使用已有的写穿草稿与短退出路径。
            if (ShutdownPhase == HostShutdownPhase.Stopped) return;
            e.Cancel = true;
            if (systemShutdownRequested)
            {
                _ = BeginShutdown("window-closed");
            }
            else
            {
                _ = BeginShutdownWithPreparationAsync("window-closed", persist: true);
            }
        };

        RebuildNavigation();
        ShowPage("home");
    }

    public void NavigateTo(string key) => ShowPage(key);

    /// <summary>
    /// 仅跨越断点时切换导航模式，保留用户在正常宽度下手动开关导航的选择；
    /// 窗口重新变宽时恢复进入收窄前的开合状态。
    /// </summary>
    private void UpdateNavigationLayout(double width)
    {
        if (!double.IsFinite(width) || width <= 0)
        {
            return;
        }

        var compact = width < CompactNavigationBreakpoint;
        if (compactNavigation == compact)
        {
            return;
        }

        if (compact)
        {
            paneWasOpenBeforeCompact = nav.IsPaneOpen;
            compactNavigation = true;
            nav.PaneDisplayMode = NavigationViewPaneDisplayMode.LeftCompact;
            nav.Width = nav.CompactPaneLength;
            nav.IsPaneOpen = false;
        }
        else
        {
            compactNavigation = false;
            nav.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
            nav.Width = nav.OpenPaneLength;
            nav.IsPaneOpen = paneWasOpenBeforeCompact;
        }
    }

    /// <summary>
    /// 收窄模式下用户仍可点汉堡按钮查看完整文字。此时同步把控件宽度放到展开长度，
    /// 否则 NavigationView 的 CompactOverlay 仍被 60 DIP 的父约束夹住，文字会被裁掉。
    /// </summary>
    private void OnNavigationPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (compactNavigation == true && e.Property == NavigationView.IsPaneOpenProperty)
        {
            nav.Width = nav.IsPaneOpen ? nav.OpenPaneLength : nav.CompactPaneLength;
        }
    }

    private void ShowPage(string tag)
    {
        var startedAt = NavDiagnostics ? System.Diagnostics.Stopwatch.StartNew() : null;

        Control? page;
        try
        {
            page = AcquirePage(tag);
        }
        catch (Exception exception)
        {
            // 插件页工厂（pluginPage.Factory()）执行的是第三方代码。异常一旦冲出导航回调，
            // 嵌入模式下会走 ClassIsland 的 ProcessUnhandledException 并结束整个宿主进程，
            // 等于"一个没写好的插件页"即可让所有插件陪葬。
            App.Logger?.LogError(exception, "Failed to create page for tag {Tag}.", tag);
            return;
        }

        if (page is null)
        {
            // 导航 tag 写错时以前会静默回退到首页，看起来像按钮没反应；留日志便于定位。
            App.Logger?.LogWarning("Unknown navigation tag {Tag}; staying on the current page.", tag);
            return;
        }

        ShowInHost(page);
        currentTag = tag;
        (page as IPageActivated)?.OnActivated();
        TrimPageCache();

        SyncNavigationSelection();

        if (startedAt is not null)
        {
            App.Logger?.LogInformation("[nav] {Tag} {Milliseconds} ms", tag, Math.Round(startedAt.Elapsed.TotalMilliseconds, 1));
        }
    }

    /// <summary>
    /// 按内置页 + 当前插件注册重建整张导航表。插件启停只需要改 pluginPages 再调这里，
    /// 菜单项不会残留“已移除但仍可点”的旧控件。
    /// </summary>
    private void RebuildNavigation()
    {
        var entries = new List<NavigationEntry>(BuiltinNavigationEntries);
        foreach (var registration in pluginPages.Values)
        {
            var page = registration.Contribution;
            entries.Add(new NavigationEntry(
                page.Tag,
                page.Title,
                page.IconSymbol,
                page.Section ?? string.Empty,
                page.Order,
                Hidden: !string.IsNullOrWhiteSpace(page.ParentTag)));
        }

        nav.MenuItems.Clear();
        navItemsByTag.Clear();
        items.Clear();

        foreach (var node in NavigationPlanner.Build(entries))
        {
            switch (node.Kind)
            {
                case NavigationNodeKind.Separator:
                    nav.MenuItems.Add(new NavigationViewItemSeparator());
                    break;
                case NavigationNodeKind.Header:
                    nav.MenuItems.Add(new NavigationViewItemHeader { Content = node.Text });
                    break;
                case NavigationNodeKind.Item when node.Tag is { } tag:
                    var item = new NavigationViewItem { Content = node.Text, Tag = tag };
                    if (node.IconSymbol is not null && Enum.TryParse<Symbol>(node.IconSymbol, out var symbol))
                    {
                        item.IconSource = new SymbolIconSource { Symbol = symbol };
                    }

                    nav.MenuItems.Add(item);
                    items.Add(item);
                    navItemsByTag[tag] = item;
                    break;
            }
        }

        SyncNavigationSelection();
    }

    /// <summary>当前页对应的导航项被选中；隐藏子页（ParentTag）则高亮它的父页。</summary>
    private void SyncNavigationSelection()
    {
        NavigationViewItem? target = null;
        if (currentTag is not null)
        {
            navItemsByTag.TryGetValue(currentTag, out target);
            if (target is null
                && pluginPages.TryGetValue(currentTag, out var registration)
                && registration.Contribution.ParentTag is { Length: > 0 } parentTag)
            {
                navItemsByTag.TryGetValue(parentTag, out target);
            }
        }

        if (!ReferenceEquals(nav.SelectedItem, target))
        {
            nav.SelectedItem = target;
        }
    }

    private Control? AcquirePage(string tag)
    {
        if (pageCache.TryGetValue(tag, out var cached))
        {
            TouchPage(tag);
            return cached;
        }

        var page = CreatePage(tag);
        if (page is null)
        {
            return null;
        }

        pageCache[tag] = page;
        pageOrder.Add(tag);
        return page;
    }

    private Control? CreatePage(string tag)
    {
        if (pluginPages.TryGetValue(tag, out var pluginPage))
        {
            return pluginPage.Contribution.CreateView();
        }

        return tag switch
        {
            "home" => new HomePage(NavigateTo, packages),
            "workspace" => new WorkspacePage(packages),
            "gallery" => new GalleryPage(),
            "classisland-settings" => new ClassIslandSettingsPage(),
            "settings" => new SettingsPage(settings),
            "logs" => new LogsPage(),
            _ => null
        };
    }

    private void TouchPage(string tag)
    {
        pageOrder.Remove(tag);
        pageOrder.Add(tag);
    }

    /// <summary>超出上限时淘汰最久未用的页面；被淘汰的页面若能释放资源就释放。</summary>
    private void TrimPageCache()
    {
        // 一轮最多检查一遍页面数量，避免"全是可见页"时死循环。
        var budget = pageOrder.Count + 1;
        while (pageOrder.Count > MaxCachedPages && budget-- > 0)
        {
            var victim = pageOrder[0];
            pageOrder.RemoveAt(0);
            if (!pageCache.TryGetValue(victim, out var page))
            {
                continue;
            }

            // 正在显示的页面绝不淘汰，否则会把当前可见内容摘掉。
            // 但必须把它放回队列：旧实现先 Remove 再判可见，被跳过的可见页从此既不在
            // 缓存里、也不会被释放——它的 IDisposable、事件订阅和自建窗口会一直留着。
            if (page.IsVisible)
            {
                pageOrder.Add(victim);
                continue;
            }

            pageCache.Remove(victim);
            try { host.Children.Remove(page); }
            catch (Exception exception) { App.Logger?.LogError(exception, "Failed to detach an LRU cached page."); }
            try { (page as IDisposable)?.Dispose(); }
            catch (Exception exception) { App.Logger?.LogError(exception, "Disposing an LRU cached page failed; continuing with other victims."); }
        }
    }

    /// <summary>Ctrl+数字 在文本框里是原生编辑快捷键，窗口导航必须让路。</summary>
    private static bool IsTextInput(object? source) =>
        source is TextBox or NumericUpDown or AutoCompleteBox
        || (source is global::Avalonia.Visual visual
            && visual.FindAncestorOfType<TextBox>(includeSelf: true) is not null);

    /// <summary>
    /// 页面常驻宿主面板，切页只切 <see cref="Visual.IsVisible"/>。
    /// 不能再用 ContentControl.Content 替换：那会把被切走的页面整棵子树 detach，
    /// ClassIsland 的课程表控件在解绑时会重新求值模板绑定并访问服务容器，
    /// 切页频繁时必然踩到已释放的服务（实测 100 次切页必崩，见 startup-crash.log）。
    /// </summary>
    private void ShowInHost(Control page)
    {
        if (!host.Children.Contains(page))
        {
            host.Children.Add(page);
        }

        foreach (var child in host.Children.OfType<Control>())
        {
            var foreground = ReferenceEquals(child, page);
            if (child.IsVisible && !foreground)
            {
                // 隐藏的页面必须停止刷新（事件驱动的刷新在隐藏时没有任何意义，
                // 但会持续消耗 UI 线程并制造无谓的分配）。数据在 OnActivated 里补齐。
                (child as IPageDeactivated)?.OnDeactivated();
            }

            child.IsVisible = foreground;
        }
    }

    /// <summary>
    /// 登记 Avalonia 插件贡献的页面。带 ParentTag 的页（如“作业设置”）只登记路由、
    /// 不进一级导航；其余页按 Section/Order 插入分组。重复 tag（含内置页）直接忽略。
    /// </summary>
    internal bool AddPluginPage(string packageId, AvaloniaPageContribution contribution)
    {
        if (contribution is null || string.IsNullOrWhiteSpace(contribution.Tag)
            || pluginPages.ContainsKey(contribution.Tag)
            || BuiltinNavigationEntries.Any(entry => string.Equals(entry.Tag, contribution.Tag, StringComparison.OrdinalIgnoreCase)))
        {
            App.Logger?.LogWarning("Duplicate or invalid navigation tag {Tag}; the contribution from {Package} was ignored.", contribution?.Tag, packageId);
            return false;
        }

        pluginPages[contribution.Tag] = new PluginPageRegistration(packageId, contribution);
        RebuildNavigation();
        return true;
    }

    /// <summary>插件停止或卸载后摘掉它的所有页面；若正在看其中一页则回首页，避免内容区空白。</summary>
    internal void RemovePluginPages(string packageId)
    {
        var removedTags = new List<string>();
        foreach (var (tag, _) in pluginPages
                     .Where(pair => string.Equals(pair.Value.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
                     .ToArray())
        {
            pluginPages.Remove(tag);
            removedTags.Add(tag);
            pageOrder.Remove(tag);
            if (pageCache.Remove(tag, out var cached))
            {
                try { host.Children.Remove(cached); }
                catch (Exception exception) { App.Logger?.LogError(exception, "Failed to detach removed plugin page {Tag}.", tag); }
                try { (cached as IDisposable)?.Dispose(); }
                catch (Exception exception) { App.Logger?.LogError(exception, "Disposing removed plugin page {Tag} failed; continuing cleanup.", tag); }
            }
        }

        if (removedTags.Count == 0)
        {
            return;
        }

        var showingRemoved = currentTag is not null
            && removedTags.Contains(currentTag, StringComparer.OrdinalIgnoreCase);
        if (showingRemoved)
        {
            currentTag = null;
        }

        try { RebuildNavigation(); }
        catch (Exception exception) { App.Logger?.LogError(exception, "Rebuilding navigation after plugin page removal failed."); }

        // 停机阶段不能为回退新建页面；运行中即使缓存已空也要回首页，否则移除当前页后面板永久空白。
        if (showingRemoved && ShutdownPhase == HostShutdownPhase.Running)
        {
            try { ShowPage("home"); }
            catch (Exception exception) { App.Logger?.LogError(exception, "Falling back to the home page after plugin removal failed."); }
        }
    }

    /// <summary>
    /// 把插件贡献的托盘命令追加到托盘菜单。
    /// 返回 false 表示当前还没有可用的托盘菜单（插件项没挂上），调用方应留待下次重试。
    /// </summary>
    internal bool AddPluginTrayCommands(string packageId, IReadOnlyList<AvaloniaTrayCommand> commands)
    {
        if (commands.Count == 0 || pluginTrayItems.ContainsKey(packageId))
        {
            // 没有托盘项、或已经挂过：对调用方都是"已处理"，不应触发无意义的重试。
            return true;
        }

        if (ResolveTrayMenu() is not { } trayMenu)
        {
            return false;
        }

        var list = new List<NativeMenuItem>();
        try
        {
            foreach (var command in commands)
            {
                var item = new NativeMenuItem(command.Title);
                item.Click += async (_, _) =>
                {
                    try
                    {
                        await command.ExecuteAsync(CancellationToken.None);
                    }
                    catch (Exception)
                    {
                        // 插件命令失败不应影响托盘菜单本身。
                    }
                };

                // 插件项排在"退出"之前：退出类操作固定在菜单末尾更符合习惯。
                var insertAt = trayMenu.Items.Count;
                for (var index = 0; index < trayMenu.Items.Count; index++)
                {
                    if (trayMenu.Items[index] is NativeMenuItem { Header: "退出 ExusiAI" })
                    {
                        insertAt = index;
                        break;
                    }
                }

                trayMenu.Items.Insert(insertAt, item);
                list.Add(item);
            }
        }
        catch
        {
            foreach (var inserted in list)
            {
                try { trayMenu.Items.Remove(inserted); } catch (Exception) { }
            }
            throw;
        }

        pluginTrayItems[packageId] = list;
        return true;
    }

    /// <summary>插件停止后移除它的托盘命令。</summary>
    internal void RemovePluginTrayCommands(string packageId)
    {
        if (!pluginTrayItems.TryGetValue(packageId, out var list))
        {
            return;
        }

        // 先清登记表再摘菜单项：菜单项闭包捕获插件命令对象，留着它就会钉住插件程序集，
        // 使可回收 AssemblyLoadContext 永远卸载不掉，而且停用后仍能被点击。
        pluginTrayItems.Remove(packageId);
        if (ResolveTrayMenu() is not { } trayMenu)
        {
            return;
        }

        foreach (var item in list)
        {
            try { trayMenu.Items.Remove(item); }
            catch (Exception exception) { App.Logger?.LogError(exception, "Removing a plugin tray command failed; continuing cleanup."); }
        }
    }

    private void SaveGeometry()
    {
        _ = TrySaveGeometry(out _);
    }

    private bool TrySaveGeometry(out string? error)
    {
        error = null;
        try
        {
            if (WindowState == WindowState.Normal)
            {
                settings.Width = Width;
                settings.Height = Height;
                settings.X = Position.X;
                settings.Y = Position.Y;
            }
        }
        catch (Exception exception)
        {
            error = $"记录窗口位置失败：{exception.Message}";
            return false;
        }

        return AppSettingsStore.TrySave(settings, out error);
    }

    /// <summary>是否已进入停机流程（对外的兼容属性，等价于阶段不再是 Running）。</summary>
    public bool ShuttingDown => ShutdownPhase != HostShutdownPhase.Running;

    /// <summary>当前停机阶段。关闭窗口、托盘退出、系统关机三条路径共用。</summary>
    internal HostShutdownPhase ShutdownPhase { get; private set; }

    /// <summary>重启候选等待 armed 或旧实例严格保存期间冻结窗口输入和退出入口；取消后原样恢复。</summary>
    internal void BeginRestartPreparation()
    {
        restartPreparationActive = true;
        IsEnabled = false;
    }

    internal void EndRestartPreparation(bool reenableWindow)
    {
        restartPreparationActive = false;
        if (reenableWindow)
            IsEnabled = true;
    }

    internal void CancelRestartPreparation() => EndRestartPreparation(reenableWindow: true);

    /// <summary>把窗口几何、宿主设置和防抖中的设置全部可靠写盘；不改变任何停机状态。</summary>
    internal bool TryPersistForShutdown(out string? error)
    {
        if (!TrySaveGeometry(out error))
        {
            return false;
        }

        try
        {
            return AppSettingsStore.TryFlush(out error);
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    /// <summary>
    /// 停机协议第一步：保存窗口几何、落盘配置、把页面从视觉树摘下。
    /// 幂等，且必须在 ClassIsland 会话停机之前执行——否则窗口销毁阶段解绑上游控件时，
    /// 课程表模板会向已释放的服务容器取 IExactTimeService 并抛出异常。
    /// 返回 false 只表示保存失败且状态仍为 Running，窗口和页面完整、可重试；一旦已切到
    /// Stopping 并开始摘页，即使个别清理报错也返回 true（错误仍写入 error），调用方必须
    /// 继续退出而不能把已半停机的窗口留在前台。系统关机路径只走这一步。
    /// </summary>
    internal bool TryPrepareForShutdown(string reason, out string? error, bool persist = true)
    {
        error = null;
        if (ShutdownPhase == HostShutdownPhase.Stopping)
        {
            return true;
        }

        if (ShutdownPhase != HostShutdownPhase.Running)
        {
            return false;
        }

        // 必须先确认保存成功再改阶段、摘页面：失败时窗口和页面都仍完整，可以继续使用。
        if (persist && !TryPersistForShutdown(out error))
        {
            App.Logger?.LogWarning("Shutdown preparation failed: {Error}", error);
            return false;
        }

        ShutdownPhase = HostShutdownPhase.Stopping;
        App.Logger?.LogInformation("Host shutdown requested ({Reason}).", reason);
        if (!DetachAllPages(out error))
        {
            App.Logger?.LogError("Shutdown page detach failed: {Error}", error);
        }
        return true;
    }

    /// <summary>
    /// 把缓存页面全部从视觉树摘下并释放。
    /// 必须在 ClassIsland 会话停机**之前**调用：上游课程表控件在逻辑树解绑时
    /// 会重新求值模板绑定并从服务容器取 <c>IExactTimeService</c>，而服务已经随
    /// 会话释放，取到 null 会抛 ArgumentException，从 WndProc 一路冒到顶层把进程终结
    /// （startup-crash.log 里 "Service ... IExactTimeService is null!" 那条）。
    /// </summary>
    internal bool DetachAllPages(out string? error)
    {
        error = null;
        try
        {
            host.Children.Clear();
        }
        catch (Exception exception)
        {
            error = $"从视觉树摘下页面失败：{exception.Message}";
            App.Logger?.LogError(exception, "Failed to detach cached pages during shutdown.");
        }

        foreach (var page in pageCache.Values.ToArray())
        {
            // 逐页隔离：某一页 Dispose 抛异常不能跳过后面的 Clear，
            // 否则缓存里会留下已释放页面，停机阶段再导航就会取回死对象。
            try
            {
                (page as IDisposable)?.Dispose();
            }
            catch (Exception exception)
            {
                error ??= $"释放缓存页面失败：{exception.Message}";
                App.Logger?.LogError(exception, "Failed to dispose a cached page during shutdown.");
            }
        }

        pageCache.Clear();
        pageOrder.Clear();
        return error is null;
    }

    public bool RequestExit()
    {
        if (systemShutdownRequested || ShutdownPhase == HostShutdownPhase.Stopped || restartPreparationActive)
        {
            return BeginShutdown("tray-exit");
        }
        _ = BeginShutdownWithPreparationAsync("tray-exit", persist: true);
        return true;
    }

    /// <summary>已编号的注销标记原语，保留供可靠提交信号接入时使用；当前未提交平台查询不调用，只有所有权回归直接执行。</summary>
    public long MarkSystemShutdownRequested()
    {
        var requestId = ++systemShutdownRequestSequence;
        activeSystemShutdownRequestId = requestId;
        systemShutdownRequested = true;
        return requestId;
    }

    /// <summary>系统注销被取消（或查询未继续进入 Exit）后恢复普通退出路径；已开始 Stopping 时返回 false 以保持不可逆提交。</summary>
    internal bool ClearSystemShutdownRequestedIfStillRunning(long requestId)
    {
        if (requestId <= 0 || activeSystemShutdownRequestId != requestId)
            return false;
        if (ShutdownPhase != HostShutdownPhase.Running)
            return false;
        activeSystemShutdownRequestId = 0;
        systemShutdownRequested = false;
        return true;
    }

    /// <summary>
    /// 正常退出/关闭到托盘之外的可撤销阶段：先保存宿主设置，再等待所有插件的可选停机屏障。
    /// 任一插件失败或超时会解冻并恢复窗口，候选/退出流程不得进入 Stopping 或摘页。
    /// </summary>
    internal async Task<bool> BeginShutdownWithPreparationAsync(string reason, bool persist)
    {
        if (restartPreparationActive || shutdownPreparationInProgress)
            return false;
        if (ShutdownPhase == HostShutdownPhase.Stopped) return true;
        if (shutdownPreparationTask is { } existing) return await existing.ConfigureAwait(true);

        var task = PrepareShutdownWithPluginsAsync(reason, persist);
        shutdownPreparationTask = task;
        try { return await task.ConfigureAwait(true); }
        finally
        {
            if (ShutdownPhase != HostShutdownPhase.Stopped) shutdownPreparationTask = null;
        }
    }

    private async Task<bool> PrepareShutdownWithPluginsAsync(string reason, bool persist)
    {
        if (ShutdownPhase != HostShutdownPhase.Running) return ShutdownPhase == HostShutdownPhase.Stopped;
        shutdownPreparationInProgress = true;
        IsEnabled = false;
        var runtime = App.Runtime;
        var runtimePrepared = false;
        ExusiAI.Extension.Abstractions.IExtensionStopPreparationLease? preparedLease = null;
        string? failure = null;
        try
        {
            if (persist && !TryPersistForShutdown(out failure))
            {
                ShowHostError("无法退出 ExusiAI", "当前设置未能写入磁盘，应用未退出。请检查数据目录的写入权限或磁盘空间后重试。\n\n" + failure);
                return false;
            }

            if (persist && runtime is not null)
            {
                var preparation = await App.AwaitRuntimePreparationForStopAsync(
                    token => runtime.PrepareForStopAsync(ExtensionStopReason.Exit, token),
                    ExtensionStopPreparationTimeout, "插件保存等待已取消，应用保持运行。", App.Logger).ConfigureAwait(true);
                if (!preparation.IsDurable)
                {
                    // 运行时在失败/超时分支只撤销本轮已登记参与者，不再用无编号的全局撤销伤害后续准备。
                    ShowHostError("暂时无法退出 ExusiAI", string.IsNullOrWhiteSpace(preparation.Message)
                        ? "插件尚未完成安全保存，应用保持运行，可稍后重试。"
                        : preparation.Message);
                    return false;
                }
                runtimePrepared = true;
                preparedLease = preparation.Lease;
            }

            if (restartPreparationActive || ShutdownPhase != HostShutdownPhase.Running)
            {
                if (runtimePrepared && runtime is not null)
                {
                    try { if (preparedLease is not null) await preparedLease.CancelAsync().ConfigureAwait(true); } catch (Exception ex) { App.Logger?.LogWarning(ex, "Failed to unfreeze plugins after concurrent restart took over shutdown."); }
                }
                return false;
            }

            var started = BeginShutdown(reason, persist: false);
            if (!started && runtimePrepared && runtime is not null)
            {
                try { if (preparedLease is not null) await preparedLease.CancelAsync().ConfigureAwait(true); } catch (Exception ex) { App.Logger?.LogWarning(ex, "Failed to unfreeze plugins because post-preparation shutdown was rejected."); }
            }
            return started;
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Shutdown preparation failed before commit.");
            if (runtimePrepared && runtime is not null)
            {
                try { if (preparedLease is not null) await preparedLease.CancelAsync().ConfigureAwait(true); } catch (Exception cancelEx) { App.Logger?.LogWarning(cancelEx, "Failed to unfreeze plugins after shutdown exception."); }
            }
            ShowHostError("无法退出 ExusiAI", "保存或卸载准备失败，应用保持运行，可重试。");
            return false;
        }
        finally
        {
            shutdownPreparationInProgress = false;
            if (ShutdownPhase == HostShutdownPhase.Running) IsEnabled = true;
        }
    }

    /// <summary>重启约定提交点之后：宿主设置和 ClassIsland 状态已严格保存，只能继续正常退出。</summary>
    internal bool RequestExitAfterRestartCommit() => BeginShutdown("classisland-restart", persist: false);

    /// <summary>
    /// 托盘图标由 App.axaml 挂在 Application 上（Avalonia 只接受这个宿主，
    /// 挂在窗口上会抛 "TrayIcon.Icons must be set on the Application"）。
    /// 插件贡献的托盘命令要追加到同一个 NativeMenu，因此这里从 Application 取菜单。
    /// </summary>
    private static NativeMenu? ResolveTrayMenu()
    {
        if (global::Avalonia.Application.Current is not { } app)
        {
            return null;
        }

        var icons = app.GetValue(TrayIcon.IconsProperty);
        return icons is { Count: > 0 } ? icons[0].Menu : null;
    }

    private sealed record PluginPageRegistration(string PackageId, AvaloniaPageContribution Contribution);

    /// <summary>
    /// 关闭主窗口即退出进程。上游 ClassIsland 的会话停机是同步等待，直接在 UI 线程
    /// Shutdown 有卡死风险，因此交给 Dispatcher 执行，并在后台线程留兜底：
    /// 无论清理是否完成，进程都必须在限定时间内消失，不能只留下信息岛/托盘。
    /// </summary>
    private bool BeginShutdown(string reason, bool persist = true)
    {
        if (restartPreparationActive)
        {
            App.Logger?.LogInformation("Shutdown ignored while waiting for a restart successor: {Reason}.", reason);
            return false;
        }

        if (ShutdownPhase == HostShutdownPhase.Stopped)
        {
            return true;
        }

        string? preparationError = null;
        if (ShutdownPhase == HostShutdownPhase.Running && !TryPrepareForShutdown(reason, out preparationError, persist))
        {
            ShowHostError(
                "无法退出 ExusiAI",
                $"当前设置未能写入磁盘，应用未退出。请检查数据目录的写入权限或磁盘空间后重试。\n\n{preparationError}");
            return false;
        }
        if (preparationError is not null)
            App.Logger?.LogWarning("Continuing host shutdown after partial page detach failure: {Error}", preparationError);

        ShutdownPhase = HostShutdownPhase.Stopped;
        (Application.Current as global::ClassIsland.App)?.MarkEmbeddedHostShuttingDown();

        // 兜底必须用 Kill 而不是 Environment.Exit：后者会同步执行 ProcessExit 处理器，
        // ClassIsland 注册的停机清理一旦卡住，进程就永远退不掉（实测关窗 11 秒仍在）。
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(6));
            try
            {
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            }
            catch (Exception)
            {
                Environment.Exit(0);
            }
        });

        // 正常路径：页面已摘下且进入 Stopped，由 UI 调度器异步等运行时 Stop/Dispose（有消息泵、两秒预算），
        // 完成或超时后再关闭 Avalonia 生命周期。App.Exit 的同步 StopRuntime 只留作绕过此路径的异常兜底。
        if (App.BeginFinalRuntimeShutdown())
        {
            return true;
        }

        try
        {
            if (Application.Current?.ApplicationLifetime is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                global::Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.Shutdown());
                return true;
            }
        }
        catch (Exception)
        {
        }

        global::Avalonia.Threading.Dispatcher.UIThread.Post(() => Environment.Exit(0));
        return true;
    }

    /// <summary>在宿主窗口上显示错误。无论调用线程是谁，都回到 UI 线程并先恢复主窗口。</summary>
    internal void ShowHostError(string title, string message)
    {
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = ShowHostErrorAsync(title, message));
    }

    private async Task ShowHostErrorAsync(string title, string message)
    {
        try
        {
            if (!IsVisible)
            {
                Show();
            }

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            Activate();
            await CommonTaskDialogs.ShowDialog(title, message, this);
        }
        catch (Exception exception)
        {
            // 对话框本身失败时至少保留日志；调用方原本的保存/挂起失败信息已经在日志和消息里。
            App.Logger?.LogError(exception, "Failed to show the host error dialog: {Message}", message);
        }
    }

    /// <summary>
    /// 固定原生的深色标题栏底色，避免系统材质与宿主内容形成不可控色差。
    /// 只有这一条 Win32 标题栏固定深色；左侧导航与页面内容都跟随宿主主题。
    /// </summary>
    private void ApplyTitleBarColors()
    {
        if (TitleBar is not { } titleBar)
        {
            return;
        }

        // 标题栏的按钮和文字固定为白色，背景也固定为同一深色以便保持对比；
        // 左侧导航不使用这套固定色，已由 ThemeService 的浅色导航底与 Fluent 深色前景配对。
        var background = global::Avalonia.Media.Color.FromArgb(242, 27, 27, 35);
        var foreground = global::Avalonia.Media.Colors.White;
        var hover = global::Avalonia.Media.Color.FromArgb(32, 255, 255, 255);
        var pressed = global::Avalonia.Media.Color.FromArgb(56, 255, 255, 255);
        titleBar.BackgroundColor = background;
        titleBar.InactiveBackgroundColor = background;
        titleBar.ForegroundColor = foreground;
        titleBar.InactiveForegroundColor = foreground;
        titleBar.ButtonBackgroundColor = global::Avalonia.Media.Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = global::Avalonia.Media.Colors.Transparent;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = foreground;
        titleBar.ButtonHoverBackgroundColor = hover;
        titleBar.ButtonPressedBackgroundColor = pressed;
    }

    public void ApplyTopmost(bool enabled)
    {
        Topmost = enabled;
        settings.Topmost = enabled;
        AppSettingsStore.SaveDebounced(settings);
    }

    public void ApplyBackdrop(int mode) => ApplyBackdrop(mode, persist: true);

    private void ApplyBackdrop(int mode, bool persist)
    {
        // 这台机器上 WinUIComposition 不可用（IsMicaSupported=false），Mica/Acrylic 都不会真的模糊，
        // AcrylicBlur 只会把下层窗口原样透出来，侧边栏上会浮出别的程序的文字。
        // 因此不支持系统材质时强制回退到不透明外壳；支持时按用户选择走 Mica / 模糊。
        var effective = IsMicaSupported ? mode : 2;

        TransparencyLevelHint = effective switch
        {
            0 => new[] { WindowTransparencyLevel.Mica },
            1 => new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur },
            _ => Array.Empty<WindowTransparencyLevel>()
        };
        Background = global::Avalonia.Media.Brushes.Transparent;

        if (shellRoot is not null)
        {
            shellRoot.Background = effective switch
            {
                0 => global::Avalonia.Media.Brushes.Transparent,
                1 => new global::Avalonia.Media.SolidColorBrush(
                    global::Avalonia.Media.Color.FromArgb(0xE6, 27, 27, 35)),
                _ => new global::Avalonia.Media.SolidColorBrush(
                    global::Avalonia.Media.Color.FromArgb(0xFF, 27, 27, 35))
            };
        }

        if (!persist)
        {
            return;
        }

        // "acrylic" 是历史持久化键，继续兼容旧配置；界面选项 0 当前请求的是 Mica。
        settings.Backdrop = mode switch { 0 => "acrylic", 1 => "blur", _ => "solid" };
        AppSettingsStore.SaveDebounced(settings);
    }
}

/// <summary>
/// 页面常驻视觉树后不会再收到 Attached 回调，切到该页时用它刷新数据。
/// </summary>
internal interface IPageActivated
{
    void OnActivated();
}

/// <summary>
/// 页面被切走（隐藏）时调用。用于停止隐藏页面的事件刷新与计时器，
/// 但**不得**在这里停止任何全局教学服务。
/// </summary>
internal interface IPageDeactivated
{
    void OnDeactivated();
}

/// <summary>宿主停机阶段。</summary>
internal enum HostShutdownPhase
{
    /// <summary>正常运行。</summary>
    Running,

    /// <summary>已开始停机准备（配置落盘、页面摘除），但窗口/进程尚未结束。</summary>
    Stopping,

    /// <summary>已请求退出进程。</summary>
    Stopped,
}
