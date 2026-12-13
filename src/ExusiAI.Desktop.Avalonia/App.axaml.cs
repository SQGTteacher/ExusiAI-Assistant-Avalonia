using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using ClassIsland;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.Runtime;
using ExusiAI.Infrastructure;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// ExusiAI 的 Avalonia 宿主。继承 ClassIsland 的应用基类，从而直接复用原版的
/// 资源、样式、服务容器与窗口；ClassIsland 的会话由插件按需启动与停止。
/// </summary>
public partial class App : global::ClassIsland.App
{
    private static ILoggerFactory? loggerFactory;
    private static ILogger? logger;
    private static ExtensionRuntime? runtime;
    private static ClassIslandSessionHost? sessionHost;
    private static AvaloniaExtensionCoordinator? coordinator;

    /// <summary>插件运行时；插件页据此真正启动/停止插件，而不只是改配置。</summary>
    internal static ExtensionRuntime? Runtime => runtime;

    /// <summary>ClassIsland 会话门面；插件禁用时挂起会话，设置页据此显示"未运行"。</summary>
    internal static ClassIslandSessionHost? SessionHost => sessionHost;

    /// <summary>宿主日志；外壳页面用它记录导航/运行时异常，而不是静默吞掉。</summary>
    internal static ILogger? Logger => logger;

    /// <summary>
    /// Avalonia 的 XAML 编译器只要发现类型里没有 AvaloniaXamlLoader.Load，
    /// 就会把加载代码注入构造函数；而构造函数运行在 AppBuilder 设置 Application.Current 之前，
    /// 会让 FluentAvaloniaTheme 的系统资源初始化空引用。真正的加载由基类 Initialize 完成，
    /// 这里保留一个不会被调用的标记调用，阻止编译器注入。
    /// </summary>
    private void KeepXamlLoadInInitialize() => global::Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(this);

    public override void Initialize()
    {
        // Program 通过 ClassIsland.Program.AppEntry 把嵌入选项目传给 App 工厂，这里只做兜底
        //（设计器或测试直接 new App 时没有工厂）。
        // StartHidden 会在启动时强制把 IsMainWindowVisible 改成 false，导致信息岛每次都不出现，
        // 因此保持默认 false，让信息岛按用户上次保存的可见性状态启动。
        EmbeddedOptions ??= new EmbeddedHostOptions(ResolveClassIslandDataDirectory(), AppContext.BaseDirectory);
        // 挂起会话时上游会关闭 ClassIsland 自己的所有窗口（信息岛、设置窗口等）；
        // 宿主的 ExusiAI 主窗口必须留下，否则"禁用插件"等于关掉整个应用。
        EmbeddedOptions.ShouldCloseForEmbeddedSession = static window => window is not global::ExusiAI.Desktop.Avalonia.MainWindow;
        global::ClassIsland.Core.Controls.MyWindow.ShowDevelopmentBuildAdorner = false;
        base.Initialize();

        // 注意：宿主真正加载的是 ClassIsland 的 App.axaml，本项目的 App.axaml 不会进入应用，
        // 所以设计令牌与共享样式必须在这里显式注册，否则页面拿到的全是上游默认配色。
        LoadShellResources();
        // 主题必须在任何页面构造之前生效，否则首帧会用深色令牌画一遍再重绘。
        ThemeService.Apply(ThemeService.Parse(AppSettingsStore.Load().Theme));
        StartupTrace.Mark("app-init");
    }

    private static void LoadShellResources()
    {
        try
        {
            const string tokensUri = "avares://ExusiAI.Desktop.Avalonia/Themes/Tokens.axaml";
            const string stylesUri = "avares://ExusiAI.Desktop.Avalonia/Themes/SharedStyles.axaml";
            var baseUri = new Uri("avares://ExusiAI.Desktop.Avalonia/");

            if (Current is { } app)
            {
                app.Resources.MergedDictionaries.Add(
                    new global::Avalonia.Markup.Xaml.Styling.ResourceInclude(baseUri) { Source = new Uri(tokensUri) });
                app.Styles.Add(
                    new global::Avalonia.Markup.Xaml.Styling.StyleInclude(baseUri) { Source = new Uri(stylesUri) });
            }
        }
        catch (Exception exception)
        {
            // 资源缺失只降级到默认样式，不能让宿主起不来。
            logger?.LogError(exception, "Failed to load the shell design resources.");
        }
    }

    /// <summary>
    /// ClassIsland 在 ExusiAI 里是插件，数据按插件身份落在 plugin-data/exusiai.classisland 下，
    /// 备份位于其中的 data/Backups。旧版本把数据放在 classisland/host/data，首次启动时迁移过来。
    /// </summary>
    internal static string ResolveClassIslandDataDirectory()
    {
        var paths = new AppPaths();
        var dataDirectory = Path.Combine(paths.PluginDataDirectory, "exusiai.classisland", "data");
        var legacyDirectory = Path.Combine(paths.UserDataDirectory, "classisland", "host", "data");
        try
        {
            if (!Directory.Exists(dataDirectory) && Directory.Exists(legacyDirectory))
            {
                CopyDirectory(legacyDirectory, dataDirectory);
            }

            Directory.CreateDirectory(dataDirectory);
            return dataDirectory;
        }
        catch (Exception) when (Directory.Exists(legacyDirectory))
        {
            // 新位置不可写时退回旧目录，保证应用仍能启动。
            return legacyDirectory;
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;



        var paths = new AppPaths();
        paths.EnsureDirectories();
        loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddProvider(new FileLoggerProvider(paths));
        });
        logger = loggerFactory.CreateLogger("ExusiAI.Desktop.Avalonia");
        logger.LogInformation("ExusiAI Avalonia host starting. Logs: {LogsDirectory}", paths.LogsDirectory);

        // 会话门面必须在插件运行时之前注册：插件 StartAsync 会立刻读它表达"会话应运行"。
        sessionHost = new ClassIslandSessionHost(logger);
        AvaloniaExtensionHost.Session = sessionHost;
        sessionHost.MarkStarting();
        EmbeddedStarted += (_, _) =>
        {
            sessionHost!.OnSessionReady();
            StartupTrace.Mark("session-ready");
            StartupTrace.ReportOnce();
        };

        var discovery = new PackageDiscoveryService(
            new ManifestParser(),
            new ManifestValidator(),
            loggerFactory.CreateLogger<PackageDiscoveryService>());
        PackageDiscoveryResult result;
        try
        {
            result = discovery.DiscoverAsync(paths.PackagesDirectory).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "Plugin discovery failed.");
            result = new(ImmutableArray<DiscoveredPackage>.Empty, ImmutableArray<PackageDiscoveryFailure>.Empty);
        }

        foreach (var package in result.Packages)
        {
            logger.LogInformation("Discovered plugin package {Id} at {Path}", package.Manifest.Id, package.RootPath);
        }

        foreach (var failure in result.Failures)
        {
            logger.LogWarning("Plugin discovery issue {Code} at {Path}: {Message}", failure.Code, failure.Path, failure.Message);
        }

        desktop.MainWindow = new MainWindow(result.Packages.Select(package => package.Manifest.Id).ToArray());
        // 系统关机/注销：这个处理器运行在 WM_QUERYENDSESSION 里。Windows 要求立即返回，
        // 5 秒后就会提示"有程序阻止关机"并允许强行终止，所以我们自己的 6 秒兜底在这条
        // 路径上根本来不及生效。因此这里只把已缓存的最新配置写盘（几百字节），
        // 页面解绑与插件停机留给随后的 Exit——那里本来就是"先摘页面、后停会话"。
        desktop.ShutdownRequested += (_, _) =>
        {
            try
            {
                AppSettingsStore.Flush();
            }
            catch (Exception exception)
            {
                logger?.LogWarning(exception, "Failed to flush settings while handling system shutdown.");
            }
        };

        desktop.Exit += (_, _) =>
        {
            // 顺序不能调换：先把页面从视觉树摘下，再停 ClassIsland 会话。
            // 反过来的话，窗口销毁阶段解绑 ClassIsland 控件时服务已经没了，
            // 模板绑定会抛 ArgumentException 并直接终止进程。
            (desktop.MainWindow as MainWindow)?.DetachAllPages();
            // 退出前先冻结会话门面，否则插件 StopAsync 又会尝试挂起一个正在停机的会话。
            sessionHost?.BeginShutdown();
            coordinator?.Dispose();
            coordinator = null;
            StopRuntime();
        };

        // 托盘必须先建好：插件贡献的托盘命令要追加到同一个 NativeMenu，
        // 顺序反了的话协调器找不到菜单容器，插件项会被静默丢弃且不再重试。
        SetupTrayIcon();

        logger.LogInformation("ExusiAI shell started.");

        // 插件发现与启动是磁盘扫描 + 程序集加载，放到线程池执行：
        // 主窗口先可见可交互，插件就绪后再回 UI 线程挂载导航与托盘命令。
        if (desktop.MainWindow is MainWindow shell)
        {
            StartRuntimeInBackground(discovery, paths, result, shell);
        }
        // 嵌入模式（EmbeddedOptions != null）下 StartSessionAsync 的异常会被上游吞掉，
        // 只通过这个事件外抛；订阅它，会话起不来时至少能在日志里看到原因。
        EmbeddedFailure += (_, exception) => logger.LogError(exception, "ClassIsland embedded session failed to start.");
        base.OnFrameworkInitializationCompleted();
        StartupTrace.Mark("framework-ready");

        logger.LogInformation("ClassIsland session started; island visibility follows Settings.IsMainWindowVisible.");
    }

    /// <summary>
    /// 后台启动插件运行时。旧实现在 OnFrameworkInitializationCompleted 里用
    /// GetAwaiter().GetResult() 同步等待，等于把插件启停的全部 IO 和程序集加载压在 UI 线程上。
    /// </summary>
    private static void StartRuntimeInBackground(
        PackageDiscoveryService discovery, AppPaths paths, PackageDiscoveryResult result, MainWindow shell)
    {
        if (loggerFactory is null || logger is null)
        {
            return;
        }

        var extensionRuntime = new ExtensionRuntime(discovery, loggerFactory.CreateLogger<ExtensionRuntime>());
        runtime = extensionRuntime;

        // PluginState 内部已走配置缓存，这里不会因为枚举包清单而反复读盘。
        var disabled = result.Packages
            .Select(package => package.Manifest.Id)
            .Where(id => !PluginState.IsEnabled(id))
            .ToArray();

        _ = Task.Run(async () =>
        {
            PluginFailure[] failures;
            try
            {
                await extensionRuntime.DiscoverAsync(paths.PackagesDirectory).ConfigureAwait(false);
                await extensionRuntime.StartAsync(disabled).ConfigureAwait(false);
                failures = PluginRecovery.Recover(extensionRuntime, paths.LogsDirectory, logger);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Plugin runtime failed to start; host continues without plugins.");
                return;
            }

            foreach (var entry in extensionRuntime.Entries)
            {
                logger.LogInformation("Plugin {Id} is {State}{Failure}", entry.Package.Manifest.Id, entry.State,
                    entry.FailureMessage is { } message ? ": " + message : string.Empty);
            }

            await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(runtime, extensionRuntime))
                {
                    return;
                }

                // 插件没进入 Running（被禁用、加载失败或缺失）时，会话启动完成后再挂起，
                // 这样"禁用 ClassIsland 插件"等于信息岛与服务停止，而宿主主窗口仍在。
                var classIslandEntry = extensionRuntime.Entries.FirstOrDefault(entry => string.Equals(
                    entry.Package.Manifest.Id, "exusiai.classisland", StringComparison.OrdinalIgnoreCase));
                if (classIslandEntry is null || classIslandEntry.State != PackageState.Running)
                {
                    sessionHost?.RequestSuspended();
                }

                // 插件贡献必须在运行时启动之后接：此时 Entries 已经反映真实状态，
                // 之后每次启用/禁用/崩溃都会通过 EntriesChanged 同步到导航与托盘。
                coordinator?.Dispose();
                coordinator = new AvaloniaExtensionCoordinator(shell, extensionRuntime, logger);

                if (failures.Length > 0)
                {
                    global::Avalonia.Threading.DispatcherTimer.RunOnce(
                        () => PluginRecovery.ShowWindow(shell, failures, paths.LogsDirectory),
                        TimeSpan.FromSeconds(3));
                }

                StartupTrace.Mark("plugins-ready");
        logger.LogInformation("Plugin runtime ready.");
            });
        });
    }

    /// <summary>
    /// 托盘图标必须挂在 Application 上（Avalonia 硬性要求）。XAML 里的
    /// &lt;TrayIcon.Icons&gt; 块实测不会落到 Application 上（读回为 null），
    /// 因此这里用代码显式设置，失败时只降级不影响启动。
    /// </summary>
    private void SetupTrayIcon()
    {
        try
        {
            var trayIcon = new TrayIcon
            {
                ToolTipText = "ExusiAI",
                Icon = new WindowIcon(global::Avalonia.Platform.AssetLoader.Open(
                    new Uri("avares://ExusiAI.Desktop.Avalonia/Assets/tray.png")))
            };

            var menu = new NativeMenu();
            var show = new NativeMenuItem("显示主窗口");
            show.Click += (_, _) => ShowMainWindow();
            menu.Add(show);
            var exit = new NativeMenuItem("退出 ExusiAI");
            exit.Click += (_, _) =>
            {
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow is MainWindow window)
                {
                    window.RequestExit();
                }
            };
            menu.Add(exit);

            trayIcon.Menu = menu;
            trayIcon.Clicked += (_, _) => ShowMainWindow();
            SetValue(TrayIcon.IconsProperty, new TrayIcons { trayIcon });
        }
        catch (Exception exception)
        {
            // 托盘创建失败只降级：应用照常运行，但要在日志里留下原因。
            logger?.LogError(exception, "Failed to create the ExusiAI tray icon.");
        }
    }

    private static void ShowMainWindow()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow is { } window)
        {
            window.Show();
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            window.Activate();
        }
    }

    private static void StopRuntime()
    {
        try
        {
            if (runtime is not { } stopping)
            {
                return;
            }

            // 插件停机是无界异步，而且可能被要求在 UI 线程上完成工作——而此刻 UI 线程
            // 正卡在这个同步等待里，双方互等就只能等 6 秒兜底 Kill 收场。给一个有限预算，
            // 超时记日志继续退出，避免"用户正常关窗却卡住"。
            if (!stopping.StopAsync().Wait(TimeSpan.FromSeconds(2)))
            {
                logger?.LogWarning("Plugin runtime stop exceeded 2s; continuing shutdown.");
            }
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Plugin runtime shutdown failed.");
        }
    }

}
