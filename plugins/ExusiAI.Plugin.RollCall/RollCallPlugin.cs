using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.SDK;

namespace ExusiAI.Plugin.RollCall;

/// <summary>课堂点名插件：向 Avalonia 宿主贡献一个点名页，名单与进度存在插件自己的数据目录。</summary>
public sealed class RollCallPlugin : ExtensionPluginBase, IAvaloniaExtension
{
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Context.Logger.Information("Roll call plugin started.");
        return Task.CompletedTask;
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        Context.Logger.Information("Roll call plugin stopped.");
        return Task.CompletedTask;
    }

    public IReadOnlyList<AvaloniaPageContribution> GetPages() =>
    [
        new("roll-call.classroom", "课堂点名", "Contact", static () => new RollCallPage())
    ];

    public IReadOnlyList<AvaloniaTrayCommand> GetTrayCommands() => [];
}
