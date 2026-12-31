using System;
using System.Diagnostics;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using ClassIsland.Platform.Windows;
using ClassIsland.Platform.Windows.Services;
using ClassIsland.Platforms.Abstraction;
using ExusiAI.Infrastructure;

namespace ExusiAI.Desktop.Avalonia;

internal static class Program
{
    private static Mutex? instanceMutex;
    private static string? restartDataRoot;

    private static bool RequestsSingleInstanceWait(string[] args) =>
        Array.Exists(args, RestartCommandLine.IsWaitMutexArgument);

    [STAThread]
    public static int Main(string[] args)
    {
        // 必须在任何 AppPaths / ClassIsland AppEntry 之前处理：后续初始化和崩溃日志都会
        // 通过 AppPaths 读取这个进程级环境根，且数据根决定下面单实例互斥的名字。
        if (!DataRootIsolation.TryParseArguments(args, out var forwardedArgs, out var dataRoot, out var argumentError))
        {
            WriteUsageError(argumentError);
            return 2;
        }

        string? effectiveDataRoot = dataRoot;
        if (dataRoot is null)
        {
            var inheritedRoot = Environment.GetEnvironmentVariable(DataRootIsolation.EnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(inheritedRoot))
            {
                if (!DataRootIsolation.TryNormalizeDataRoot(inheritedRoot, out effectiveDataRoot, out var environmentError))
                {
                    WriteUsageError(environmentError);
                    return 2;
                }
            }
        }
        // 启动最早阶段只解析一次并回写绝对规范路径：AppPaths、ClassIsland 与继任进程不再按当前目录重解析。
        if (effectiveDataRoot is not null)
        {
            Environment.SetEnvironmentVariable(DataRootIsolation.EnvironmentVariable, effectiveDataRoot, EnvironmentVariableTarget.Process);
        }

        restartDataRoot = effectiveDataRoot;
        var restartHandshakeName = Environment.GetEnvironmentVariable(RestartHandshakeChannel.EnvironmentVariable);
        var restartParentText = Environment.GetEnvironmentVariable(RestartHandshakeChannel.ParentProcessVariable);
        // 这是父进程只放进继任进程环境的内部握手值，读取后立刻清掉，不能再传给之后的后代。
        Environment.SetEnvironmentVariable(RestartHandshakeChannel.EnvironmentVariable, null, EnvironmentVariableTarget.Process);
        Environment.SetEnvironmentVariable(RestartHandshakeChannel.ParentProcessVariable, null, EnvironmentVariableTarget.Process);
        RestartHandshakeChannel? restartHandshake = null;
        if (!string.IsNullOrWhiteSpace(restartHandshakeName))
        {
            restartHandshake = RestartHandshakeChannel.TryOpen(restartHandshakeName);
            if (restartHandshake is null)
            {
                WriteUsageError("未找到继任进程的重启握手通道。");
                return 2;
            }
        }
        StartupTrace.Mark("main");
        if (restartHandshake is not null)
        {
            // 继任候选必须在 AppSettings、ClassIsland、插件和任何窗口启动之前等锁：
            // armed 只告诉旧实例“我已准备并在等锁”，旧实例严格保存状态并提交后才释放锁。
            var candidateMutex = new Mutex(false, DataRootIsolation.GetSingleInstanceMutexName(effectiveDataRoot));
            RestartCandidateOutcome candidateOutcome;
            Process? restartParent = null;
            try
            {
                if (int.TryParse(restartParentText, out var parentPid) && parentPid > 0 && parentPid != Environment.ProcessId)
                {
                    try { restartParent = Process.GetProcessById(parentPid); }
                    catch (ArgumentException) { }
                }
                // 候选拥有独立预算，并持续观察父进程；父进程已死绝不凭遗留信号取得写权限。
                candidateOutcome = restartHandshake.WaitForStartupOwnership(
                    candidateMutex, RestartHandshakeChannel.DefaultOwnershipWaitTimeout, restartParent);
            }
            catch (Exception exception)
            {
                candidateMutex.Dispose();
                RecordStartupCrash(exception);
                return 2;
            }
            finally
            {
                restartParent?.Dispose();
                restartHandshake.Dispose();
            }
            if (candidateOutcome != RestartCandidateOutcome.Acquired)
            {
                candidateMutex.Dispose();
                return 0;
            }
            instanceMutex = candidateMutex;
        }
        else
        {
            instanceMutex = new Mutex(true, DataRootIsolation.GetSingleInstanceMutexName(effectiveDataRoot), out var createdNew);
            if (!createdNew && RequestsSingleInstanceWait(forwardedArgs))
            {
                // ClassIsland 的重启参数带 -m：等待旧实例退出/释放单实例而不是直接静默退出。
                try
                {
                    createdNew = instanceMutex.WaitOne(TimeSpan.FromSeconds(30));
                }
                catch (AbandonedMutexException)
                {
                    createdNew = true;
                }
                catch (Exception)
                {
                    createdNew = false;
                }
            }

            if (!createdNew)
            {
                instanceMutex.Dispose();
                instanceMutex = null;
                return 0;
            }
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
            _ = global::ClassIsland.Program.AppEntry(forwardedArgs, embedded: new global::ClassIsland.EmbeddedHostOptions(
                App.ResolveClassIslandDataDirectory(),
                AppContext.BaseDirectory));
            StartupTrace.Mark("classisland-entry");
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(forwardedArgs, ShutdownMode.OnExplicitShutdown);
        }
        catch (Exception exception)
        {
            Record(exception);
            throw;
        }

        GC.KeepAlive(instanceMutex);
        return 0;
    }

    private static void WriteUsageError(string? message)
    {
        Console.Error.WriteLine(message ?? "启动参数无效。");
        Console.Error.WriteLine(DataRootIsolation.Usage);
    }

    private static void RecordStartupCrash(Exception exception)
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
            }
        }
    }

    /// <summary>
    /// 在旧实例仍持有单实例 Mutex 时启动继任进程。参数由共享纯函数拼装：保留本次 Restart 的
    /// 原参数，-m 恰好一个，并重新附加当前规范化数据根。这里只拉起带握手通道的候选进程；
    /// 它必须先发出 armed，随后在 App/服务初始化前阻塞等锁。是否进入提交由调用方决定。
    /// </summary>
    internal static RestartSuccessorAttempt StartRestartSuccessor(
        string[] arguments,
        string? dataRootOverride = null,
        string? executableOverride = null)
    {
        var executable = executableOverride ?? Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            throw new InvalidOperationException("无法定位要重启的 ExusiAI 可执行文件。");
        }

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var argument in RestartCommandLine.BuildSuccessorArguments(arguments, dataRootOverride ?? restartDataRoot))
        {
            startInfo.ArgumentList.Add(argument);
        }

        var handshake = RestartHandshakeChannel.Create();
        Process? process = null;
        try
        {
            startInfo.Environment[RestartHandshakeChannel.EnvironmentVariable] = handshake.Name;
            startInfo.Environment[RestartHandshakeChannel.ParentProcessVariable] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            process = Process.Start(startInfo);
            if (process is null)
            {
                throw new InvalidOperationException("系统没有返回新进程（Process.Start 返回 null）。");
            }
            return new RestartSuccessorAttempt(process, handshake);
        }
        catch
        {
            if (process is not null)
            {
                TryTerminate(process);
                process.Dispose();
            }
            handshake.Dispose();

            throw;
        }
    }

    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (Exception)
        {
            // 旧实例取消时会发 cancel；候选不依赖 Kill 成功也会在开始初始化前退出。
        }
    }

    internal static bool HasRestartInstanceOwnership => instanceMutex is not null;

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
            var paths = new AppPaths();
            yield return Path.Combine(paths.LogsDirectory, "startup-crash.log");
            yield return Path.Combine(DataRootFallback.GetLogsDirectory(paths), "startup-crash.log");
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

internal sealed class RestartSuccessorAttempt : IDisposable
{
    private readonly RestartHandshakeChannel handshake;

    public RestartSuccessorAttempt(Process process, RestartHandshakeChannel handshake)
    {
        Process = process;
        this.handshake = handshake;
    }

    public Process Process { get; }

    public RestartArmWaitResult WaitForArmed(TimeSpan timeout) => handshake.WaitForArmed(Process, timeout);

    public bool IsProcessAlive
    {
        get
        {
            try
            {
                return !Process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    public void SignalCancel() => handshake.SignalCancel();

    public void SignalCommit() => handshake.SignalCommit();

    /// <summary>取消后优先给候选自退出时间；只有超时仍未退出才由旧实例兜底 Kill。</summary>
    public bool WaitForExitAfterCancel(TimeSpan timeout)
    {
        try
        {
            return Process.WaitForExit((int)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue));
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    public void Dispose()
    {
        handshake.Dispose();
        Process.Dispose();
    }
}
