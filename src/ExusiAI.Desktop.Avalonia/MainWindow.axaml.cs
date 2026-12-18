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
using FluentAvalonia.UI.Controls;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// ExusiAI 主窗口。外壳直接使用 ClassIsland 的窗口基类（AppWindow + Mica + 原版样式），
/// 导航使用与原版设置窗口同一套 FluentAvalonia NavigationView，从而整体风格与 ClassIsland 一致。
/// </summary>
public partial class MainWindow : MyWindow
{
    private readonly IReadOnlyList<string> packages;
    private readonly AppSettings settings;
    private readonly List<NavigationViewItem> items = new();
    private readonly Dictionary<string, PluginPageRegistration> pluginPages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<NativeMenuItem>> pluginTrayItems = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// 页面 LRU 上限。必须不小于内置页面数（6），否则在页面间轮转时每次切换都要重建控件树。
    /// 实测（100 次切页压测）：上限 3 时私有内存从 220 MB 抬到 356 MB；基线（完全无缓存）
    /// 是 218 MB 抬到 340 MB —— 说明 Avalonia 重建页面产生的渲染资源并不会及时回收，
    /// "淘汰后重建"只会持续抬高占用。缓存全部页面后重建次数降为 1 次，稳态占用更低。
    /// </summary>
    private const int MaxCachedPages = 10;
    private static readonly bool NavDiagnostics =
        string.Equals(Environment.GetEnvironmentVariable("EXUSIAI_NAV_DIAG"), "1", StringComparison.Ordinal);

    private readonly Dictionary<string, Control> pageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> pageOrder = new();
    private Panel host = null!;
    private NavigationView nav = null!;
    private Grid? shellRoot;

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

        foreach (var item in nav.MenuItems)
        {
            if (item is NavigationViewItem navItem)
            {
                items.Add(navItem);
            }
        }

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
            // 关闭到托盘：只保存状态并隐藏。教学服务、插件、信息岛都必须继续运行，
            // 所以这里不能走停机协议，也不能取消窗口对象本身。
            if (ShutdownPhase == HostShutdownPhase.Running && settings.MinimizeToTrayOnClose)
            {
                SaveGeometry();
                e.Cancel = true;
                Hide();
                return;
            }

            // 真正退出：协议统一在 BeginShutdown 内执行（幂等，重入安全）。
            // 窗口销毁走的是 Avalonia 的 HandleClosed，它比 desktop.Exit 更早，
            // 所以细节见 PrepareForShutdown 的注释。
            BeginShutdown("window-closed");
        };

        ShowPage("home");
    }

    public void NavigateTo(string key) => ShowPage(key);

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
        (page as IPageActivated)?.OnActivated();
        TrimPageCache();

        // 旧实现用 foreach 反复给 SelectedItem 赋值，会触发 N 次选择变更；
        // 这里只在目标不同时设置一次。
        var target = items.FirstOrDefault(item => item.Tag is string itemTag && itemTag == tag);
        if (target is not null && !ReferenceEquals(nav.SelectedItem, target))
        {
            nav.SelectedItem = target;
        }

        if (startedAt is not null)
        {
            App.Logger?.LogInformation("[nav] {Tag} {Milliseconds} ms", tag, Math.Round(startedAt.Elapsed.TotalMilliseconds, 1));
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
            return pluginPage.Factory();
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
            host.Children.Remove(page);
            (page as IDisposable)?.Dispose();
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

    /// <summary>把 Avalonia 插件贡献的页面挂到导航；重复 tag 直接忽略，避免出现重复项。</summary>
    internal void AddPluginPage(string packageId, string tag, string title, string icon, Func<Control> factory)
    {
        if (pluginPages.ContainsKey(tag))
        {
            return;
        }

        var item = new NavigationViewItem { Content = title, Tag = tag };
        if (Enum.TryParse<Symbol>(icon, out var symbol))
        {
            item.IconSource = new SymbolIconSource { Symbol = symbol };
        }

        nav.MenuItems.Add(item);
        items.Add(item);
        pluginPages[tag] = new PluginPageRegistration(packageId, factory, item);
    }

    /// <summary>插件停止或卸载后摘掉它的所有页面，并清空正在显示的内容。</summary>
    internal void RemovePluginPages(string packageId)
    {
        foreach (var (tag, page) in pluginPages
                     .Where(pair => string.Equals(pair.Value.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
                     .ToArray())
        {
            nav.MenuItems.Remove(page.Item);
            items.Remove(page.Item);
            pluginPages.Remove(tag);
            pageOrder.Remove(tag);
            if (pageCache.Remove(tag, out var cached))
            {
                host.Children.Remove(cached);
                (cached as IDisposable)?.Dispose();
            }

            if (ReferenceEquals(nav.SelectedItem, page.Item))
            {
                nav.SelectedItem = null;
            }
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
            trayMenu.Items.Remove(item);
        }
    }

    private void SaveGeometry()
    {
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
        catch (Exception)
        {
        }

        AppSettingsStore.Save(settings);
    }

    /// <summary>是否已进入停机流程（对外的兼容属性，等价于阶段不再是 Running）。</summary>
    public bool ShuttingDown => ShutdownPhase != HostShutdownPhase.Running;

    /// <summary>当前停机阶段。关闭窗口、托盘退出、系统关机三条路径共用。</summary>
    internal HostShutdownPhase ShutdownPhase { get; private set; }

    /// <summary>
    /// 停机协议第一步：保存窗口几何、落盘配置、把页面从视觉树摘下。
    /// 幂等，且必须在 ClassIsland 会话停机之前执行——否则窗口销毁阶段解绑上游控件时，
    /// 课程表模板会向已释放的服务容器取 IExactTimeService 并抛出异常。
    /// 系统关机路径没有时间做 6 秒兜底，只走这一步。
    /// </summary>
    internal void PrepareForShutdown(string reason)
    {
        if (ShutdownPhase != HostShutdownPhase.Running)
        {
            return;
        }

        ShutdownPhase = HostShutdownPhase.Stopping;
        App.Logger?.LogInformation("Host shutdown requested ({Reason}).", reason);

        try
        {
            SaveGeometry();
            AppSettingsStore.Flush();
            DetachAllPages();
        }
        catch (Exception exception)
        {
            App.Logger?.LogWarning(exception, "Shutdown preparation failed.");
        }
    }

    /// <summary>
    /// 把缓存页面全部从视觉树摘下并释放。
    /// 必须在 ClassIsland 会话停机**之前**调用：上游课程表控件在逻辑树解绑时
    /// 会重新求值模板绑定并从服务容器取 <c>IExactTimeService</c>，而服务已经随
    /// 会话释放，取到 null 会抛 ArgumentException，从 WndProc 一路冒到顶层把进程终结
    /// （startup-crash.log 里 "Service ... IExactTimeService is null!" 那条）。
    /// </summary>
    internal void DetachAllPages()
    {
        try
        {
            host.Children.Clear();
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
                    App.Logger?.LogWarning(exception, "Failed to dispose a cached page during shutdown.");
                }
            }

            pageCache.Clear();
            pageOrder.Clear();
        }
        catch (Exception exception)
        {
            App.Logger?.LogWarning(exception, "Failed to detach cached pages during shutdown.");
        }
    }

    public void RequestExit() => BeginShutdown("tray-exit");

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

    private sealed record PluginPageRegistration(string PackageId, Func<Control> Factory, NavigationViewItem Item);

    /// <summary>
    /// 关闭主窗口即退出进程。上游 ClassIsland 的会话停机是同步等待，直接在 UI 线程
    /// Shutdown 有卡死风险，因此交给 Dispatcher 执行，并在后台线程留兜底：
    /// 无论清理是否完成，进程都必须在限定时间内消失，不能只留下信息岛/托盘。
    /// </summary>
    private void BeginShutdown(string reason)
    {
        if (ShutdownPhase == HostShutdownPhase.Stopped)
        {
            return;
        }

        PrepareForShutdown(reason);
        ShutdownPhase = HostShutdownPhase.Stopped;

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

        try
        {
            if (Application.Current?.ApplicationLifetime is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                global::Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.Shutdown());
                return;
            }
        }
        catch (Exception)
        {
        }

        global::Avalonia.Threading.Dispatcher.UIThread.Post(() => Environment.Exit(0));
    }

    /// <summary>
    /// AppWindow 的标题栏默认按系统材质绘制，会和内容底板形成明显色差；
    /// 这里把标题栏刷成与内容同一层颜色，让上下看起来是一块。
    /// </summary>
    private void ApplyTitleBarColors()
    {
        if (TitleBar is not { } titleBar)
        {
            return;
        }

        // 标题栏和左侧导航一起构成固定的深色框架，页面内容区跟随主题。
        // 导航项的文字/图标颜色由 ClassIsland 的主题资源提供（固定白色），
        // 把框架做成浅色会出现"浅底白字"几乎看不见，所以框架不跟随浅色主题。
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
        // 因此不支持系统材质时强制回退到不透明外壳；支持时按用户选择走 Mica / 亚克力。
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
