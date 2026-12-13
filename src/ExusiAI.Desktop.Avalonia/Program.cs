using System;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using ClassIsland.Platform.Windows;
using ClassIsland.Platform.Windows.Services;
using ClassIsland.Platforms.Abstraction;
using ExusiAI.Infrastructure;

namespace ExusiAI.Desktop.Avalonia;

internal static class Program
{
    private static Mutex? instanceMutex;

    [STAThread]
    public static void Main(string[] args)
    {
        StartupTrace.Mark("main");
        instanceMutex = new Mutex(true, "ExusiAI.Desktop.Avalonia.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            return;
        }

        void Record(Exception exception)
        {
            foreach (var path in CrashLogPaths)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.AppendAllText(path, $"[{DateTime.Now:O}] {exception}{Environment.NewLine}{Environment.NewLine}");
                    return;
                }
                catch (Exception)
                {
                    // 换下一个位置；都写不了就放弃，避免掩盖原始异常。
                }
            }
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Record((Exception)e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => Record(e.Exception);

        try
        {
            // 高优先级启动只影响本进程，权限不足时保持默认，不影响启动流程。
            try
            {
                if (AppSettingsStore.Load().HighPriorityStartup)
                {
                    using var process = System.Diagnostics.Process.GetCurrentProcess();
                    process.PriorityClass = System.Diagnostics.ProcessPriorityClass.High;
                }
            }
            catch (Exception)
            {
            }

            StartupTrace.Mark("config");
            ActivatePlatforms();
            // AppEntry 的返回值会 new 出 ClassIsland 原版 App，不是宿主子类，
            // 因此这里只借用它的副作用（ApplicationCommand、GlobalStorageService、嵌入式初始化）；
            // 真正的 App 实例由 AppBuilder.Configure<App>() 构建，EmbeddedOptions 在 App.Initialize 里设置。
            _ = global::ClassIsland.Program.AppEntry(args, embedded: new global::ClassIsland.EmbeddedHostOptions(
                App.ResolveClassIslandDataDirectory(),
                AppContext.BaseDirectory));
            StartupTrace.Mark("classisland-entry");
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        catch (Exception exception)
        {
            Record(exception);
            throw;
        }

        GC.KeepAlive(instanceMutex);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = "Microsoft YaHei UI"
            })
            .With(new Win32PlatformOptions
            {
                CompositionMode = [Win32CompositionMode.WinUIComposition, Win32CompositionMode.RedirectionSurface]
            })
            .UsePlatformDetect();

    /// <summary>崩溃日志优先写 ExusiAI 数据目录；受限环境下该目录只读，退化到系统临时目录。</summary>
    private static IEnumerable<string> CrashLogPaths
    {
        get
        {
            yield return Path.Combine(new AppPaths().LogsDirectory, "startup-crash.log");
            yield return Path.Combine(Path.GetTempPath(), "ExusiAI", "logs", "startup-crash.log");
        }
    }

    private static void ActivatePlatforms()
    {
        PlatformServices.WindowPlatformService = new WindowPlatformService();
        PlatformServices.LocationService = new LocationService();
        PlatformServices.DesktopService = new DesktopService();
        PlatformServices.SystemEventsService = new SystemEventsService();
        PlatformServices.DesktopToastService = new DesktopToastService();
    }
}
