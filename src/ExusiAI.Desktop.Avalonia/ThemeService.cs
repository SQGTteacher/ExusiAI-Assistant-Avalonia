using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>宿主外观主题。</summary>
internal enum HostTheme
{
    /// <summary>跟随系统。</summary>
    System,
    /// <summary>浅色。</summary>
    Light,
    /// <summary>深色。</summary>
    Dark,
}

/// <summary>
/// 主题切换。颜色令牌在 Themes/Tokens.axaml 里以**普通资源**定义，不是 ThemeDictionaries：
/// 该文件通过 ResourceInclude 合进 Application.Resources，嵌套的 ThemeDictionaries 在这种
/// 方式下解析不到（上一阶段实测，页面会整体回落到默认配色）。
/// 因此浅色/深色靠运行时替换同名画笔实现——这些键落在 Application.Resources 的本地层，
/// 优先级高于合并字典，已绑定的控件会自动重绘，不需要重建页面。
/// </summary>
internal static class ThemeService
{
    private static readonly (string Key, string Dark, string Light)[] Palette =
    {
        ("ExusiWindowBrush", "#18181B", "#F4F4F7"),
        // 导航/标题栏框架：两种主题都保持深色，配合固定的白色图标与文字。
        ("ExusiNavBrush", "#18181B", "#18181B"),
        ("ExusiContentBrush", "#202024", "#FFFFFF"),
        ("ExusiSurfaceBrush", "#27272B", "#FFFFFF"),
        ("ExusiSurfaceHoverBrush", "#2E2E33", "#ECECF1"),
        ("ExusiDividerBrush", "#3A3A42", "#DEDEE6"),
        ("ExusiTextPrimaryBrush", "#F3F3F3", "#1B1B1F"),
        ("ExusiTextSecondaryBrush", "#B0B0B5", "#5A5A66"),
        ("ExusiAccentBrush", "#7C6CF0", "#5A48D8"),
        ("ExusiDangerBrush", "#F2555A", "#C62828"),
        ("ExusiSuccessBrush", "#3DD68C", "#0F7A48"),
        ("ExusiWarningBrush", "#F5A524", "#9C5C00"),
        ("ExusiTextOnAccentBrush", "#FFFFFF", "#FFFFFF"),
    };

    public static HostTheme Current { get; private set; } = HostTheme.Dark;

    public static HostTheme Parse(string? value) => value switch
    {
        "light" => HostTheme.Light,
        "system" => HostTheme.System,
        _ => HostTheme.Dark,
    };

    public static string ToSetting(HostTheme theme) => theme switch
    {
        HostTheme.Light => "light",
        HostTheme.System => "system",
        _ => "dark",
    };

    /// <summary>应用主题并刷新颜色令牌；幂等，可以随时调用。</summary>
    public static void Apply(HostTheme theme)
    {
        Current = theme;
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        app.RequestedThemeVariant = theme switch
        {
            HostTheme.Light => ThemeVariant.Light,
            HostTheme.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };

        var light = theme == HostTheme.Light
                    || (theme == HostTheme.System && app.ActualThemeVariant == ThemeVariant.Light);

        foreach (var (key, dark, lightHex) in Palette)
        {
            app.Resources[key] = new SolidColorBrush(Color.Parse(light ? lightHex : dark));
        }
    }
}
