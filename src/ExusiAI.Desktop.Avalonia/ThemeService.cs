using System;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using FluentAvalonia.Styling;
using Microsoft.Extensions.Logging;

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
    internal const string BrandAccentHex = "#7C6CF0";
    private static readonly Color BrandAccentColor = Color.Parse(BrandAccentHex);
    private static Application? observedApplication;

    private static readonly (string Key, string Dark, string Light)[] Palette =
    {
        ("ExusiWindowBrush", "#18181B", "#F4F4F7"),
        // 导航栏跟随宿主主题：FluentAvalonia 在浅色下会把导航文字/图标切为深色，
        // 固定深色底会造成近黑底黑字；用浅色底与内容区协调，标题栏仍由独立 Win32 色控制。
        ("ExusiNavBrush", "#18181B", "#F4F4F7"),
        ("ExusiContentBrush", "#202024", "#FFFFFF"),
        ("ExusiSurfaceBrush", "#27272B", "#FFFFFF"),
        ("ExusiSurfaceHoverBrush", "#2E2E33", "#ECECF1"),
        ("ExusiDividerBrush", "#3A3A42", "#DEDEE6"),
        ("ExusiTextPrimaryBrush", "#F3F3F3", "#1B1B1F"),
        ("ExusiTextSecondaryBrush", "#B0B0B5", "#5A5A66"),
        ("ExusiAccentBrush", BrandAccentHex, "#5A48D8"),
        // 强调色用于填充/色块；文字要落在深色卡片与内容底色上，单独给更亮的一档。
        // #B7ADFF 对 #27272B / #202024 分别为 7.39:1 / 8.07:1，满足小号文字的 4.5:1。
        ("ExusiAccentTextBrush", "#B7ADFF", "#5A48D8"),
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

    /// <summary>
    /// 启动时接入真实在用的主题对象。宿主实际加载的是 ClassIsland 的 App.axaml，
    /// 所以不能只改本项目那份未进入应用树的 App.axaml。
    /// </summary>
    public static void Initialize(string? value)
    {
        var app = Application.Current;
        if (app is not null && !ReferenceEquals(observedApplication, app))
        {
            observedApplication = app;
            // 跟随系统期间，Windows 在运行中切换深浅色时 ActualThemeVariant 才变化；
            // 此时只需重刷普通资源令牌，不重新写 RequestedThemeVariant，避免事件递归。
            app.ActualThemeVariantChanged += (_, _) => RefreshSystemPalette();
        }

        Apply(Parse(value));
    }

    /// <summary>应用主题并刷新颜色令牌；幂等，可以随时调用。</summary>
    public static void Apply(HostTheme theme)
    {
        Current = theme;
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        ConfigureFluentTheme(app);
        app.RequestedThemeVariant = theme switch
        {
            HostTheme.Light => ThemeVariant.Light,
            HostTheme.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };

        RefreshPalette(app);
        ApplyToEmbeddedClassIsland();
    }

    /// <summary>
    /// 把宿主当前主题交给同一进程里的 ClassIsland 主题服务。嵌入的 ClassIsland
    /// 会把它当作覆盖项，保留自己的偏好但不让上游的 SetTheme 改写当前效果。
    /// 启动时会话尚未就绪，服务不存在就跳过；会话 ready 后由宿主再重申一次。
    /// </summary>
    internal static void ApplyToEmbeddedClassIsland()
    {
        try
        {
            if (global::ClassIsland.Shared.IAppHost.TryGetService<
                    global::ClassIsland.Core.Abstractions.Services.IThemeService>()
                is not global::ClassIsland.Services.ThemeService embeddedTheme)
            {
                return;
            }

            var themeMode = Current switch
            {
                HostTheme.Light => 1,
                HostTheme.Dark => 2,
                _ => 0,
            };
            embeddedTheme.SetEmbeddedHostTheme(themeMode, BrandAccentColor);
        }
        catch (Exception exception)
        {
            App.Logger?.LogWarning(exception, "Failed to apply the ExusiAI theme to the embedded ClassIsland session.");
        }
    }

    private static void RefreshSystemPalette()
    {
        if (Current != HostTheme.System || Application.Current is not { } app)
        {
            return;
        }

        RefreshPalette(app);
    }

    private static void RefreshPalette(Application app)
    {
        var light = Current == HostTheme.Light
                    || (Current == HostTheme.System && app.ActualThemeVariant == ThemeVariant.Light);

        foreach (var (key, dark, lightHex) in Palette)
        {
            app.Resources[key] = new SolidColorBrush(Color.Parse(light ? lightHex : dark));
        }
    }

    private static void ConfigureFluentTheme(Application app)
    {
        foreach (var style in app.Styles)
        {
            ConfigureFluentTheme(style);
        }
    }

    private static void ConfigureFluentTheme(IStyle style)
    {
        if (style is FluentAvaloniaTheme fluent)
        {
            // CustomAccentColor 是 FluentAvalonia 真正读取的种子色；设置它会联动生成
            // SystemAccentColor 及 Light/Dark 各变体，不能只替换 Exusi* 色票。
            fluent.CustomAccentColor = BrandAccentColor;
            // 深浅切换只有本服务可以决定；FluentAvalonia 不再按系统主题另行改写。
            fluent.PreferSystemTheme = false;
            return;
        }

        if (style is Styles children)
        {
            foreach (var child in children)
            {
                ConfigureFluentTheme(child);
            }
        }
    }
}
