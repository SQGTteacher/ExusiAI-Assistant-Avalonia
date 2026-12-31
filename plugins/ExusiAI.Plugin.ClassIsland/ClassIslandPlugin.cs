using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.SDK;

namespace ExusiAI.Plugin.ClassIsland;

/// <summary>
/// ClassIsland 信息岛控制器。信息岛本体由 ExusiAI 宿主内嵌的 ClassIsland 提供，
/// 插件不再启动第二份运行时，只负责开关信息岛。
/// </summary>
public sealed class ClassIslandPlugin : ExtensionPluginBase, IAvaloniaExtension, IExtensionStopPreparation
{
    /// <summary>运行中的 ClassIsland 会话在退出/禁用/卸载前做可撤销整代预存；失败由运行时阻止停用并保持会话可重试。</summary>
    public async Task<ExtensionStopPreparationResult> PrepareForStopAsync(ExtensionStopReason reason, CancellationToken cancellationToken)
    {
        var session = AvaloniaExtensionHost.Session;
        if (session is null) return ExtensionStopPreparationResult.NoChanges;
        return await session.PrepareForStopAsync(reason, cancellationToken).ConfigureAwait(false);
    }

    public void CancelStopPreparation() => AvaloniaExtensionHost.Session?.CancelStopPreparation();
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
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        var session = AvaloniaExtensionHost.Session;
        Context.Logger.Information("ClassIsland plugin stopping; session control attached: " + (session is not null));
        if (session is not null)
        {
            // 不能发后即忘：停用/退出须等真实挂起结果，失败留下明确状态，不伪装成已经挂起。
            await session.RequestSuspendedAsync().ConfigureAwait(false);
            Context.Logger.Information("ClassIsland plugin stop observed session status: " + session.Status);
        }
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
