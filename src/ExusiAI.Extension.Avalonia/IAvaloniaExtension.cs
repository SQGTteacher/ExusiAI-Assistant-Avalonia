using Avalonia.Controls;

namespace ExusiAI.Extension.Avalonia;

/// <summary>
/// 插件向 Avalonia 宿主贡献的一个页面。宿主负责把 <see cref="CreateView"/> 的产物挂进导航；
/// 视图工厂在宿主 UI 线程上调用，插件不得缓存宿主创建的控件。
/// </summary>
public sealed record AvaloniaPageContribution(
    string Tag,
    string Title,
    string IconSymbol,
    Func<Control> CreateView);

/// <summary>插件向托盘菜单贡献的一条命令。</summary>
public sealed record AvaloniaTrayCommand(
    string Id,
    string Title,
    Func<CancellationToken, Task> ExecuteAsync);

/// <summary>
/// Avalonia 宿主可用的扩展契约。ADR 0001 要求表现层契约各自独立：
/// WPF 插件实现 <c>IWpf*</c>，Avalonia 插件实现本接口，双方互不引用。
/// </summary>
public interface IAvaloniaExtension
{
    /// <summary>返回本插件要注册到导航的页面；每次调用都应返回稳定集合。</summary>
    IReadOnlyList<AvaloniaPageContribution> GetPages();

    /// <summary>返回本插件要注册到托盘的命令。</summary>
    IReadOnlyList<AvaloniaTrayCommand> GetTrayCommands();
}
