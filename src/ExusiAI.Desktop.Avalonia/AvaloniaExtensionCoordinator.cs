using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.Runtime;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>运行时中可供宿主挂载的一个 Running 实例快照；身份由真实实例引用判定，不只看包 ID。</summary>
internal sealed record AvaloniaContributionOffer(string PackageId, IExusiAIPlugin Instance, IAvaloniaExtension Extension);

/// <summary>宿主窗口的贡献接收契约。真实窗口实现它；执行级测试可用隔离宿主注入失败、冲突与计数。</summary>
internal interface IAvaloniaContributionHost
{
    bool AddPluginPage(string packageId, AvaloniaPageContribution contribution);
    bool AddPluginTrayCommands(string packageId, IReadOnlyList<AvaloniaTrayCommand> commands);
    void RemovePluginPages(string packageId);
    void RemovePluginTrayCommands(string packageId);
}

/// <summary>可读取当前 Running 实例并通知变化的来源；生产适配 ExtensionRuntime，测试可控制调度空档内的代次变化。</summary>
internal interface IAvaloniaContributionSource
{
    IReadOnlyList<AvaloniaContributionOffer> SnapshotRunning();
    event EventHandler? Changed;
}

/// <summary>
/// 把 Avalonia 插件贡献同步到外壳：插件进入 Running 时挂载页面与托盘命令，
/// 停止/崩溃/禁用时摘除。导航因此反映运行时真实状态，而不是配置文件里的意愿。
/// </summary>
internal sealed class AvaloniaExtensionCoordinator : IDisposable
{
    private readonly IAvaloniaContributionHost window;
    private readonly IAvaloniaContributionSource runtime;
    private readonly ILogger logger;
    // 记录实际挂载的实例身份，而不只是包 ID：同 ID 快速停启会产生新实例，旧页/旧命令必须先摘掉。
    private readonly Dictionary<string, IExusiAIPlugin> attached = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>页面已挂上、但托盘菜单当时还建不出来（TrayIcon 未就绪）的插件，留待下一轮重试。</summary>
    private readonly HashSet<string> pendingTray = new(StringComparer.OrdinalIgnoreCase);
    private readonly EventHandler entriesChangedHandler;
    private bool disposed;

    public AvaloniaExtensionCoordinator(MainWindow window, ExtensionRuntime runtime, ILogger logger)
        : this(window, new RuntimeContributionSource(runtime), logger)
    {
    }

    /// <summary>隔离宿主入口：同一同步引擎，不依赖真实窗口或磁盘插件加载即可注入调度空档和失败。</summary>
    internal AvaloniaExtensionCoordinator(IAvaloniaContributionHost window, IAvaloniaContributionSource runtime, ILogger logger)
    {
        this.window = window ?? throw new ArgumentNullException(nameof(window));
        this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        // 保存委托实例才能解订阅：lambda 每次都是新对象，-= 永远匹配不上。
        entriesChangedHandler = (_, _) => global::Avalonia.Threading.Dispatcher.UIThread.Post(Synchronize);
        runtime.Changed += entriesChangedHandler;
        Synchronize();
    }

    internal void SynchronizeForTests() => Synchronize();

    private sealed class RuntimeContributionSource : IAvaloniaContributionSource
    {
        private readonly ExtensionRuntime runtime;

        public RuntimeContributionSource(ExtensionRuntime runtime) => this.runtime = runtime;

        public event EventHandler? Changed
        {
            add => runtime.EntriesChanged += value;
            remove => runtime.EntriesChanged -= value;
        }

        public IReadOnlyList<AvaloniaContributionOffer> SnapshotRunning()
        {
            var running = new List<AvaloniaContributionOffer>();
            foreach (var entry in runtime.Entries)
            {
                if (entry.State == PackageState.Running && entry.Instance is IExusiAIPlugin instance && instance is IAvaloniaExtension extension)
                    running.Add(new AvaloniaContributionOffer(entry.Package.Manifest.Id, instance, extension));
            }
            return running;
        }
    }

    /// <summary>
    /// 解订阅并摘除本协调器挂到窗口上的所有贡献。
    /// 不做这一步时，runtime（静态、长生命周期）会通过 EntriesChanged 一直持有
    /// 本协调器，本协调器又持有 MainWindow —— 旧窗口因此永远无法回收。
    /// </summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        runtime.Changed -= entriesChangedHandler;
        foreach (var packageId in attached.Keys.ToArray())
        {
            try { window.RemovePluginPages(packageId); }
            catch (Exception exception) { logger.LogWarning(exception, "Removing pages from {PackageId} during coordinator disposal failed.", packageId); }
            try { window.RemovePluginTrayCommands(packageId); }
            catch (Exception exception) { logger.LogWarning(exception, "Removing tray commands from {PackageId} during coordinator disposal failed.", packageId); }
        }

        attached.Clear();
        pendingTray.Clear();
    }

    /// <summary>EntriesChanged 会多次触发，这里的同步必须是幂等的。</summary>
    private void Synchronize()
    {
        if (disposed)
        {
            return;
        }

        var running = new Dictionary<string, AvaloniaContributionOffer>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in runtime.SnapshotRunning())
        {
            if (entry.Instance is not null && entry.Extension is not null)
                running[entry.PackageId] = entry;
        }

        foreach (var (packageId, attachedInstance) in attached.ToArray())
        {
            if (running.TryGetValue(packageId, out var current) && ReferenceEquals(current.Instance, attachedInstance))
                continue;
            // 同 ID 的新实例不能复用旧页面/托盘闭包：先完整摘旧，再在下方挂新。
            RemoveContributions(packageId);
            attached.Remove(packageId);
            pendingTray.Remove(packageId);
        }

        foreach (var (packageId, entry) in running.Where(pair => !attached.TryGetValue(pair.Key, out var existing) || !ReferenceEquals(existing, pair.Value.Instance)).ToArray())
        {
            var extension = entry.Extension;
            var rollbackNeeded = false;
            try
            {
                var pages = extension.GetPages();
                foreach (var page in pages)
                {
                    rollbackNeeded = true;
                    if (!window.AddPluginPage(packageId, page))
                        throw new InvalidOperationException($"页面路由 {page.Tag} 冲突或无效，拒绝部分挂载。");
                }

                rollbackNeeded = true;
                var trayAttached = window.AddPluginTrayCommands(packageId, extension.GetTrayCommands());
                // 读运行时最新状态再确认：挂载期间被停用/换实例的旧贡献不能留到下一次回调。
                if (!runtime.SnapshotRunning().Any(candidate => ReferenceEquals(candidate.Instance, entry.Instance)))
                    throw new InvalidOperationException("插件在贡献挂载期间已停止或被替换。");
                attached[packageId] = entry.Instance!;
                if (!trayAttached)
                {
                    // 托盘图标可能还没建好，下一轮只重试托盘；旧页已经完整归属当前实例。
                    pendingTray.Add(packageId);
                }

                logger.LogInformation(
                    "Avalonia contributions from {PackageId} attached ({PageCount} pages, tray={TrayAttached}).",
                    packageId, pages.Count, trayAttached);
            }
            catch (Exception exception)
            {
                if (rollbackNeeded) RemoveContributions(packageId);
                pendingTray.Remove(packageId);
                logger.LogError(exception, "Avalonia contributions from {PackageId} were rejected and rolled back.", packageId);
            }
        }

        // 托盘项延迟重试：只对这一轮真正需要的插件重跑，成功即移出待办。
        foreach (var packageId in pendingTray.ToArray())
        {
            if (!running.TryGetValue(packageId, out var entry) || entry.Extension is not { } extension
                || !attached.TryGetValue(packageId, out var mounted) || !ReferenceEquals(mounted, entry.Instance))
            {
                pendingTray.Remove(packageId);
                continue;
            }

            try
            {
                if (window.AddPluginTrayCommands(packageId, extension.GetTrayCommands()))
                {
                    pendingTray.Remove(packageId);
                }
            }
            catch (Exception exception)
            {
                // 页面已经归属当前 Running 实例；托盘获取只是瞬时失败时不能丢弃待办，否则之后再无事件就永不补挂。
                // 保留 pendingTray，等下一次真实运行状态通知再重试；不在 catch 内循环，避免永久坏插件占满调度。
                logger.LogWarning(exception, "Retrying tray commands for {PackageId} failed; keeping it pending for the next notification.", packageId);
            }
        }
    }

    private void RemoveContributions(string packageId)
    {
        try { window.RemovePluginPages(packageId); }
        catch (Exception exception) { logger.LogWarning(exception, "Removing plugin pages for {PackageId} failed.", packageId); }
        try { window.RemovePluginTrayCommands(packageId); }
        catch (Exception exception) { logger.LogWarning(exception, "Removing plugin tray commands for {PackageId} failed.", packageId); }
    }
}
