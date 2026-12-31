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
    Func<Control> CreateView)
{
    /// <summary>
    /// 可选：导航分组。"teaching"（教学工具）、"management"（管理）、"developer"（开发工具）、
    /// "system"（系统）；留空则归入“插件”分组。旧插件不设置该值时仍能正常挂载。
    /// </summary>
    public string? Section { get; init; }

    /// <summary>
    /// 可选：父页面 Tag。设置后该页不占用一级导航项（由父页内按钮/齿轮打开），
    /// 路由仍保留，可通过宿主导航调用。
    /// </summary>
    public string? ParentTag { get; init; }

    /// <summary>可选：同一分组内的排序权重，越小越靠前。</summary>
    public int Order { get; init; }
}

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
