namespace ExusiAI.Extension.Runtime;

/// <summary>
/// 扩展运行时选项。共享程序集由宿主统一提供：插件包里的同名副本会被忽略，
/// 从而保证 <c>IAvaloniaExtension</c>、<c>Control</c>、<c>ClassIsland</c> 这些类型在
/// 宿主与插件之间只有一份身份，跨 ALC 的强制转换才不会失败。
/// </summary>
public sealed record ExtensionRuntimeOptions
{
    /// <summary>
    /// 默认共享集：ExusiAI 契约 + Avalonia 核心 + FluentAvalonia + ClassIsland。
    /// 必须是属性而不是字段：字段会被 <see cref="Default"/> 的初始化顺序牵连成 null。
    /// </summary>
    public static IReadOnlyList<string> DefaultSharedAssemblies { get; } =
    [
        "ExusiAI.Extension.Abstractions",
        "ExusiAI.Extension.Avalonia",
        "Avalonia",
        "Avalonia.Base",
        "Avalonia.Animation",
        "Avalonia.Controls",
        "Avalonia.Markup.Xaml",
        "Avalonia.Themes.Fluent",
        "FluentAvalonia",
        "ClassIsland",
        "ClassIsland.Core",
        "ClassIsland.Platforms.Abstractions",
        // ClassIsland 的类型与 IPC 契约也必须走宿主这一份：插件包里会因间接依赖
        // 复制出同名副本，两份同时加载会让 AppBase 里的类型身份对不上。
        "ClassIsland.Shared",
        "ClassIsland.Shared.IPC",
        "PhainonDistributionCenter.Shared",
    ];

    public static ExtensionRuntimeOptions Default { get; } = new();

    /// <summary>所有包共用的程序集名（不区分大小写）。</summary>
    public IReadOnlyList<string> SharedAssemblies { get; init; } = DefaultSharedAssemblies;

    /// <summary>是否允许包管理器把 Avalonia 界面插件当作可加载类型（WPF 插件仍会被拒绝）。</summary>
    public bool AllowAvaloniaExtensions { get; init; } = true;
}
