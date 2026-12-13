using Avalonia.Controls;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Avalonia;
using ExusiAI.Extension.SDK;

namespace ExusiAI.Extension.TestPlugin;

/// <summary>测试用插件：向 Avalonia 宿主贡献一个页面，验证插件加载与页面挂载链路。</summary>
public sealed class TestPlugin : ExtensionPluginBase, IAvaloniaExtension
{
    public override Task InitializeAsync(IExtensionContext context, CancellationToken cancellationToken) =>
        base.InitializeAsync(context, cancellationToken);

    public override Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public IReadOnlyList<AvaloniaPageContribution> GetPages() =>
    [
        new("test.page", "测试页", "Page", static () => new TextBlock { Text = "测试页" })
    ];

    public IReadOnlyList<AvaloniaTrayCommand> GetTrayCommands() => [];
}
