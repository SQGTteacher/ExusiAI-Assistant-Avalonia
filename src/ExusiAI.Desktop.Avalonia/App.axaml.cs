using System;
using System.Collections.Immutable;
using System.Diagnostics;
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
    private static WindowsShutdownBlockReason? shutdownBlockReason;
    private static int finalRuntimeShutdownPosted;
    private bool restartInProgress;
    private bool restartSuccessorStarted;
    private static readonly TimeSpan RestartArmedTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 保守闸门：在持久交接记录、新实例启动就绪确认和一次性安全恢复入口尚未实现前，禁止走有风险的自动重启。
    /// 这不影响手动退出/重新打开；不得在没有补齐并端到端验证这些机制时改为 true。
    /// </summary>
    internal static bool AutomaticRestartEnabled => false;

    internal static string AutomaticRestartDisabledMessage =>
        "自动重启已暂时停用：当前版本尚未具备提交后的持久交接记录、启动就绪确认和一次性安全恢复入口。" +
        "若旧实例退出后新实例未能启动，可能没有可用的回退实例。" + Environment.NewLine + Environment.NewLine +
        "请先确认当前修改已保存，再从托盘选择“退出 ExusiAI”，待程序完全退出后手动重新打开。本次操作未关闭当前窗口，也未停止正在运行的插件。";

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
        ThemeService.Initialize(AppSettingsStore.Load().Theme);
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
        // 在扫描插件前恢复上次被中断的目录事务；失败只保留 journal，不阻塞宿主且不把临时目录当正式包。
        var recoveryReport = PluginPackageTransactions.RecoverInterrupted(paths, logger);
        var blockAllPluginsForRecovery = PluginStartupIsolation.BlocksAll(recoveryReport);

        // 会话门面必须在插件运行时之前注册：插件 StartAsync 会立刻读它表达"会话应运行"。
        sessionHost = new ClassIslandSessionHost(logger);
        AvaloniaExtensionHost.Session = sessionHost;
        sessionHost.MarkStarting();
        EmbeddedStarted += (_, _) =>
        {
            sessionHost!.OnSessionReady();
            // MainWindow 加载时会先按 ClassIsland 自己的偏好 SetTheme；宿主已经接管时
            // 在会话就绪后再覆盖一次，确保启动首帧之后仍是 ExusiAI 的主题和强调色。
            ThemeService.ApplyToEmbeddedClassIsland();
            StartupTrace.Mark("session-ready");
            StartupTrace.ReportOnce();
        };
        // ClassIsland 页面里的重启只抛嵌入事件；由宿主负责安全退出并带上原参数重启。
        EmbeddedRestartRequested += OnEmbeddedRestartRequested;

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

        // 启动恢复报告是硬闸门：未解决的包身份/目录只读隔离、不进入运行时自动加载；其他已恢复/未涉及的包正常启动。
        var blockedPackages = result.Packages.Where(package =>
            PluginStartupIsolation.IsBlocked(package, recoveryReport, blockAllPluginsForRecovery)).ToArray();
        if (blockedPackages.Length > 0)
        {
            result = result with { Packages = result.Packages.Where(package => !blockedPackages.Contains(package)).ToImmutableArray() };
            foreach (var blocked in blockedPackages)
            {
                logger.LogWarning("Plugin {Id} at {Path} is isolated because its recovery transaction is unresolved; automatic load skipped.", blocked.Manifest.Id, blocked.RootPath);
            }
        }
        else if (blockAllPluginsForRecovery)
        {
            logger.LogWarning("Plugin package recovery reported unresolved errors without a specific package; automatic loading is skipped for this start while the host remains usable.");
            result = result with { Packages = ImmutableArray<DiscoveredPackage>.Empty };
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
        // 系统关机/注销查询：Avalonia 11.3.23 在 WM_QUERYENDSESSION 内同步触发本事件，不会等待 WM_ENDSESSION。
        // 这里只做两件即时的事：明确否决未提交查询，并登记 Windows 可见的阻止原因。不能读盘/写盘、冻结写入、等待任务或自行关停：
        // 此刻系统尚未提交，其他应用仍可能取消注销；平台 WndProc 正等待本回调返回，慢盘会直接拖住查询。运行中的自动保存保持原样，
        // 用户可取消注销继续使用；要关机/注销，应先走普通退出（它会异步准备并经正常清理停插件），待进程完全退出后重试。
        desktop.ShutdownRequested += (_, e) =>
        {
            e.Cancel = true;
            shutdownBlockReason ??= WindowsShutdownBlockReason.TryRegister(desktop.MainWindow, logger);
            logger?.LogWarning("System shutdown query vetoed before WM_ENDSESSION: the running session and plugins remain untouched; quit ExusiAI normally before retrying logout/shutdown.");
        };

        desktop.Exit += (_, _) =>
        {
            shutdownBlockReason?.Dispose();
            shutdownBlockReason = null;
            // 顺序不能调换：先把页面从视觉树摘下，再停 ClassIsland 会话。
            // 反过来的话，窗口销毁阶段解绑 ClassIsland 控件时服务已经没了，
            var exitingShell = desktop.MainWindow as MainWindow;
            if (exitingShell is not null && !exitingShell.DetachAllPages(out var detachError))
            {
                logger?.LogWarning("Host exit could not cleanly detach all cached pages: {Error}", detachError);
            }
            // 退出前先冻结会话门面，否则插件 StopAsync 又会尝试挂起一个正在停机的会话。
            sessionHost?.BeginShutdown();
            coordinator?.Dispose();
            coordinator = null;
            StopRuntime();
            // 这里刻意不 Release 单实例 Mutex：Exit 回调返回时进程和服务收尾可能还没真正结束。
            // 只有 OS 在进程终止时释放（等待者收到 AbandonedMutexException）才允许已提交候选接管。
        };

        // 托盘必须先建好：插件贡献的托盘命令要追加到同一个 NativeMenu，
        // 顺序反了的话协调器找不到菜单容器，插件项会被静默丢弃且不再重试。
        SetupTrayIcon();

        logger.LogInformation("ExusiAI shell started.");

        // 插件发现与启动是磁盘扫描 + 程序集加载，放到线程池执行：
        // 主窗口先可见可交互，插件就绪后再回 UI 线程挂载导航与托盘命令。
        if (desktop.MainWindow is MainWindow shell)
        {
            StartRuntimeInBackground(discovery, paths, result, shell, recoveryReport, blockAllPluginsForRecovery);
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
        PackageDiscoveryService discovery, AppPaths paths, PackageDiscoveryResult result, MainWindow shell,
        PackageRecoveryReport recoveryReport, bool blockAllPluginsForRecovery)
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
                // 运行时会在后台重新扫描真实目录，不能只过滤外壳的初始列表；同一隔离规则直接约束其发现。
                await extensionRuntime.DiscoverAsync([paths.PackagesDirectory],
                    package => !PluginStartupIsolation.IsBlocked(package, recoveryReport, blockAllPluginsForRecovery)).ConfigureAwait(false);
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

    /// <summary>
    /// ClassIsland 的 Restart() 在嵌入模式下只抛 EmbeddedRestartRequested。宿主先预存自身设置，
    /// 拉起必须在 App 初始化前 armed 并阻塞等锁的继任候选；armed 后严格保存 ClassIsland 状态。
    /// 此时仍未改动旧宿主页面/会话，失败可取消候选并继续使用。两者都成功才发 commit 并走正常退出。
    /// </summary>
    private void OnEmbeddedRestartRequested(object? sender, EventArgs e)
    {
        var arguments = EmbeddedRestartArguments?.ToArray() ?? Array.Empty<string>();
        if (!AutomaticRestartEnabled)
        {
            logger?.LogWarning("ClassIsland requested a restart, but automatic restart is safely disabled until durable handoff/recovery exists. No candidate was started and the current host remains usable.");
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow shell })
                    shell.ShowHostError("请手动重启 ExusiAI", AutomaticRestartDisabledMessage);
            });
            return;
        }

        logger?.LogInformation("ClassIsland requested a host restart: {Arguments}", string.Join(' ', arguments));
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = RestartHostAsync(arguments));
    }

    private async Task RestartHostAsync(string[] arguments)
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow shell })
        {
            logger?.LogWarning("ClassIsland restart ignored: the host shell is not available.");
            return;
        }

        if (shell.ShutdownPhase != HostShutdownPhase.Running || restartInProgress || restartSuccessorStarted ||
            !Program.HasRestartInstanceOwnership)
        {
            logger?.LogWarning("ClassIsland restart ignored: host shutdown phase is {Phase}.", shell.ShutdownPhase);
            return;
        }

        restartInProgress = true;
        shell.BeginRestartPreparation();
        RestartSuccessorAttempt? pending = null;
        var committed = false;
        var runtimePrepared = false;
        ExusiAI.Extension.Abstractions.IExtensionStopPreparationLease? preparedLease = null;
        var ciStatePrepared = false;
        try
        {
            logger?.LogInformation("Restarting ExusiAI for ClassIsland with {Count} argument(s).", arguments.Length);

            // 可回滚阶段：只写盘并启动仍在等锁、尚未初始化 App 的候选。不摘页、不停会话。
            if (!shell.TryPersistForShutdown(out var saveError))
            {
                ShowRestartFailure(
                    shell,
                    "无法重启 ExusiAI：当前设置未能写入磁盘，应用未退出。请检查数据目录的写入权限或磁盘空间后重试。",
                    saveError);
                return;
            }

            try
            {
                pending = Program.StartRestartSuccessor(arguments);
            }
            catch (Exception exception)
            {
                logger?.LogError(exception, "Failed to start the restarted ExusiAI process.");
                ShowRestartFailure(
                    shell,
                    "无法重启 ExusiAI：新实例未能启动，应用未退出。",
                    exception.Message);
                return;
            }

            var attempt = pending;
            logger?.LogInformation("Waiting up to {Timeout} for the restart candidate to arm before app/service initialization.", RestartArmedTimeout);
            var armed = await Task.Run(() => attempt.WaitForArmed(RestartArmedTimeout));
            if (!armed.IsArmed)
            {
                var reason = armed.Outcome == RestartArmOutcome.ExitedBeforeArmed
                    ? $"新实例在准备接管前退出（退出码 {armed.ExitCode?.ToString() ?? "未知"}），已等待 {armed.Elapsed.TotalSeconds:0.0} 秒。"
                    : $"等待新实例准备接管超过 {RestartArmedTimeout.TotalSeconds:0} 秒，已取消该实例。";
                logger?.LogError("Restart candidate did not arm: {Outcome} after {Elapsed} ms ({Reason}).", armed.Outcome, armed.Elapsed.TotalMilliseconds, reason);
                pending = null;
                await CancelRestartAttemptAsync(attempt);
                ShowRestartFailure(shell, "无法重启 ExusiAI：新实例未能在旧实例退出前准备好接管，应用未退出。", reason);
                return;
            }

            logger?.LogInformation("Restart candidate armed after {Elapsed} ms and is blocked on the mutex; freezing plugins and strictly saving ClassIsland state before commit.", armed.Elapsed.TotalMilliseconds);
            if (runtime is { } preparingRuntime)
            {
                ExtensionStopPreparationResult preparation;
                preparation = await AwaitRuntimePreparationForStopAsync(
                    token => preparingRuntime.PrepareForStopAsync(ExtensionStopReason.Restart, token),
                    TimeSpan.FromSeconds(5), "插件保存等待超时，应用未退出。", logger).ConfigureAwait(true);
                if (!preparation.IsDurable)
                {
                    // 失败/超时由运行时按本轮参与者撤销；不在这里再次全量解除后来者。
                    pending = null;
                    await CancelRestartAttemptAsync(attempt);
                    ShowRestartFailure(shell, "无法重启 ExusiAI：插件尚未完成安全保存，应用未退出，可稍后重试。", preparation.Message);
                    return;
                }
                runtimePrepared = true;
                preparedLease = preparation.Lease;
            }
            try
            {
                // 预提交只保存运行中会话会落盘的状态；全成功即冻结 CI 自动保存，失败会释放并整代回滚。
                // 与正常准备共用可等待入口，慢写/在途许可等待不再占住 UI；取消只撤销尚未完成的本次保存。
                using var stateSaveBudget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await SaveEmbeddedStateForRestartAsync(stateSaveBudget.Token).ConfigureAwait(true);
                ciStatePrepared = true;
            }
            catch (Exception exception)
            {
                logger?.LogError(exception, "Could not save the ClassIsland session state before committing restart.");
                pending = null;
                await CancelRestartAttemptAsync(attempt);
                ShowRestartFailure(
                    shell,
                    "无法重启 ExusiAI：ClassIsland 当前状态未能保存，应用未退出。",
                    exception.Message);
                return;
            }

            // 保存期间候选理论上仍可能自行崩溃；提交前再次核对，尽量不把唯一继任者交给已死进程。
            if (!attempt.IsProcessAlive)
            {
                pending = null;
                await CancelRestartAttemptAsync(attempt);
                ShowRestartFailure(shell, "无法重启 ExusiAI：新实例在提交前已退出，应用未退出。", null);
                return;
            }

            try
            {
                attempt.SignalCommit();
            }
            catch (Exception exception)
            {
                logger?.LogError(exception, "Could not signal the commit point to the restart candidate.");
                pending = null;
                await CancelRestartAttemptAsync(attempt);
                ShowRestartFailure(shell, "无法重启 ExusiAI：无法确认新实例接管，应用未退出。", exception.Message);
                return;
            }

            // 提交点：之后不能回滚。旧进程不显式 Release Mutex；只有它真正终止时由 OS 遗弃，
            // 候选收到 AbandonedMutexException 且已见 commit 才能继续正常初始化。旧实例不调用挂起。
            committed = true;
            restartSuccessorStarted = true;
            pending = null;
            attempt.Dispose();
            logger?.LogInformation("Restart commit signal sent; exiting through normal host cleanup for the armed successor.");
            shell.EndRestartPreparation(reenableWindow: false);
            MarkEmbeddedHostShuttingDown();
            if (!shell.RequestExitAfterRestartCommit())
                throw new InvalidOperationException("The committed restart could not start the normal host exit sequence.");
        }
        catch (Exception exception)
        {
            logger?.LogError(exception, "ClassIsland host restart failed unexpectedly.");
            if (!committed)
            {
                if (pending is not null)
                {
                    var failedAttempt = pending;
                    pending = null;
                    await CancelRestartAttemptAsync(failedAttempt);
                }

                ShowRestartFailure(shell, "无法重启 ExusiAI：重启准备过程中发生错误，应用未退出。", exception.Message);
            }
            else
            {
                logger?.LogError("Restart was already committed; continuing the normal host exit path.");
                try
                {
                    shell.EndRestartPreparation(reenableWindow: false);
                    MarkEmbeddedHostShuttingDown();
                    if (!shell.RequestExitAfterRestartCommit())
                        logger?.LogError("Failed to start normal host shutdown after a committed restart.");
                }
                catch (Exception shutdownException)
                {
                    logger?.LogError(shutdownException, "Failed to finish shutting down the old host after a committed restart.");
                }
            }
        }
        finally
        {
            if (!restartSuccessorStarted)
            {
                if (runtimePrepared && preparedLease is not null)
                {
                    try { await preparedLease.CancelAsync(); }
                    catch (Exception exception) { logger?.LogWarning(exception, "Failed to unfreeze plugins after cancelled restart."); }
                }
                if (ciStatePrepared && Application.Current is global::ClassIsland.App preparedCi)
                {
                    try { preparedCi.ReleaseEmbeddedStateAfterCancelledRestartSave(); }
                    catch (Exception exception) { logger?.LogError(exception, "Failed to release frozen ClassIsland state after cancelled restart."); }
                }
                restartInProgress = false;
                shell.CancelRestartPreparation();
            }
        }
    }

    /// <summary>取消候选先发 cancel 让其自行退出；只有超时仍存活才 Kill 兜底，之后才释放通道。</summary>
    private async Task CancelRestartAttemptAsync(RestartSuccessorAttempt attempt)
    {
        try
        {
            attempt.SignalCancel();
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Failed to signal cancellation to the restart candidate.");
        }

        var exited = await Task.Run(() => attempt.WaitForExitAfterCancel(TimeSpan.FromSeconds(2)));
        if (!exited)
        {
            try
            {
                if (!attempt.Process.HasExited)
                    attempt.Process.Kill();
                attempt.WaitForExitAfterCancel(TimeSpan.FromSeconds(1));
            }
            catch (Exception exception)
            {
                logger?.LogWarning(exception, "Failed to terminate the cancelled restart candidate after its exit grace period.");
            }
        }

        try
        {
            attempt.Dispose();
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Failed to release restart candidate handles.");
        }
    }


    private void ShowRestartFailure(MainWindow shell, string summary, string? detail)
    {
        logger?.LogError("Restart aborted: {Summary} {Detail}", summary, detail);
        shell.ShowHostError(
            "无法重启 ExusiAI",
            string.IsNullOrWhiteSpace(detail) ? summary : $"{summary}\n\n{detail}");
    }

    /// <summary>
    /// 预算等待的结构化结果。CompletedWithinBudget=false 时，LateFaultObservation 必为已在监听
    /// 原始 stop 的续延；它只会在迟到故障时成功完成，调用方/测试可据此确认迟到异常已被观察。
    /// </summary>
    internal readonly record struct RuntimeStopWaitResult(bool CompletedWithinBudget, Task? LateFaultObservation);

    /// <summary>准备等待的结构化结果；预算超时后LateObservation只在原准备任务结束时完成，并负责释放预算令牌源。</summary>
    internal readonly record struct RuntimePreparationWaitResult(ExtensionStopPreparationResult Result, Task? LateObservation);

    /// <summary>重启和普通退出共用同一准备预算入口；只有预算到期才是宿主等待超时。</summary>
    internal static async Task<ExtensionStopPreparationResult> AwaitRuntimePreparationForStopAsync(
        Func<CancellationToken, Task<ExtensionStopPreparationResult>> prepare,
        TimeSpan budget, string cancellationMessage, ILogger? logger = null)
        => (await AwaitRuntimePreparationWithObservationAsync(prepare, budget, cancellationMessage, logger).ConfigureAwait(true)).Result;

    internal static async Task<RuntimePreparationWaitResult> AwaitRuntimePreparationWithObservationAsync(
        Func<CancellationToken, Task<ExtensionStopPreparationResult>> prepare,
        TimeSpan budget, string cancellationMessage, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        var preparationBudget = new CancellationTokenSource(budget);
        Task<ExtensionStopPreparationResult>? pending = null;
        var budgetTransferred = false;
        try
        {
            pending = prepare(preparationBudget.Token);
            // 只用同一个预算令牌触发宿主截止：底层即使不响应取消也必须在预算处交还 UI，其结果由迟到观察者消费。
            return new(await pending.WaitAsync(preparationBudget.Token).ConfigureAwait(true), null);
        }
        catch (OperationCanceledException) when (preparationBudget.IsCancellationRequested && (pending is null || !pending.IsFaulted))
        {
            // 不检查 pending.IsCompleted：结果可能恰在截止竞态中成功，迟到句柄仍须被观察并撤销。
            if (pending is not null)
            {
                var late = ObserveLateRuntimePreparationAsync(pending, preparationBudget, logger);
                budgetTransferred = true;
                return new(ExtensionStopPreparationResult.TimedOut(cancellationMessage), late);
            }
            return new(ExtensionStopPreparationResult.TimedOut(cancellationMessage), null);
        }
        catch (Exception exception)
        {
            // 包括插件自身抛出的 TimeoutException/主动取消/真实故障：这不是宿主预算到期，必须保留失败语义与原异常。
            logger?.LogError(exception, "Plugin stop preparation failed before commit; keeping the host alive.");
            var failed = ExtensionStopPreparationResult.Failed("插件准备发生异常：" + exception.Message + "。应用保持运行，可重试。");
            if (pending is { IsCompleted: false })
            {
                // 任务仍在运行就必须保留预算令牌源并接管其后续结果/故障，不能提前 Dispose 或丢弃可能迟到的 Lease。
                var late = ObserveLateRuntimePreparationAsync(pending, preparationBudget, logger);
                budgetTransferred = true;
                return new(failed, late);
            }
            return new(failed, null);
        }
        finally
        {
            // 只有没有迟到续延接管时才由本方法释放；已接管的令牌源在底层任务真正结束后由观察者释放。
            if (!budgetTransferred) preparationBudget.Dispose();
        }
    }

    /// <summary>
    /// 超时/提前失败后继续观察原准备任务直到真实结束：观察取消租约的失败、吞掉迟到故障避免逃逸，
    /// 并在底层任务不再可能读取预算令牌后释放令牌源。成功返回的 Lease 已由 Host 提交，不经过这里。
    /// </summary>
    internal static async Task ObserveLateRuntimePreparationAsync(
        Task<ExtensionStopPreparationResult> preparation, CancellationTokenSource preparationBudget, ILogger? logger = null)
    {
        try
        {
            var result = await preparation.ConfigureAwait(false);
            var lease = result?.Lease;
            if (lease is not null)
            {
                try
                {
                    await lease.CancelAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    // 租约撤销失败不能变成未观察异常，也不能重复撤销；记录后由运行时诊断保留残余未解冻事实。
                    logger?.LogWarning(exception, "Failed to revoke late plugin stop-preparation lease after host timeout.");
                }
            }
        }
        catch (Exception exception)
        {
            // 迟到失败/取消只被观察，不让未处理异常逃逸；原等待已向调用方报告失败或超时。
            logger?.LogWarning(exception, "Late plugin stop preparation ended with a fault after host returned.");
        }
        finally
        {
            preparationBudget.Dispose();
        }
    }

    internal static async Task<bool> AwaitRuntimeStopWithinBudgetAsync(Task stop, TimeSpan budget) =>
        (await AwaitRuntimeStopWithObservationAsync(stop, budget).ConfigureAwait(true)).CompletedWithinBudget;

    /// <summary>预算等待的结构化实现；生产布尔入口丢弃超时续延，测试直接验证它确实存在并收到迟到故障。</summary>
    internal static async Task<RuntimeStopWaitResult> AwaitRuntimeStopWithObservationAsync(Task stop, TimeSpan budget)
    {
        try
        {
            await stop.WaitAsync(budget).ConfigureAwait(true);
            return new(true, null);
        }
        catch (TimeoutException)
        {
            // WaitAsync 既可能因预算到期抛 TimeoutException，也会原样传播已故障停任务自己的
            // TimeoutException。后者是插件/清理失败，不能误记成"超过两秒"并吞进继续退出路径。
            // 已完成的 stop 再次 await 会返回真实成功/原始异常/取消；只有仍未完成才归为预算到期。
            if (stop.IsCompleted)
            {
                await stop.ConfigureAwait(true);
                return new(true, null);
            }
            return new(false, ObserveLateRuntimeStopFault(stop));
        }
    }

    internal static Task ObserveLateRuntimeStopFault(Task stop) =>
        stop.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>
    /// 正常停机已摘页并进入 Stopped 后调用：在 UI 调度器上异步等待插件清理，保留 UI 消息泵，
    /// 让需要回到 UI 线程收尾的插件能完成 Stop/Dispose。两秒预算与旧同步等待一致；超时继续关闭，
    /// 让既有 6 秒进程兜底负责最终退出。返回 false 时调用方走原生命周期兜底。
    /// </summary>
    internal static bool BeginFinalRuntimeShutdown()
    {
        if (Interlocked.Exchange(ref finalRuntimeShutdownPosted, 1) != 0) return true;
        try
        {
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = FinishRuntimeShutdownAsync());
            return true;
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref finalRuntimeShutdownPosted, 0);
            logger?.LogWarning(exception, "Could not schedule asynchronous plugin shutdown; using the lifecycle fallback.");
            return false;
        }
    }

    private static async Task FinishRuntimeShutdownAsync()
    {
        try
        {
            shutdownBlockReason?.Dispose();
            shutdownBlockReason = null;
            try { sessionHost?.BeginShutdown(); }
            catch (Exception exception) { logger?.LogWarning(exception, "ClassIsland shutdown gate could not be set before plugin stop."); }
            try { coordinator?.Dispose(); }
            catch (Exception exception) { logger?.LogWarning(exception, "Avalonia contribution cleanup failed before plugin stop."); }
            coordinator = null;

            if (runtime is { } stopping)
            {
                runtime = null;
                logger?.LogInformation("Asynchronous plugin runtime shutdown started; the UI message pump remains available.");
                try
                {
                    var stop = stopping.StopAsync();
                    if (await AwaitRuntimeStopWithinBudgetAsync(stop, TimeSpan.FromSeconds(2)).ConfigureAwait(true))
                    {
                        logger?.LogInformation("Asynchronous plugin runtime shutdown completed within budget; closing the host lifecycle.");
                    }
                    else
                    {
                        logger?.LogWarning("Plugin runtime stop exceeded 2s; continuing shutdown with UI pumping.");
                    }
                }
                catch (Exception exception)
                {
                    logger?.LogWarning(exception, "Plugin runtime shutdown failed.");
                }
            }
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Unexpected host cleanup failure before final lifecycle shutdown.");
        }
        finally
        {
            // 无论成功、异常还是两秒预算到期都继续收尾；异常不能让窗口留在无插件、已摘页的半停机状态。
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                        desktop.Shutdown();
                    else
                        Environment.Exit(0);
                }
                catch (Exception exception)
                {
                    logger?.LogWarning(exception, "Final lifecycle shutdown failed; exiting the process.");
                    Environment.Exit(0);
                }
            });
        }
    }

    /// <summary>仅作 Exit 绕过正常关窗路径时的同步兜底；正常路径已由 BeginFinalRuntimeShutdown 异步停完并清空 runtime。</summary>
    private static void StopRuntime()
    {
        try
        {
            if (runtime is not { } stopping)
            {
                return;
            }

            // 保留紧急兜底的原同步等待；正常关窗不再走这里，避免占住可能需要 UI 消息泵的 Stop/Dispose。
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
