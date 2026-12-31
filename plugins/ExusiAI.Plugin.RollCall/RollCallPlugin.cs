using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.SDK;

namespace ExusiAI.Plugin.RollCall;

/// <summary>课堂点名插件：向 Avalonia 宿主贡献一个点名页，名单与进度存在插件自己的数据目录。</summary>
public sealed class RollCallPlugin : ExtensionPluginBase, IAvaloniaExtension, IExtensionStopPreparation
{
    private RollCallCoordinator? coordinator;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        coordinator ??= new RollCallCoordinator(RollCallStore.Default);
        Context.Logger.Information("Roll call plugin started.");
        return Task.CompletedTask;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        var current = coordinator;
        if (current is not null && !current.IsPrepared)
        {
            // 兼容尚未调用停机准备的旧宿主：这里只做一次尽力而为的落盘；
            // 新宿主会先调用 PrepareForStopAsync，成功后再进入 Stop/Dispose，后者只清理不再写。
            try
            {
                await current.PrepareForStopAsync(ExtensionStopReason.Exit, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                Context.Logger.Warning("Roll call stop preparation failed: " + exception.Message);
            }
        }
        current?.Dispose();
        coordinator = null;
        Context.Logger.Information("Roll call plugin stopped.");
    }

    public async Task<ExtensionStopPreparationResult> PrepareForStopAsync(ExtensionStopReason reason, CancellationToken cancellationToken)
    {
        var current = coordinator;
        if (current is null) return ExtensionStopPreparationResult.NoChanges;
        return await current.PrepareForStopAsync(reason, cancellationToken).ConfigureAwait(false);
    }

    public void CancelStopPreparation() => coordinator?.CancelStopPreparation();

    public IReadOnlyList<AvaloniaPageContribution> GetPages()
    {
        // 同一插件实例（同一次启用周期）里的所有页面共享一个会话写队列，页面重建不能另起写者。
        var current = coordinator ??= new RollCallCoordinator(RollCallStore.Default);
        return
        [
            new("roll-call.classroom", "课堂点名", "Contact", () => new RollCallPage(current))
            {
                Section = "teaching",
                Order = 10,
            }
        ];
    }

    public IReadOnlyList<AvaloniaTrayCommand> GetTrayCommands() => [];
}
