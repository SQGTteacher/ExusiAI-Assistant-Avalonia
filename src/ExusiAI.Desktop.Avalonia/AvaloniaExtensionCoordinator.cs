using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.Runtime;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// 把 Avalonia 插件贡献同步到外壳：插件进入 Running 时挂载页面与托盘命令，
/// 停止/崩溃/禁用时摘除。导航因此反映运行时真实状态，而不是配置文件里的意愿。
/// </summary>
internal sealed class AvaloniaExtensionCoordinator : IDisposable
{
    private readonly MainWindow window;
    private readonly ExtensionRuntime runtime;
    private readonly ILogger logger;
    private readonly HashSet<string> attached = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>页面已挂上、但托盘菜单当时还建不出来（TrayIcon 未就绪）的插件，留待下一轮重试。</summary>
    private readonly HashSet<string> pendingTray = new(StringComparer.OrdinalIgnoreCase);
    private readonly EventHandler entriesChangedHandler;
    private bool disposed;

    public AvaloniaExtensionCoordinator(MainWindow window, ExtensionRuntime runtime, ILogger logger)
    {
        this.window = window;
        this.runtime = runtime;
        this.logger = logger;
        // 保存委托实例才能解订阅：lambda 每次都是新对象，-= 永远匹配不上。
        entriesChangedHandler = (_, _) => global::Avalonia.Threading.Dispatcher.UIThread.Post(Synchronize);
        runtime.EntriesChanged += entriesChangedHandler;
        Synchronize();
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
        runtime.EntriesChanged -= entriesChangedHandler;
        foreach (var packageId in attached)
        {
            window.RemovePluginPages(packageId);
            window.RemovePluginTrayCommands(packageId);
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

        var running = new Dictionary<string, ExtensionRuntimeEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in runtime.Entries)
        {
            if (entry.State == PackageState.Running && entry.Instance is IAvaloniaExtension)
            {
                running[entry.Package.Manifest.Id] = entry;
            }
        }

        foreach (var packageId in attached.Where(id => !running.ContainsKey(id)).ToArray())
        {
            window.RemovePluginPages(packageId);
            window.RemovePluginTrayCommands(packageId);
            attached.Remove(packageId);
            pendingTray.Remove(packageId);
        }

        foreach (var (packageId, entry) in running.Where(pair => !attached.Contains(pair.Key)).ToArray())
        {
            try
            {
                var extension = (IAvaloniaExtension)entry.Instance!;
                var pages = extension.GetPages();
                foreach (var page in pages)
                {
                    window.AddPluginPage(packageId, page.Tag, page.Title, page.IconSymbol, page.CreateView);
                }

                var trayAttached = window.AddPluginTrayCommands(packageId, extension.GetTrayCommands());
                attached.Add(packageId);
                if (!trayAttached)
                {
                    // 托盘图标可能还没建好。旧实现忽略这个返回值，页面上去了、托盘项却永久丢失。
                    pendingTray.Add(packageId);
                }

                logger.LogInformation(
                    "Avalonia contributions from {PackageId} attached ({PageCount} pages, tray={TrayAttached}).",
                    packageId, pages.Count, trayAttached);
            }
            catch (Exception exception)
            {
                // 必须回滚：页面一旦挂进导航却不进 attached，移除段就永远不会清理它，
                // 而它的工厂闭包还会钉住插件程序集，使可回收 AssemblyLoadContext 卸载不掉。
                try
                {
                    window.RemovePluginPages(packageId);
                    window.RemovePluginTrayCommands(packageId);
                }
                catch (Exception rollbackException)
                {
                    logger.LogWarning(rollbackException, "Rolling back contributions from {PackageId} failed.", packageId);
                }

                logger.LogError(exception, "Avalonia contributions from {PackageId} were rejected.", packageId);
            }
        }

        // 托盘项延迟重试：只对这一轮真正需要的插件重跑，成功即移出待办。
        foreach (var packageId in pendingTray.ToArray())
        {
            if (!running.TryGetValue(packageId, out var entry) || entry.Instance is not IAvaloniaExtension extension)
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
                pendingTray.Remove(packageId);
                logger.LogWarning(exception, "Retrying tray commands for {PackageId} failed.", packageId);
            }
        }
    }
}
