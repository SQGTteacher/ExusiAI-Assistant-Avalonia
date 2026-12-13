using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.SDK;

namespace ExusiAI.Plugin.ClassIsland;

/// <summary>
/// ClassIsland 信息岛控制器。信息岛本体由 ExusiAI 宿主内嵌的 ClassIsland 提供，
/// 插件不再启动第二份运行时，只负责开关信息岛。
/// </summary>
public sealed class ClassIslandPlugin : ExtensionPluginBase, IAvaloniaExtension
{
    /// <summary>
    /// 只表达"会话应运行"的意图。会话的启动时机由宿主生命周期决定，
    /// 插件在这里直接调用 ClassIsland 的启动方法会和宿主抢时序。
    /// </summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        AvaloniaExtensionHost.Session?.RequestRunning();
        return Task.CompletedTask;
    }

    /// <summary>禁用插件即请求宿主挂起会话：信息岛与服务停止，宿主主窗口保留。</summary>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        var session = AvaloniaExtensionHost.Session;
        Context.Logger.Information("ClassIsland plugin stopping; session control attached: " + (session is not null));
        session?.RequestSuspended();
        return Task.CompletedTask;
    }

    /// <summary>
    /// 不再注册导航页：信息岛的完整控制（显示/隐藏）走托盘菜单，
    /// 宿主里已有 ClassIsland 原生设置页，插件再贡献一个状态页是重复入口。
    /// </summary>
    public IReadOnlyList<AvaloniaPageContribution> GetPages() => [];

    public IReadOnlyList<AvaloniaTrayCommand> GetTrayCommands() =>
    [
        new("classisland.show-island", "显示信息岛", static _ =>
        {
            ClassIslandBridge.SetIslandVisible(true);
            return Task.CompletedTask;
        }),
        new("classisland.hide-island", "隐藏信息岛", static _ =>
        {
            ClassIslandBridge.SetIslandVisible(false);
            return Task.CompletedTask;
        })
    ];
}
