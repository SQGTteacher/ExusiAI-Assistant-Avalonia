
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Abstractions.Services.Management;
using ClassIsland.Core.Controls;
using ClassIsland.Shared;
using ClassIsland.Models;
using ClassIsland.Services;
using ClassIsland.Services.AppUpdating;
using ClassIsland.Services.Management;
using ClassIsland.Services.SpeechService;
using ClassIsland.Views;
// using ClassIsland.Views.SettingPages;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UpdateStatus = ClassIsland.Shared.Enums.UpdateStatus;
#if DEBUG
using JetBrains.Profiler.Api;
#endif
using ClassIsland.Core;
using Sentry;
using ClassIsland.Shared.IPC.Abstractions.Services;
using dotnetCampus.Ipc.CompilerServices.GeneratedProxies;
using ClassIsland.Services.Automation.Triggers;
using ClassIsland.Shared.Helpers;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Core.Plugins;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Services.SpeechService;
using ClassIsland.Core.Assists;
using ClassIsland.Core.Controls.IconSources;
using ClassIsland.Core.Enums;
using ClassIsland.Core.Helpers;
using ClassIsland.Core.Helpers.UI;
using ClassIsland.Core.Services;
using ClassIsland.Enums;
using ClassIsland.Platforms.Abstraction;
using ClassIsland.Platforms.Abstraction.Enums;
using ClassIsland.Platforms.Abstraction.Models;
using ClassIsland.Shared.Protobuf.AuditEvent;
using ClassIsland.Shared.Protobuf.Enum;
using FluentAvalonia.UI.Controls;
using HotAvalonia;
using Empty = Google.Protobuf.WellKnownTypes.Empty;

namespace ClassIsland;
/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : AppBase, IAppHost
{

    private const string BuildTypeInternal =
#if SelfContained
        "selfContained";
#else
        "full";
#endif

    private CrashWindow? CrashWindow;
    public Mutex? Mutex { get; set; }
    public bool IsMutexCreateNew { get; set; } = false;
    public EmbeddedHostOptions? EmbeddedOptions { get; set; }
    private ILogger<App>? Logger { get; set; }
    //public static IHost? Host;


    public static T GetService<T>() => IAppHost.GetService<T>();

    public bool IsSentryEnabled { get; set; } = false;

    private bool _isStartedCompleted = false;
    private bool _embeddedPlatformInitialized;
    private bool _embeddedSessionSuspended;
    private bool _embeddedRecoveryWindowOpen;
    private bool _embeddedHostShutdownRequested;
    private bool _embeddedLifecycleBaselineCaptured;
    private IReadOnlyList<ServiceDescriptor>? _embeddedServiceDescriptors;
    private EventHandler? _embeddedPersistentAppStarted;
    private EventHandler? _embeddedPersistentAppStopping;
    private IDisposable? _embeddedConfigWriteFreeze;
    private volatile bool _embeddedAsyncStateSaveActive;

    public int EmbeddedServiceGeneration { get; private set; }
    public bool IsEmbeddedServiceHostActive => IAppHost.Host is not null;

    internal static bool IsCrashed { get; set; } = false;

    internal static bool _isCriticalSafeModeEnabled = false;

    internal static bool AutoDisableCorruptPlugins
    {
        get
        {
            try
            {
                return ((App)Current).Settings.AutoDisableCorruptPlugins;
            }
            catch
            {
                return true;
            }
        }
    }

    public override bool IsDevelopmentBuild =>
#if DevelopmentBuild
        true
#else
        false
#endif
    ;

    public override bool IsMsix => _isMsix;

    public static readonly bool _isMsix =
#if IsMsix
        true
#else
        false
#endif
    ;

    public override string OperatingSystem { get; internal set; } = "unknown";
    
    public override string BuildType { get; } = BuildTypeInternal;

    public override string PackagingType { get; internal set; } = "folderClassic";

    public override string Platform =>
#if PLATFORM_x64
    "x64"
#elif PLATFORM_x86
    "x86"
#elif PLATFORM_ARM64
    "arm64"
#elif PLATFORM_ARM
    "arm"
#elif PLATFORM_Any
    "any"
#else
    #if PublishBuilding
    #error "在发布构建中不应出现未知架构"
    #endif
    "unknown"
#endif
        ;

    public EventHandler? Initialized;

    public App()
    {
        //AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);
        //TaskScheduler.UnobservedTaskException += TaskSchedulerOnUnobservedTaskException;
    }

    private void ActivatePackageType()
    {
        if (EmbeddedOptions is { } embedded)
        {
            PackagingType = "embedded";
            CommonDirectories.AppPackageRoot = embedded.PackageDirectory;
            return;
        }
        if (IsMsix)
        {
            PackagingType = "msix";
            return;
        }

        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? "./";
        var packageTypeDir = Path.Combine(Environment.GetEnvironmentVariable("ClassIsland_PackageRoot") ?? exeDir,
            "PackageType");
        var fallbackPackageTypeDir = Path.Combine(exeDir, "../", "PackageType");
        var packagingRoot = Path.GetFullPath(Environment.GetEnvironmentVariable("ClassIsland_PackageRoot") ?? 
                                             Path.Combine(exeDir, "../"));
        if (File.Exists(packageTypeDir))
        {
            try
            {
                PackagingType = File.ReadAllText(packageTypeDir);
                CommonDirectories.AppPackageRoot = packagingRoot;
                return;
            }
            catch (Exception e)
            {
                // ignored
            }
        }

        if (File.Exists(fallbackPackageTypeDir))
        {
            try
            {
                PackagingType = File.ReadAllText(fallbackPackageTypeDir);
                CommonDirectories.AppPackageRoot = packagingRoot;
                return;
            }
            catch (Exception e)
            {
                // ignored
            }
        }
    }

    private void ActivateAppDirectories()
    {
        if (EmbeddedOptions is { } embedded)
        {
            CommonDirectories.AppRootFolderPath = embedded.DataDirectory;
            CommonDirectories.OverrideAppDataFolderPath = Path.Combine(embedded.DataDirectory, "AppData");
            Directory.CreateDirectory(embedded.DataDirectory);
            ExecutingEntrance = Environment.ProcessPath ?? "";
            return;
        }
        PackagingType = PackagingType.Replace(Environment.NewLine, "").Trim();

        ExecutingEntrance = Environment.ProcessPath?.Replace(".dll", PlatformExecutableExtension) ?? "";
        CommonDirectories.AppRootFolderPath = PackagingType switch
        {
            "folder" => Path.Combine(CommonDirectories.AppPackageRoot, "data"),
            "installer" or "deb" or "appImage" or "pkg" or "msix" => Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClassIsland", "Data")),
            _ => System.OperatingSystem.IsMacOS() ? Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClassIsland", "Data")) :
                CommonDirectories.AppRootFolderPath
        };

        if (!Directory.Exists(CommonDirectories.AppRootFolderPath))
        {
            Directory.CreateDirectory(CommonDirectories.AppRootFolderPath);
        }

        if (File.Exists(Path.Combine(CommonDirectories.AppPackageRoot, "ClassIsland" + PlatformExecutableExtension)))
        {
            ExecutingEntrance =
                Path.Combine(CommonDirectories.AppPackageRoot, "ClassIsland" + PlatformExecutableExtension);
        }
        else
        {
            ExecutingEntrance = Environment.ProcessPath?.Replace(".dll", PlatformExecutableExtension) ?? "";
        }
    }

    public override void Initialize()
    {
        if (EmbeddedOptions is null)
            Environment.CurrentDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? "./";
        ActivatePackageType();
        ActivateAppDirectories();
        if (EmbeddedOptions is null && !Design.IsDesignMode && !System.OperatingSystem.IsMacOS())
        {
            this.EnableHotReload();
        }
        AvaloniaXamlLoader.Load(this);
        if (DesktopLifetime != null)
        {
            DesktopLifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }
        IconExpressionHelper.RegisterHandler("fluent", args => new FluentIconSource(args[0]));
        IconExpressionHelper.RegisterHandler("lucide", args => new LucideIconSource(args[0]));
        IconExpressionHelper.RegisterHandler("sfsymbols", args => new SFSymbolsIconSource(args[0]));
        IconExpressionHelper.RegisterHandler("bitmap", args => new BitmapIconSource
        {
            UriSource = new Uri(args[0]),
            ShowAsMonochrome = args.Length >= 2  && bool.TryParse(args[2], out var r1) && r1
        });
        IconExpressionHelper.RegisterHandler("sticker", args => 
            IAppHost.TryGetService<IManagementService>()?.Policy.DisableEasterEggs == true
            ? args.Length >= 2 ? IconExpressionHelper.TryParseOrNull(args[1]) : new FontIconSource()
            : new AdvancedImageIconSource()
            {
                Uri = Uri.TryCreate(args[0], UriKind.Absolute, out var uri) ? uri.ToString() : $"avares://ClassIsland/Assets/HoYoStickers/{args[0]}.png"
            });
        SentrySdk.ConfigureScope(s =>
        {
            s.SetTag("subChannel", AppSubChannel);
            s.SetTag("subChannel.os", OperatingSystem);
            s.SetTag("subChannel.platform", Platform);
            s.SetTag("subChannel.buildType", BuildType);
            s.SetTag("subChannel.packagingType", PackagingType);
        });
        Popup.IsOpenProperty.Changed.AddClassHandler<Popup>(PopupIsOpenChanged);
        base.Initialize();
    }

    private static void PopupIsOpenChanged(Popup popup, AvaloniaPropertyChangedEventArgs args)
    {
        // HACK: 由于未知原因，在 Linux 等平台上空的 Popup 会变成一个 300x200 的空白窗口。（#1676 In ClassIsland/ClassIsland）
        // 这导致教学浮窗出现时，屏幕左上角也会出现一个空白浮窗。此处通过将这个窗口移走，缓解了这个问题
        if (popup.IsOpen)
        {
            InitPopup(popup);
        }
    }

    private static void InitPopup(Popup popup)
    {
        if (popup.Child is not { Width: 0, Height: 0 } || popup.Child.GetVisualRoot() is not WindowBase topLevel)
        {
            return;
        }

        PlatformServices.WindowPlatformService.SetWindowFeature(topLevel, WindowFeatures.Transparent, true);
        topLevel.TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        topLevel.Background = Brushes.Transparent;
    }

    private static void CurrentDomainOnProcessExit(object? sender, EventArgs e)
    {
        if (IsCrashed)
        {
            return;
        }

        try
        {
            var startupCountFilePath = Path.Combine(CommonDirectories.AppRootFolderPath, ".startup-count");
            if (File.Exists(startupCountFilePath))
            {
                File.Delete(startupCountFilePath);
            }
        }
        catch (Exception exception)
        {
            // ignored
        }
    }

    private void TaskSchedulerOnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        Dispatcher.UIThread.Invoke(() =>
        {
            ProcessUnhandledException(e.Exception);
        });
    }

    public static ApplicationCommand ApplicationCommand
    {
        get;
        set;
    } = new();

    public Settings Settings { get; set; } = new();

    private void App_OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // COMException: UCEERR_RENDERTHREADFAILURE (0x88980406)
        if (e.Exception is COMException comException && (uint)comException.HResult == 0x88980406)
        {
            ProcessWpfCriticalException(e.Exception);
            return;
        }
        try
        {
            ProcessUnhandledException(e.Exception);
        }
        catch
        {
            ProcessWpfCriticalException(e.Exception);
        }
        e.Handled = true;
    }

    private void ProcessWpfCriticalException(Exception ex)
    {
        Avalonia.Threading.Dispatcher.UIThread.ShutdownFinished += (_, _) =>
        {
            DiagnosticService.ProcessCriticalException(ex);
        };
        Stop();
    }

    internal async void ProcessUnhandledException(Exception e, bool critical=false)
    {
        if (EmbeddedOptions is not null)
        {
            // The host owns error reporting and process lifetime. A standalone
            // recovery dialog here hides startup failures from the embedding host.
            Logger?.LogCritical(e, "Embedded ClassIsland failed");
            EmbeddedFailure?.Invoke(this, e);
            Stop();
            return;
        }
#if DEBUG
        // if (e.GetType() == typeof(ResourceReferenceKeyNotFoundException))
        // {
        //     return;
        // }
#endif
        Logger?.LogCritical(e, "发生严重错误");
        IsCrashed = true;
        var safe = _isCriticalSafeModeEnabled && (!(IAppHost.TryGetService<IWindowRuleService>()?.IsForegroundWindowClassIsland() ?? false));

        //Settings.DiagnosticCrashCount++;
        //Settings.DiagnosticLastCrashTime = DateTime.Now;

        if (!critical)  // 全局未捕获的异常应该由 SentrySdk 自行捕获。
        {
            SentrySdk.CaptureException(e, scope =>
            {
                scope.Level = SentryLevel.Fatal;
            });
        }

        var plugins = DiagnosticService.GetPluginsByStacktrace(e);
        var disabled = DiagnosticService.DisableCorruptPlugins(plugins);
        var managementService = IAppHost.TryGetService<IManagementService>();
        if (managementService is IManagementService { IsManagementEnabled: true, Connection: ManagementServerConnection connection })
        {
            connection.LogAuditEvent(AuditEvents.AppCrashed, new AppCrashed()
            {
                Stacktrace = e.ToString()
            });
        }
        if (!safe)
        {
            var traceId = SentrySdk.GetTraceHeader()?.TraceId;
            var crashInfo = e.ToString();
            if (plugins.Count > 0)
            {
                var pluginsWarning = "此问题可能由以下插件引起，请在向 ClassIsland 开发者反馈问题前先向以下插件的开发者反馈此问题："+Environment.NewLine
                                     + string.Join(Environment.NewLine, plugins.Select(x => $"- {x.Manifest.Name} [{x.Manifest.Id},{x.Manifest.Version}]"))
                                     + (disabled
                                         ? Environment.NewLine+"以上异常插件已自动禁用，重启应用后生效。您可以在排除问题后前往【应用设置】->【插件】中重新启用这些插件，或在【应用设置】->【基本】中调整是否自动禁用异常插件。"
                                         : "")
                    +Environment.NewLine+ "================================"+Environment.NewLine;
                crashInfo = pluginsWarning + crashInfo;
            }
            if (traceId != null)
            {
                var traceInfo = $"""
                                 在向开发者提交问题时请保留以下信息：
                                 TraceID: {traceId}
                                 ================================

                                 """;
                crashInfo = traceInfo + crashInfo;
            }
            CrashWindow = new CrashWindow()
            {
                CrashInfo = crashInfo,
                AllowIgnore = _isStartedCompleted && !critical,
                IsCritical = critical
            };
            await CrashWindow.ShowDialog(GetRootWindow());
            return;
        }

        switch (Settings.CriticalSafeModeMethod)
        {
            case 2 when critical:
            case 3 when critical:
            case 0:
                Logger?.LogInformation("因教学安全模式设定，应用将自动退出");
                Stop();
                break;
            case 1:
                Logger?.LogInformation("因教学安全模式设定，应用将自动静默重启");
                Restart(["-q", "-m"]);
                break;
            case 2:
                Logger?.LogInformation("因教学安全模式设定，应用将忽略异常并显示一条通知");
                try
                {
                    await PlatformServices.DesktopToastService.ShowToastAsync("崩溃报告", $"ClassIsland 发生了一个无法处理的错误：{e.Message}");
                }
                catch (Exception exception)
                {
                    Logger?.LogError(exception, "显示通知失败");
                }
                break;
            case 3:
                Logger?.LogInformation("因教学安全模式设定，应用将直接忽略异常");
                break;
            default:
                Logger?.LogWarning("无效的教学安全模式设置：{}", Settings.CriticalSafeModeMethod);
                break;
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IControlledApplicationLifetime lifetime)
        {
            lifetime.Startup += DesktopLifetimeOnStartup;
        }

        if (Design.IsDesignMode)
        {
            return;
        }
        if (bool.TryParse(GlobalStorageService.GetValue("UseNativeTitlebar"), out var b))
        {
            IThemeService.UseNativeTitlebar = b;
        }
        else
        {
            IThemeService.UseNativeTitlebar = !System.OperatingSystem.IsWindows() 
                                              || AvaloniaUnsafeAccessorHelpers.GetActiveWin32CompositionMode() 
                                                    != Win32CompositionMode.WinUIComposition;
        }
    }

    private async void DesktopLifetimeOnStartup(object? sender, ControlledApplicationLifetimeStartupEventArgs e)
    {
        try
        {
            await StartSessionAsync();
        }
        catch (Exception exception)
        {
            // An async void handler would otherwise fail the whole embedded host process.
            EmbeddedFailure?.Invoke(this, exception);
            if (EmbeddedOptions is null) throw;
        }
    }

    public async Task ResumeEmbeddedAsync()
    {
        if (EmbeddedOptions is null)
            throw new InvalidOperationException("Only an embedded application can resume a service session.");
        if (!_embeddedSessionSuspended)
            return;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler handler = (_, _) => started.TrySetResult();
        EmbeddedStarted += handler;
        _embeddedSessionSuspended = false;
        try
        {
            await StartSessionAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            EmbeddedStarted -= handler;
        }
    }

    public async Task StartSessionAsync()
    {
        CreatePhonyRootWindow();
        PlatformServices.WindowPlatformService.SetWindowFeature(PhonyRootWindow, WindowFeatures.ToolWindow | WindowFeatures.SkipManagement | WindowFeatures.Transparent, true);
        if (!_embeddedPlatformInitialized)
        {
            Initialized?.Invoke(this, EventArgs.Empty);
            _embeddedPlatformInitialized = true;
        }
        var transaction = SentrySdk.StartTransaction(
            "startup",
            "startup"
        );
        SentrySdk.ConfigureScope(s => s.Transaction = transaction);
        var spanPreInit = transaction.StartChild("startup-init");
        AppBase.CurrentLifetime = ClassIsland.Core.Enums.ApplicationLifetime.Initializing;
        if (!_embeddedLifecycleBaselineCaptured)
            Dispatcher.UIThread.UnhandledException += App_OnDispatcherUnhandledException;
        MyWindow.ShowOssWatermark = ApplicationCommand.ShowOssWatermark;
        //DependencyPropertyHelper.ForceOverwriteDependencyPropertyDefaultValue(FrameworkElement.FocusVisualStyleProperty,
        //    Resources[SystemParameters.FocusVisualStyleKey]);

        //ConsoleService.InitializeConsole();
        DiagnosticService.BeginStartup();
        ConsoleService.InitializeConsole();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        
        
        Thread.CurrentThread.CurrentUICulture = new CultureInfo("zh-CN");
        Thread.CurrentThread.CurrentCulture = new CultureInfo("zh-CN");

        // These checks own a standalone process and may terminate it. The
        // embedding host owns the process and supplies an isolated data root.
        if (EmbeddedOptions is null)
        {
        // 检测Mutex
        if (!IsMutexCreateNew && !Design.IsDesignMode)
        {
            if (!ApplicationCommand.WaitMutex)
            {
                spanPreInit.Finish();
                transaction.Finish();
                
                if (ApplicationCommand.Autostartup)
                {
                    // 自启动模式，直接退出
                    Environment.Exit(0);
                    return;
                }
                
                await ProcessInstanceExisted();
                Environment.Exit(0);
                return;
            }
        }

        // 检测临时目录
        if (Environment.CurrentDirectory.Contains(Path.GetTempPath()))
        {
            await CommonTaskDialogs.ShowDialog("检测到应用正在临时目录下运行", "ClassIsland正在临时目录下运行，应用设置、课表等数据很可能无法保存，或在应用退出后被自动删除。在使用本应用前，请务必将本应用解压到一个适合的位置。");
            Environment.Exit(0);
            return;
        }

        // 检测桌面文件夹
        if (Environment.CurrentDirectory == Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) && !Settings.IsWelcomeWindowShowed)
        {
            var r = await CommonTaskDialogs.ShowDialog("检测到正在桌面上运行", "ClassIsland正在桌面上运行，应用设置、课表等数据将会直接存放到桌面上。在使用本应用前，请将本应用移动到一个单独的文件夹中。");
            if (r == (object)true)
            {
                Environment.Exit(0);
                return;
            }
        }

        // 检测目录是否可以访问
        try
        {
            var testWritePath = Path.Combine(CommonDirectories.AppRootFolderPath, "./.test-write");
            await File.WriteAllTextAsync(testWritePath, "");
            File.Delete(testWritePath);
        }
        catch (Exception ex)
        {
            await CommonTaskDialogs.ShowDialog("目录权限错误", $"ClassIsland无法写入当前目录：{ex.Message}"+Environment.NewLine+Environment.NewLine+"请将本软件解压到一个合适的位置后再运行。");
            Environment.Exit(0);
            return;
        }
        }

        var startupCountFilePath = Path.Combine(CommonDirectories.AppRootFolderPath, ".startup-count");
        var startupCount = File.Exists(startupCountFilePath)
            ? (int.TryParse(await File.ReadAllTextAsync(startupCountFilePath), out var count) ? count + 1 : 1)
            : 1;
        if (EmbeddedOptions is null && startupCount >= 5 && ApplicationCommand is { Recovery: false, Quiet: false })
        {
            Logger?.LogDebug("应用多次启动失败。startupCount={startupCount}",startupCount);
            var dialog = new TaskDialog()
            {
                Title = "进入恢复模式",
                Content = "ClassIsland 多次启动失败，您需要进入恢复模式以尝试修复 ClassIsland 吗？",
                XamlRoot = GetRootWindow(),
                Buttons =
                [
                    new TaskDialogButton("取消", false),
                    new TaskDialogButton("进入恢复模式", true)
                    {
                        IsDefault = true
                    }
                ],
            };
            var r = await dialog.ShowAsync();
            if (Equals(r, true))
            {
                ApplicationCommand.Recovery = true;
            }
        }
        // 恢复模式
        // 嵌入宿主重启后同样要能进入恢复模式（StorageSettingsPage 的“恢复备份”依赖它）。
        if (ApplicationCommand.Recovery)
        {
            Logger?.LogInformation("进入恢复模式");
            if (File.Exists(startupCountFilePath))
            {
                File.Delete(startupCountFilePath);
            }
            
            var recoveryWindow = new RecoveryWindow();
            if (EmbeddedOptions is not null)
            {
                _embeddedRecoveryWindowOpen = true;
            }
            recoveryWindow.Show();
            // 只消费一次：恢复模式入口已经弹出。后续若再次 StartSessionAsync，不能重复弹它。
            ApplicationCommand.Recovery = false;
            transaction.Finish();
            return;
        }


        if (EmbeddedOptions is null)
        {
            await File.WriteAllTextAsync(startupCountFilePath, startupCount.ToString());
            AppDomain.CurrentDomain.ProcessExit += CurrentDomainOnProcessExit;
        }

        var spanProcessUpdate = spanPreInit.StartChild("startup-process-update");
        
        if (EmbeddedOptions is null && ApplicationCommand.UpdateDeleteTarget != null)
        {
            //MessageBox.Show($"Update DELETE {ApplicationCommand.UpdateDeleteTarget}");
            UpdateService.RemoveUpdateTemporary(ApplicationCommand.UpdateDeleteTarget);
        }
        spanProcessUpdate.Finish();

        FileFolderService.CreateFolders();
        try
        {
            var configRecovery = new ConfigGenerationStore(CommonDirectories.AppRootFolderPath).Recover();
            if (configRecovery.State == ConfigGenerationRecoveryState.Failed)
                throw new InvalidOperationException(configRecovery.Message ?? "配置文件代恢复失败。", configRecovery.Exception);
            if (configRecovery.State != ConfigGenerationRecoveryState.NothingToRecover)
                Logger?.LogWarning("配置代恢复 {}：{}", configRecovery.State, configRecovery.Message);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception recoveryException)
        {
            throw new InvalidOperationException("配置文件代恢复失败，已停止启动以保留现场。", recoveryException);
        }
        // Embedded mode has its own isolated data root, but queued packages are
        // still installed by ClassIsland itself on the next host startup.
        // The embedded process reuses plugin instances and registry descriptors
        // across managed service sessions. Apply queued plugin changes only when
        // building that catalog for the first time; later changes need host restart.
        if (EmbeddedOptions is null || _embeddedServiceDescriptors is null)
            PluginService.ProcessPluginsInstall();
        bool isSystemSpeechSystemExist = false;
        var spanHostBuilding = spanPreInit.StartChild("startup-host-building");

        IAppHost.Host = BuildServiceHost();
        if (EmbeddedOptions is not null)
            EmbeddedServiceGeneration++;
        if (EmbeddedOptions is not null && !_embeddedLifecycleBaselineCaptured)
        {
            _embeddedPersistentAppStarted = AppStarted;
            _embeddedPersistentAppStopping = AppStopping;
            _embeddedLifecycleBaselineCaptured = true;
        }
        AppBase.CurrentLifetime = ClassIsland.Core.Enums.ApplicationLifetime.StartingOffline;
        Logger = GetService<ILogger<App>>();
        Logger.LogInformation("ClassIsland {}", AppVersionLong);
        if (App.ApplicationCommand.Diagnostic)
        {
            var diagService = GetService<DiagnosticService>();
            Logger.LogInformation("诊断模式已启用!");
            Logger.LogDebug("{DiagnosticMessage}", diagService.GetDiagnosticInfo());
        }
        foreach (var plugin in PluginService.PluginLoadedStatus.Where(p => p.LoadStatus == PluginLoadStatus.Error))
        {
            Logger.LogWarning("插件加载失败:{PluginName}({PluginID},{PluginVersion}):{PluginLoadException}", plugin.Manifest.Name,plugin.Manifest.Id, plugin.Manifest.Version, plugin.Exception);
        }
        Logger.LogInformation(
            PluginService.PluginLoadedStatus.Any(p => p.LoadStatus == PluginLoadStatus.Loaded) ? "此次会话已加载插件:{loadedPlugin}" : "此次会话没有加载插件。",
            string.Join(",", PluginService.PluginLoadedStatus.Where(p => p.LoadStatus == PluginLoadStatus.Loaded).Select(p => $"{p.Manifest.Name}({p.Manifest.Id},{p.Manifest.Version})"))
        );
        var lifetime = IAppHost.GetService<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Register(() => Logger.LogInformation("App started."));
        lifetime.ApplicationStopping.Register(() =>
        {
            Logger.LogInformation("App stopping.");
            Stop();
        });
        lifetime.ApplicationStopped.Register(() => Logger.LogInformation("App stopped."));
        lifetime.ApplicationStopping.Register(Stop);
        if (ApplicationCommand.Verbose)
        {
            AppDomain.CurrentDomain.FirstChanceException += (o, args) => Logger.LogTrace(args.Exception, "发生内部异常");
            AppDomain.CurrentDomain.AssemblyLoad += (o, args) => Logger.LogTrace("加载程序集：{AssemblyFullName} ({AssemblyLocation})", args.LoadedAssembly.FullName, args.LoadedAssembly.Location);
        }
#if DEBUG
        MemoryProfiler.GetSnapshot("Host built");
#endif
        spanHostBuilding.Finish();
        spanPreInit.Finish();
        if (!string.IsNullOrWhiteSpace(ApplicationCommand.ImportV1) || !string.IsNullOrWhiteSpace(ApplicationCommand.ImportV2))
        {
            var dtWindow = new DataTransferWindow()
            {
                ImportName = "ClassIsland"
            };
            dtWindow.Show();
            var entries = int.TryParse(ApplicationCommand.ImportEntries, out var r) ? r : 0;
            if (!string.IsNullOrWhiteSpace(ApplicationCommand.ImportV1))
            {
                await dtWindow.PerformClassIslandImport(ApplicationCommand.ImportV1, (ImportEntries)entries);
            }
            else
            {
                await dtWindow.PerformClassIsland2Import(ApplicationCommand.ImportV2, (ImportEntries)entries);
            }
            return;
        }
        var spanLaunching = transaction.StartChild("startup-launching");
        var spanSetupMgmt = spanLaunching.StartChild("startup-setup-mgmt");
        var successSetupMgmt = EmbeddedOptions is not null || await GetService<IManagementService>().SetupManagement();
        spanSetupMgmt.Finish();
        if (!successSetupMgmt)
        {
            Stop();
            return;
        }
        var spanLoadingSettings = spanLaunching.StartChild("startup-loading-settings");
        await GetService<SettingsService>().LoadSettingsAsync();
        Settings = GetService<SettingsService>().Settings;
        Settings.IsSystemSpeechSystemExist = isSystemSpeechSystemExist;
        Settings.DiagnosticStartupCount++;

        // 记录MLE
        if (ApplicationCommand.PrevSessionMemoryKilled)
        {
            Settings.DiagnosticMemoryKillCount++;
            Settings.DiagnosticLastMemoryKillTime = DateTime.Now;
            #if !DEBUG
            Logger.LogWarning($"上次会话因MLE结束。MemoryKillCount={Settings.DiagnosticMemoryKillCount}");
            #endif
        }
        spanLoadingSettings.Finish();
        //OverrideFocusVisualStyle();

        CurrentLifetime = Core.Enums.ApplicationLifetime.StartingOnline;
        Logger.LogInformation("初始化应用。");
        if (EmbeddedOptions is null && Settings.IsSplashEnabled)
        {
            await GetService<ISplashService>().StartSplash();
        }

        // 提前初始化好音频服务，防止在其他地方出现重复初始化的问题
        IAppHost.GetService<IAudioService>();

        IThemeService.IsTransientDisabled = Settings.AnimationLevel < 1;
        IThemeService.IsWaitForTransientDisabled = Settings.IsWaitForTransientDisabled;
        IThemeService.AnimationLevel = Settings.AnimationLevel;
        GetService<ISplashService>().CurrentProgress = 30;
        GetService<ISplashService>().SetDetailedStatus("正在启动挂起检查服务");

        var spanStartHangService = spanLaunching.StartChild("startup-start-hang-service");
        GetService<IHangService>();
        spanStartHangService.Finish();

        GetService<ISplashService>().SetDetailedStatus("正在创建任务栏图标");
        var spanCreateTaskbarIcon = spanLaunching.StartChild("startup-create-taskbar-icon");

        if (EmbeddedOptions is null && !ApplicationCommand.Quiet)  // Standalone update must not restart ExusiAI.
        {
            GetService<ISplashService>().SetDetailedStatus("正在进行更新服务启动操作");
            var spanCheckUpdate = spanLaunching.StartChild("startup-process-update");
            var r = await GetService<UpdateService>().AppStartup();
            spanCheckUpdate.Finish();
            if (r)
            {
                await GetService<ISplashService>().EndSplash();
                return;
            }
        }
        GetService<ISplashService>().CurrentProgress = 45;

        GetService<ISplashService>().SetDetailedStatus("正在加载档案");
        await GetService<IProfileService>().LoadProfileAsync();
        GetService<IWeatherService>();
        GetService<IExactTimeService>();
        await GetService<IComponentsService>().LoadManagementConfig();
        
        if (ApplicationCommand.Diagnostic)
        {
            await GetService<DiagnosticService>().ExportDiagnosticData(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), $"ClassIsland_DiagnosticData_{DateTime.Now:yy-MMM-dd_HH-mm-ss}.zip"), false);
        }
        // _ = GetService<WallpaperPickingService>().GetWallpaperAsync();
        
        await IAppHost.Host.StartAsync();
        if (EmbeddedOptions is null)
            IAppHost.GetService<IPluginMarketService>().LoadPluginSource();
        
        if (EmbeddedOptions is null && (!Settings.IsWelcomeWindowShowed || ApplicationCommand.Refreshing || ApplicationCommand.Onboarding))
        {
            if (EmbeddedOptions is null && Settings.IsSplashEnabled)
            {
                await GetService<ISplashService>().EndSplash();
            }

            if (System.OperatingSystem.IsLinux() && GlobalStorageService.GetValue("IgnoreQtScaling") != "1")
            {
                var dialog = new TaskDialog()
                {
                    Title = "ClassIsland",
                    Header = "当前界面缩放是否正常？",
                    Content = "如果您发现当前界面缩放相对系统缩放过小，可点击【不正常】按钮使应用启用兼容缩放模式，以缓解在部分平台上的缩放异常的问题。",
                    XamlRoot = GetRootWindow(),
                    Buttons =
                    [
                        new TaskDialogButton("正常", false),
                        new TaskDialogButton("不正常", true)
                    ],
                };
                var r = await dialog.ShowAsync();
                if (Equals(r, true))
                {
                    GlobalStorageService.SetValue("IgnoreQtScaling", "1");
                    Restart();
                    return;
                }
            }
            var w = IAppHost.GetService<WelcomeWindow>();
            if (ApplicationCommand.Refreshing)
            {
                w.SetWelcomeExperience(true, ApplicationCommand.Onboarding, true);
            }
            await w.ShowDialog(PhonyRootWindow);
            if (w is { IsOnboarding: true, ViewModel.IsManuallyRestarted: false })
            {
                if (!w.ViewModel.IsWizardCompleted)
                {
                    Stop();
                }
                else
                {
                    Settings.IsWelcomeWindowShowed = true;
                    Restart();
                }
                return;
            }

            if (w.ViewModel.IsManuallyRestarted)
            {
                return;
            }
        }

        // 如果不是开发构建, 则自动重置部分可能影响使用的调试选项
        #if !DEBUG
        Settings.IsMainWindowDebugEnabled = false;
        #endif
        
        var spanLoadMainWindow = spanLaunching.StartChild("span-loading-mainWindow");
        Logger.LogInformation("正在初始化MainWindow。");
        GetService<ISplashService>().SetDetailedStatus("正在启动主界面所需的服务");
        GetService<ISplashService>().CurrentProgress = 55;
#if DEBUG
        MemoryProfiler.GetSnapshot("Pre MainWindow init");
#endif
        var mw = GetService<MainWindow>();
        MainWindow = mw;
        if (EmbeddedOptions is not null)
        {
            Settings.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(Settings.IsMainWindowVisible))
                    EmbeddedVisibilityChanged?.Invoke(this, EventArgs.Empty);
            };
            mw.PropertyChanged += (_, change) =>
            {
                if (change.Property == Window.IsVisibleProperty)
                    EmbeddedVisibilityChanged?.Invoke(this, EventArgs.Empty);
            };
        }
        mw.StartupCompleted += (o, args) =>
        {
            if (EmbeddedOptions is { StartHidden: true })
            {
                mw.Hide();
                if (mw.Content is Control content) content.Opacity = 1;
            }
            GetService<ISplashService>().CurrentProgress = 98;
            GetService<ISplashService>().SetDetailedStatus("正在进行启动后操作");
            // 由于在应用启动时调用 WMI 会导致无法使用触摸，故在应用启动完成后再获取设备统计信息。
            // https://github.com/dotnet/wpf/issues/9752
            if (IsSentryEnabled)
            {
                DiagnosticService.GetDeviceInfo(out var name, out var vendor);
                SentrySdk.ConfigureScope(s =>
                {
                    s.SetTag("deviceDesktop.name", name);
                    s.SetTag("deviceDesktop.vendor", vendor);
                });
            }
            AppStarted?.Invoke(this, EventArgs.Empty);
            EmbeddedStarted?.Invoke(this, EventArgs.Empty);
            if (EmbeddedOptions is null)
            {
                GetService<IIpcService>().IpcProvider.StartServer();
                GetService<IIpcService>().JsonRoutedProvider.StartServer();
            }
            spanLoadMainWindow.Finish();
            transaction.Finish();
            SentrySdk.ConfigureScope(s => s.Transaction = null);
            GetService<IAutomationService>();
            GetService<IRulesetService>().NotifyStatusChanged();
            File.Delete(startupCountFilePath);
            if (EmbeddedOptions is null && ConfigureFileHelper.Errors.FirstOrDefault(x => x.Critical) != null)
            {
                PlatformServices.DesktopToastService.ShowToastAsync("配置文件损坏", "ClassIsland 部分配置文件已损坏且无法加载，这些配置文件已恢复至默认值。点击此消息以查看详细信息和从过往备份中恢复配置文件。", () => GetService<IUriNavigationService>().NavigateWrapped(new Uri("classisland://app/config-errors")));
            }
            if (EmbeddedOptions is null && Settings.CorruptPluginsDisabledLastSession)
            {
                Settings.CorruptPluginsDisabledLastSession = false;
                var content = new DesktopToastContent()
                {
                    Title = "已自动禁用异常插件",
                    Body = "ClassIsland 已自动禁用导致上次崩溃的插件。您可以在排除问题后前往【应用设置】->【插件】中重新启用这些插件，或在【应用设置】->【基本】中调整是否自动禁用异常插件。",
                    Buttons =
                    {
                        {
                            "打开插件设置",
                            () => GetService<IUriNavigationService>()
                                .NavigateWrapped(new Uri("classisland://app/settings/classisland.plugins"))
                        },
                        {
                            "管理异常插件行为",
                            () => GetService<IUriNavigationService>()
                                .NavigateWrapped(new Uri("classisland://app/settings/general"))
                        }
                    }
                };
                content.Activated += (_, _) => GetService<IUriNavigationService>()
                    .NavigateWrapped(new Uri("classisland://app/settings/classisland.plugins"));
                PlatformServices.DesktopToastService.ShowToastAsync(content);
            }

            if (EmbeddedOptions is null && Settings.IsSplashEnabled)
            {
                App.GetService<ISplashService>().EndSplash();
            }
            if (IAppHost.TryGetService<IManagementService>() is IManagementService { IsManagementEnabled: true, Connection: ManagementServerConnection connection })
            {
                connection.LogAuditEvent(AuditEvents.AppStarted, new Empty());
            }
            _isStartedCompleted = true;
            AppBase.CurrentLifetime = ClassIsland.Core.Enums.ApplicationLifetime.Running;
            if (ApplicationCommand.ImportComplete)
            {
                var dtWindow = new DataTransferWindow()
                {
                    ImportName = "ClassIsland"
                };
                dtWindow.Show();
                dtWindow.ImportComplete(ApplicationCommand.ImportV1Complete);
            }
        };
#if DEBUG
        MemoryProfiler.GetSnapshot("Pre MainWindow show");
#endif
        GetService<ISplashService>().CurrentProgress = 80;
        GetService<ISplashService>().SetDetailedStatus("正在初始化主界面（步骤 2/2）");
        if (!Design.IsDesignMode)
        {
            if (EmbeddedOptions is { StartHidden: true })
            {
                Settings.IsMainWindowVisible = false;
                mw.ShowActivated = false;
                // Window.Opacity changes Win32 layered-window styles and can
                // invalidate ANGLE's EGL surface. Suppress only the visual tree.
                if (mw.Content is Control content) content.Opacity = 0;
            }
            mw.Show();
        }
        GetService<IWindowRuleService>();
        GetService<SignalTriggerHandlerService>();

        // 注册uri导航
        var uriNavigationService = GetService<IUriNavigationService>();
        uriNavigationService.HandleAppNavigation("test", args => _ = CommonTaskDialogs.ShowDialog("测试导航", $"{args.Uri}"));
        uriNavigationService.HandleAppNavigation("settings", args => GetService<SettingsWindowNew>().OpenUri(args.Uri));
        uriNavigationService.HandleAppNavigation("profile", args => GetService<MainWindow>().OpenProfileSettingsWindow(args.Uri));
        uriNavigationService.HandleAppNavigation("helps", args => uriNavigationService.Navigate(new Uri("https://docs.classisland.tech/app/")));
        // uriNavigationService.HandleAppNavigation("profile/import-excel", args => GetService<ExcelImportWindow>().Show());
        // uriNavigationService.HandleAppNavigation("config-errors", args => GetService<ConfigErrorsWindow>().ShowDialog());

        GetService<IIpcService>().IpcProvider.CreateIpcJoint<IFooService>(new FooService());
        try
        {
            await App.GetService<FileFolderService>().ProcessAutoBackupAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "无法创建自动备份。");
        }

        if (EmbeddedOptions is null && ApplicationCommand.UpdateDeleteTarget != null)
        {
            GetService<SettingsService>().Settings.LastUpdateStatus = UpdateStatus.UpToDate;
            var content = new DesktopToastContent()
            {
                Title = "更新完成。",
                Body = $"应用已更新到版本{AppVersion}。",
                Buttons =
                {
                    {
                        "查看更新日志",
                        () => uriNavigationService.NavigateWrapped(new Uri("classisland://app/settings/update"))
                    }
                }
            };
            content.Activated += (_, _) =>
                uriNavigationService.NavigateWrapped(new Uri("classisland://app/settings/update"));
            await PlatformServices.DesktopToastService.ShowToastAsync(content);
        }
        
        var needsStop = await IAppHost.GetService<IRefreshingService>().Initialize();
        if (needsStop)
        {
            Stop();
            return;
        }
    }

    private IHost BuildServiceHost()
    {
        var builder = Microsoft.Extensions.Hosting.Host
            .CreateDefaultBuilder()
            .UseContentRoot(EmbeddedOptions?.PackageDirectory ?? AppContext.BaseDirectory);
        if (EmbeddedOptions is not null)
        {
            // The default builder writes errors to the Windows event log, which a
            // non-elevated embedded host cannot do; ClassIsland adds its own providers.
            builder.ConfigureLogging(logging => logging.ClearProviders());
        }
        if (EmbeddedOptions is null)
            return builder.ConfigureServices(ConfigureServices).Build();

        return builder.ConfigureServices((context, services) =>
        {
            if (_embeddedServiceDescriptors is null)
            {
                var firstAppDescriptor = services.Count;
                ConfigureServices(context, services);
                _embeddedServiceDescriptors = services.Skip(firstAppDescriptor).ToArray();
                return;
            }
            foreach (var descriptor in _embeddedServiceDescriptors)
                services.Add(descriptor);
        }).Build();
    }

    private void CreatePhonyRootWindow()
    {
        PhonyRootWindow = new Window()
        {
            Width = 1,
            Height = 1,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowActivated = false,
            SystemDecorations = SystemDecorations.None,
            ShowInTaskbar = false,
            Background = Brushes.Transparent,
            TransparencyLevelHint = [ WindowTransparencyLevel.Transparent ],
            Title = "PhonyRootWindow"
        };
        PhonyRootWindow.Closing += (sender, args) =>
        {
            if (args.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
            {
                return;
            }
            args.Cancel = true;
        };
        PhonyRootWindow.Show();
    }


    private ISpeechService GetSpeechService(IServiceProvider provider)
    {
        try
        {
            var service = IAppHost.Host?.Services.GetKeyedService<ISpeechService>(Settings.SelectedSpeechProvider);
            if (service == null)
            {
                throw new InvalidOperationException($"语音提供方 {Settings.SelectedSpeechProvider} 未注册");
            }
            return service;
        }
        catch (Exception e)
        {
            Logger?.LogError(e, "无法初始化语音提供方 {}", Settings.SelectedSpeechProvider);
        }
        return new BlankSpeechService();

    }

    // private void UriNavigationCommandExecuted(object sender, ExecutedRoutedEventArgs e)
    // {
    //     var uri = "";
    //     if (e.Parameter is string uriRaw)
    //     {
    //         uri = uriRaw;
    //     }
    //
    //     //if (sender is Hyperlink hyperlink)
    //     //{
    //     //    uri = hyperlink.GetHref();
    //     //}
    //     try
    //     {
    //         IAppHost.GetService<IUriNavigationService>().NavigateWrapped(new Uri(uri));
    //     }
    //     catch (Exception ex)
    //     {
    //         Logger?.LogError(ex, "无法导航到 {}", uri);
    //         CommonDialog.ShowError($"无法导航到 {uri}：{ex.Message}");
    //     }
    // }

    private async Task ProcessInstanceExisted()
    {
        var dialog = new TaskDialog()
        {
            Title = "ClassIsland 已在运行",
            Content = "ClassIsland 已经启动，请通过任务栏托盘图标进行设置等操作。" +Environment.NewLine+Environment.NewLine+
                      "如果您无法看到主界面，可能是因为您在托盘图标菜单中选择了【隐藏主界面】，或者有隐藏主界面的规则或行动正在生效。",
            XamlRoot = GetRootWindow(),
            Buttons =
            [
                new TaskDialogButton("取消", false)
            ],
            Commands =
            [
                new TaskDialogCommand()
                {
                    DialogResult = true,
                    ClosesOnInvoked = true,
                    Text = "重启当前实例",
                    Description = "结束正在运行的 ClassIsland 实例，然后再次启动本实例。",
                    IconSource = new FluentIconSource("\ue0bd"),
                }
            ]
        };
        var r = await dialog.ShowAsync();
        if (!Equals(r, true))
        {
            return;
        }
        try
        {
            var proc = Process.GetProcessesByName(System.OperatingSystem.IsWindows()
                ? Path.GetFileNameWithoutExtension(Environment.ProcessPath)
                : Environment.ProcessPath?.Replace(".dll", ""))
                .Where(x=>x.Id != Environment.ProcessId);
            foreach (var i in proc)
            {
                i.Kill(true);
            }

            Process.Start(new ProcessStartInfo(Environment.ProcessPath ?? "")
            {
                ArgumentList = { "-m" }
            });
        }
        catch (Exception e)
        {
            await CommonTaskDialogs.ShowDialog("重启失败", "无法重新启动应用，可能当前运行的实例正在以管理员身份运行。请使用任务管理器终止正在运行的实例，然后再试一次。"+Environment.NewLine+Environment.NewLine+$"{e.Message}");
        }
    }

    public static void ReleaseLock()
    {
        var app = (App)Application.Current!;
        app.Mutex?.ReleaseMutex();
    }

    /// <summary>
    /// 停止主应用程序并进行必要的清理。
    /// </summary>
    public override void Stop()
    {
        if (EmbeddedOptions is not null)
        {
            // 嵌入时进程和 Avalonia 生命周期归 ExusiAI 宿主所有。上游页面里的“退出”
            // （例如 RefreshingSettingsPage）绝不能把整个宿主一起关掉；真正的退出由
            // 宿主自己的托盘/关闭流程负责，ClassIsland 只有 Restart 会走宿主重启。
            Logger?.LogWarning("Ignored ClassIsland.App.Stop() in embedded mode; the host owns the process lifetime.");
            return;
        }

        if (CurrentLifetime == ClassIsland.Core.Enums.ApplicationLifetime.Stopping)
        {
            return;
        }
        _ = Dispatcher.UIThread.InvokeAsync<Task>(() => StopSessionAsync(shutdownAvalonia: true));
    }

    public async Task SuspendEmbeddedAsync()
    {
        if (EmbeddedOptions is null)
            throw new InvalidOperationException("Only an embedded application can suspend its service session.");
        if (_embeddedSessionSuspended)
            return;
        if (CurrentLifetime >= ClassIsland.Core.Enums.ApplicationLifetime.StartingOnline && CurrentLifetime != ClassIsland.Core.Enums.ApplicationLifetime.Stopping)
        {
            // 可撤销预存：失败直接抛给宿主，生命周期、页面、计时器和服务都保持可重试；成功则持有写入冻结，
            // 随后的 StopSessionAsync 接续这份冻结，不再次提交同一代。
            await SaveEmbeddedStateForRestartAsync(CancellationToken.None).ConfigureAwait(true);
        }
        await StopSessionAsync(shutdownAvalonia: false);
    }

    /// <summary>
    /// 宿主重启的预提交：按严格挂起的同一顺序保存运行中会话的状态，但保持生命周期、服务、
    /// 计时器和窗口全部可用。任何一部分保存失败都会汇总抛给宿主，此时申请者可取消继任
    /// 进程并继续使用当前应用；全部成功后才允许宿主发出不可回滚的提交回执。
    /// </summary>
    public void SaveEmbeddedStateForRestart()
    {
        if (_embeddedAsyncStateSaveActive)
            throw new InvalidOperationException("异步整代保存正在进行；不能并行提交另一代。");
        if (EmbeddedOptions is null)
            throw new InvalidOperationException("Only an embedded application can save restart state.");
        if (CurrentLifetime == ClassIsland.Core.Enums.ApplicationLifetime.Stopping)
            throw new InvalidOperationException("The embedded session is already stopping and cannot accept a restart save.");
        if (_embeddedSessionSuspended || CurrentLifetime < ClassIsland.Core.Enums.ApplicationLifetime.StartingOnline)
            return;
        // 已经由停机准备确认并冻结的同一代快照直接复用，不能在挂起/退出时再次提交。
        if (_embeddedConfigWriteFreeze is not null)
            return;

        ReleaseEmbeddedStateAfterCancelledRestartSave();
        var freeze = SaveEmbeddedStateCore("重启前", out var errors);
        if (errors.Count > 0 || freeze is null)
        {
            freeze?.Dispose();
            if (errors.Count == 0)
                errors.Add(new InvalidOperationException("重启前保存 ClassIsland 状态失败：没有可保存的配置。"));
            throw new AggregateException("重启前严格保存 ClassIsland 状态失败。", errors);
        }
        _embeddedConfigWriteFreeze = freeze;
    }

    /// <summary>
    /// 可等待的整代预存：UI 上下文只采集四项快照，写冻结等待与正式原子提交让出 UI 线程。
    /// 等待期间任何同步预存/停止都明确失败，不能并行提交；取消只撤销尚未成功取得许可的本次登记。
    /// </summary>
    public async Task SaveEmbeddedStateForRestartAsync(CancellationToken cancellationToken)
    {
        if (EmbeddedOptions is null)
            throw new InvalidOperationException("Only an embedded application can save restart state.");
        if (CurrentLifetime == ClassIsland.Core.Enums.ApplicationLifetime.Stopping)
            throw new InvalidOperationException("The embedded session is already stopping and cannot accept a restart save.");
        if (_embeddedSessionSuspended || CurrentLifetime < ClassIsland.Core.Enums.ApplicationLifetime.StartingOnline)
            return;
        if (_embeddedConfigWriteFreeze is not null)
            return;
        if (_embeddedAsyncStateSaveActive)
            throw new InvalidOperationException("另一轮异步整代保存尚未完成，不能重复提交。");
        _embeddedAsyncStateSaveActive = true;
        try
        {
            ReleaseEmbeddedStateAfterCancelledRestartSave();
            var (freeze, errors) = await SaveEmbeddedStateCoreAsync("重启前", cancellationToken).ConfigureAwait(true);
            if (errors.Count > 0 || freeze is null)
            {
                freeze?.Dispose();
                if (errors.Count == 0) errors.Add(new InvalidOperationException("重启前保存 ClassIsland 状态失败：没有可保存的配置。"));
                throw new AggregateException("重启前严格保存 ClassIsland 状态失败。", errors);
            }
            _embeddedConfigWriteFreeze = freeze;
        }
        finally { _embeddedAsyncStateSaveActive = false; }
    }

    private async Task<(IDisposable? Freeze, List<Exception> Errors)> SaveEmbeddedStateCoreAsync(
        string prefix, CancellationToken cancellationToken)
    {
        var errors = new List<Exception>();
        var host = IAppHost.Host;
        if (host is null)
        {
            errors.Add(new InvalidOperationException(prefix + "保存失败：ClassIsland 服务容器不可用。"));
            return (null, errors);
        }
        var settings = host.Services.GetService<SettingsService>();
        var automation = host.Services.GetService<IAutomationService>() as AutomationService;
        var profile = host.Services.GetService<IProfileService>() as ProfileService;
        var components = host.Services.GetService<IComponentsService>() as ComponentsService;
        var targets = new List<(string Part, Func<string> GetPath, Func<byte[]?> Snapshot)>();
        if (settings is not null) targets.Add(("应用设置", () => settings.ConfigFilePath, () => settings.CreateConfigSnapshot()));
        else errors.Add(new InvalidOperationException(prefix + "保存 应用设置 失败：SettingsService 不可用。"));
        if (automation is not null) targets.Add(("自动化", () => automation.ConfigFilePath, () => automation.CreateConfigSnapshot()));
        else errors.Add(new InvalidOperationException(prefix + "保存 自动化 失败：AutomationService 不可用。"));
        if (profile is not null) targets.Add(("档案", () => profile.ConfigFilePath, () => profile.CreateConfigSnapshot()));
        else errors.Add(new InvalidOperationException(prefix + "保存 档案 失败：ProfileService 不可用。"));
        if (components is not null) targets.Add(("组件", () => components.ConfigFilePath, () => components.CreateConfigSnapshot()));
        else errors.Add(new InvalidOperationException(prefix + "保存 组件 失败：ComponentsService 不可用。"));
        if (errors.Count > 0) return (null, errors);

        var pathsByPart = new Dictionary<string, string>(StringComparer.Ordinal);
        var paths = new List<string>();
        foreach (var target in targets)
        {
            try { var path = target.GetPath(); pathsByPart[target.Part] = path; paths.Add(path); }
            catch (Exception exception) { errors.Add(new InvalidOperationException(prefix + "保存 " + target.Part + " 失败：" + exception.Message, exception)); }
        }
        if (errors.Count > 0) return (null, errors);

        IDisposable? freeze = null;
        try
        {
            freeze = await ConfigureFileHelper.FreezeWritesAsync(paths, cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            var files = new List<ConfigGenerationFile>();
            foreach (var target in targets)
            {
                try
                {
                    var content = target.Snapshot();
                    if (content is null) continue;
                    files.Add(new ConfigGenerationFile(pathsByPart[target.Part], content));
                }
                catch (Exception exception) { errors.Add(new InvalidOperationException(prefix + "保存 " + target.Part + " 失败：" + exception.Message, exception)); }
            }
            if (errors.Count > 0 || files.Count == 0)
            {
                if (errors.Count == 0) errors.Add(new InvalidOperationException(prefix + "保存 ClassIsland 状态失败：没有可保存的配置。"));
                return (null, errors);
            }
            var appRoot = CommonDirectories.AppRootFolderPath;
            var commitResult = await Task.Run(() => new ConfigGenerationStore(appRoot).Commit(files)).ConfigureAwait(true);
            if (!commitResult.Committed) throw new InvalidOperationException("整代提交未返回已提交结果。");
            if (commitResult.CleanupPending) Logger?.LogWarning("{Prefix}异步保存 ClassIsland 状态代已提交，但清理仍待重试：{Message}", prefix, commitResult.Message);
            var owned = freeze;
            freeze = null;
            return (owned, errors);
        }
        catch (Exception exception)
        {
            Logger?.LogError(exception, "{Prefix}异步保存 ClassIsland 状态代失败", prefix);
            errors.Add(new InvalidOperationException(prefix + "保存 ClassIsland 状态失败：" + exception.Message, exception));
            return (null, errors);
        }
        finally { freeze?.Dispose(); }
    }

    /// <summary>宿主在提交点前取消重启或 SignalCommit 失败时，解除预存成功后的写入冻结并恢复自动保存。</summary>
    public void ReleaseEmbeddedStateAfterCancelledRestartSave()
    {
        var freeze = Interlocked.Exchange(ref _embeddedConfigWriteFreeze, null);
        freeze?.Dispose();
    }

    /// <summary>
    /// 把四项可保存状态固定成一份整代快照并原子提交；成功后返回保持生效的写入冻结，
    /// 调用方释放冻结前这四项的自动保存不会覆盖已校验的新代。失败时已整代回滚（或保留恢复日志）。
    /// </summary>
    private IDisposable? SaveEmbeddedStateCore(string prefix, out List<Exception> errors)
    {
        errors = new List<Exception>();
        var host = IAppHost.Host;
        if (host is null)
        {
            errors.Add(new InvalidOperationException($"{prefix}保存失败：ClassIsland 服务容器不可用。"));
            return null;
        }

        try
        {
            var settings = host.Services.GetService<SettingsService>();
            var automation = host.Services.GetService<IAutomationService>() as AutomationService;
            var profile = host.Services.GetService<IProfileService>() as ProfileService;
            var components = host.Services.GetService<IComponentsService>() as ComponentsService;
            var targets = new List<(string Part, Func<string> GetPath, Func<byte[]?> Snapshot)>();
            if (settings is not null)
                targets.Add(("应用设置", () => settings.ConfigFilePath, () => settings.CreateConfigSnapshot()));
            else
                errors.Add(new InvalidOperationException($"{prefix}保存 应用设置 失败：SettingsService 不可用。"));
            if (automation is not null)
                targets.Add(("自动化", () => automation.ConfigFilePath, () => automation.CreateConfigSnapshot()));
            else
                errors.Add(new InvalidOperationException($"{prefix}保存 自动化 失败：AutomationService 不可用。"));
            if (profile is not null)
                targets.Add(("档案", () => profile.ConfigFilePath, () => profile.CreateConfigSnapshot()));
            else
                errors.Add(new InvalidOperationException($"{prefix}保存 档案 失败：ProfileService 不可用。"));
            if (components is not null)
                targets.Add(("组件", () => components.ConfigFilePath, () => components.CreateConfigSnapshot()));
            else
                errors.Add(new InvalidOperationException($"{prefix}保存 组件 失败：ComponentsService 不可用。"));
            if (errors.Count > 0)
                return null;

            var pathsByPart = new Dictionary<string, string>(StringComparer.Ordinal);
            var paths = new List<string>();
            foreach (var target in targets)
            {
                try
                {
                    var path = target.GetPath();
                    pathsByPart[target.Part] = path;
                    paths.Add(path);
                }
                catch (Exception exception)
                {
                    errors.Add(new InvalidOperationException($"{prefix}保存 {target.Part} 失败：{exception.Message}", exception));
                }
            }
            if (errors.Count > 0)
                return null;

            var freeze = ConfigureFileHelper.FreezeWrites(paths);
            var committed = false;
            try
            {
                var files = new List<ConfigGenerationFile>();
                foreach (var target in targets)
                {
                    try
                    {
                        var content = target.Snapshot();
                        if (content is null)
                            continue;
                        files.Add(new ConfigGenerationFile(pathsByPart[target.Part], content));
                    }
                    catch (Exception exception)
                    {
                        errors.Add(new InvalidOperationException($"{prefix}保存 {target.Part} 失败：{exception.Message}", exception));
                    }
                }
                if (errors.Count > 0)
                    return null;
                if (files.Count == 0)
                {
                    errors.Add(new InvalidOperationException($"{prefix}保存 ClassIsland 状态失败：没有可保存的配置。"));
                    return null;
                }

                var commitResult = new ConfigGenerationStore(CommonDirectories.AppRootFolderPath).Commit(files);
                if (!commitResult.Committed)
                    throw new InvalidOperationException("整代提交未返回已提交结果。");
                if (commitResult.CleanupPending)
                    Logger?.LogWarning("{Prefix}保存 ClassIsland 状态代已提交，但清理仍待重试：{Message}", prefix, commitResult.Message);
                committed = true;
                return freeze;
            }
            catch (Exception exception)
            {
                Logger?.LogError(exception, "{Prefix}保存 ClassIsland 状态代失败", prefix);
                errors.Add(new InvalidOperationException($"{prefix}保存 ClassIsland 状态失败：{exception.Message}", exception));
                return null;
            }
            finally
            {
                if (!committed)
                    freeze.Dispose();
            }
        }
        catch (Exception exception)
        {
            Logger?.LogError(exception, "{Prefix}保存 ClassIsland 状态时发生未知错误", prefix);
            errors.Add(new InvalidOperationException($"{prefix}保存 ClassIsland 状态失败：{exception.Message}", exception));
            return null;
        }
    }

    /// <summary>宿主只读判断会话当前是否已挂起，用于失败回滚时避免恢复用户原本关闭的会话。</summary>
    public bool IsEmbeddedSessionSuspended => _embeddedSessionSuspended;

    /// <summary>关闭嵌入恢复窗后继续正常启动服务会话，而不是走被嵌入模式忽略的上游 Stop。</summary>
    public async Task ResumeEmbeddedAfterRecoveryAsync()
    {
        if (EmbeddedOptions is null)
            throw new InvalidOperationException("Only an embedded application can leave recovery mode.");
        if (_embeddedHostShutdownRequested || !_embeddedRecoveryWindowOpen)
            return;
        _embeddedRecoveryWindowOpen = false;
        try
        {
            // Recovery 标记在进入恢复窗时已消费；再次启动不会重复弹出恢复窗。
            await StartSessionAsync();
        }
        catch (Exception exception)
        {
            Logger?.LogError(exception, "关闭嵌入恢复窗后启动会话失败");
            EmbeddedFailure?.Invoke(this, exception);
        }
    }

    /// <summary>宿主开始最终停机后，恢复窗关闭只是销毁窗口，绝不能重新启动已经停掉的会话。</summary>
    public void MarkEmbeddedHostShuttingDown() => _embeddedHostShutdownRequested = true;

    /// <summary>宿主确认系统注销/关机被取消且自身仍在运行后恢复恢复窗入口，避免留下一次性关机标记。</summary>
    public void ClearEmbeddedHostShutdownRequest() => _embeddedHostShutdownRequested = false;

    public async Task StopSessionAsync(bool shutdownAvalonia)
    {
        if (CurrentLifetime == ClassIsland.Core.Enums.ApplicationLifetime.Stopping)
            return;
        if (_embeddedAsyncStateSaveActive)
            throw new InvalidOperationException("异步整代预存尚未完成；不能并行拆除服务，现场保持原样，请等待该任务结束后重试。");

        var host = IAppHost.Host;
        var partial = CurrentLifetime < Core.Enums.ApplicationLifetime.StartingOnline;
        IDisposable? sessionConfigFreeze = null;

        // 关键保存必须在任何不可逆的 Stopping/拆服务之前完成。宿主停机准备阶段确认过的整代快照已持有写入冻结，
        // 这里直接接续该冻结，不再第二次提交；只有预先没有保存过才自行保存。
        if (!partial)
        {
            var existingFreeze = Interlocked.Exchange(ref _embeddedConfigWriteFreeze, null);
            if (existingFreeze is not null)
            {
                sessionConfigFreeze = existingFreeze;
            }
            else
            {
                // 两个StopSessionAsync入口都在UI上下文；无预先冻结时也走可等待整代保存，不在这里同步阻塞整段写入。
                var (saved, saveErrors) = await SaveEmbeddedStateCoreAsync("停止时", CancellationToken.None).ConfigureAwait(true);
                foreach (var saveError in saveErrors)
                    Logger?.LogError(saveError, "保存应用会话状态失败");
                if (saved is null || saveErrors.Count > 0)
                {
                    saved?.Dispose();
                    var failure = new InvalidOperationException("停止会话前未能确认 ClassIsland 状态已整代提交；服务、页面、计时器与修改均保持原样。",
                        saveErrors.Count == 0 ? null : new AggregateException("保存应用会话状态失败。", saveErrors));
                    Logger?.LogError(failure, "保存应用会话状态失败，已取消停止以免拆除仍可重试的服务");
                    if (!shutdownAvalonia) throw failure;
                    return;
                }
                sessionConfigFreeze = saved;
            }
        }

        CurrentLifetime = ClassIsland.Core.Enums.ApplicationLifetime.Stopping;
        Logger?.LogInformation(shutdownAvalonia ? "正在停止应用" : "正在挂起内嵌应用服务");
        Exception? lifecycleFailure = null;

        // 从此处开始才是不可逆提交。审计、外部事件订阅者、计时器停止互不连坐，也不得跳过已确认的保存。
        void RunNonCritical(string name, Action action)
        {
            try { action(); }
            catch (Exception exception) { Logger?.LogError(exception, name + "失败；关键配置已保存，继续清理"); }
        }

        void RaiseSubscribersIsolated(EventHandler? handlers, string name)
        {
            if (handlers is null) return;
            foreach (var single in handlers.GetInvocationList())
            {
                try { ((EventHandler)single)(this, EventArgs.Empty); }
                catch (Exception exception) { Logger?.LogError(exception, name + "的某个订阅者失败；已隔离并继续保存/清理"); }
            }
        }

        if (shutdownAvalonia)
            RaiseSubscribersIsolated(EmbeddedFinalStopping, nameof(EmbeddedFinalStopping));
        RunNonCritical("记录管理审计", () =>
        {
            if (IAppHost.TryGetService<IManagementService>() is { IsManagementEnabled: true, Connection: ManagementServerConnection connection })
                connection.LogAuditEvent(AuditEvents.AppExited, new Empty());
        });
        RaiseSubscribersIsolated(AppStopping, nameof(AppStopping));
        if (!partial)
            RunNonCritical("停止课表主计时器", () => host?.Services.GetService<ILessonsService>()?.StopMainTimer());

        try
        {
            if (host is not null)
                await host.StopAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception)
        {
            Logger?.LogError(exception, "停止应用服务时发生错误");
            lifecycleFailure = exception;
        }
        finally
        {
            if (!shutdownAvalonia)
            {
                foreach (var window in DesktopLifetime?.Windows.ToArray() ?? [])
                {
                    // The embedding host can keep its own shell windows alive; suspending the
                    // service session must not take the host process down with it.
                    if (EmbeddedOptions?.ShouldCloseForEmbeddedSession?.Invoke(window) == false)
                        continue;
                    try
                    {
                        AvaloniaUnsafeAccessorHelpers.CloseForEmbeddedSession(window);
                    }
                    catch (Exception exception)
                    {
                        Logger?.LogError(exception, "关闭内嵌应用窗口时发生错误");
                        lifecycleFailure ??= exception;
                    }
                }
            }
            try
            {
                host?.Dispose();
            }
            catch (Exception exception)
            {
                Logger?.LogError(exception, "释放应用服务时发生错误");
                lifecycleFailure ??= exception;
            }
            sessionConfigFreeze?.Dispose();
            if (ReferenceEquals(IAppHost.Host, host))
                IAppHost.Host = null;

            if (EmbeddedOptions is not null)
            {
                AppStarted = _embeddedPersistentAppStarted;
                AppStopping = _embeddedPersistentAppStopping;
                MainWindow = null;
                _isStartedCompleted = false;
            }

            if (shutdownAvalonia)
            {
                try
                {
                    if (PlatformServices.WindowPlatformService is IDisposable d)
                        d.Dispose();
                }
                catch (Exception exception)
                {
                    Logger?.LogError(exception, "释放窗口平台服务时发生错误");
                }
                try
                {
                    if (PlatformServices.DesktopToastService is IDisposable toastService)
                        toastService.Dispose();
                }
                catch (Exception exception)
                {
                    Logger?.LogError(exception, "释放桌面通知服务时发生错误");
                }
                DesktopLifetime?.Shutdown();
            }
            else
            {
                _embeddedSessionSuspended = true;
                CurrentLifetime = Core.Enums.ApplicationLifetime.None;
                if (lifecycleFailure is not null)
                    throw new InvalidOperationException("The embedded ClassIsland service session did not stop cleanly.", lifecycleFailure);
            }
        }
    }

    // 2.0 不再发布资源裁剪版本，此方法恒返回 false
    public override bool IsAssetsTrimmed() => false;
    public override event EventHandler? AppStarted;
    public override event EventHandler? AppStopping;
    public event EventHandler? EmbeddedStarted;
    public event EventHandler? EmbeddedFinalStopping;
    public event EventHandler? EmbeddedRestartRequested;
    /// <summary>最近一次嵌入模式 Restart() 请求的命令行参数，由宿主在事件里读取。</summary>
    public string[]? EmbeddedRestartArguments { get; private set; }

    public event EventHandler<Exception>? EmbeddedFailure;

    public event EventHandler? EmbeddedVisibilityChanged;

    public override void Restart(bool quiet=false)
    {
        if (quiet)
        {
            Restart(["-m", "-q"]);
        }
        else
        {
            Restart(["-m"]);
        }

    }

    public override void Restart(string[] parameters)
    {
        Restart(parameters, false);
    }
    
    public override void Restart(string[] parameters, bool restartToLauncher)
    {
        if (EmbeddedOptions is not null)
        {
            // 宿主拥有进程，需要自己完成安全退出、释放单实例 Mutex 并以这些参数重新拉起。
            EmbeddedRestartArguments = parameters;
            EmbeddedRestartRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        Stop();
        var path = Environment.ProcessPath;
        if (path == null)
            return;
        var replaced = path.Replace(".dll", PlatformExecutableExtension);
        var startInfo = new ProcessStartInfo(restartToLauncher ? ExecutingEntrance : replaced);
        foreach (var i in parameters)
        {
            startInfo.ArgumentList.Add(i);
        }
        Process.Start(startInfo);
    }

    private void NativeMenuItemOpenAbout_OnClick(object? sender, EventArgs e)
    {
        if (CurrentLifetime != Core.Enums.ApplicationLifetime.Running || !Settings.IsWelcomeWindowShowed)
        {
            return;
        }
        IAppHost.GetService<SettingsWindowNew>().Open("about");
    }

    private void NativeMenuItemExit_OnClick(object? sender, EventArgs e)
    {
        Stop();
    }
}
