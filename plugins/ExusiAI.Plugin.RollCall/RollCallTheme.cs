using Avalonia.Media;
using Avalonia.Styling;

namespace ExusiAI.Plugin.RollCall;

internal readonly record struct RollCallPalette(
    Color TextPrimary,
    Color TextSecondary,
    Color SurfaceAlt,
    Color Stage,
    Color Border,
    Color Accent,
    Color OnAccent,
    Color CurrentRow,
    Color Danger,
    Color Success,
    Color Warning)
{
    public SolidColorBrush PrimaryBrush => new(TextPrimary);
    public SolidColorBrush SecondaryBrush => new(TextSecondary);
    public SolidColorBrush SurfaceAltBrush => new(SurfaceAlt);
    public SolidColorBrush StageBrush => new(Stage);
    public SolidColorBrush BorderBrush => new(Border);
    public SolidColorBrush AccentBrush => new(Accent);
    public SolidColorBrush OnAccentBrush => new(OnAccent);
    public SolidColorBrush CurrentRowBrush => new(CurrentRow);
    public SolidColorBrush DangerBrush => new(Danger);
    public SolidColorBrush SuccessBrush => new(Success);
    public SolidColorBrush WarningBrush => new(Warning);
}

/// <summary>不依赖宿主私有类型的语义配色；浅/深两套均按普通字号 4.5:1 以上挑选。</summary>
internal static class RollCallTheme
{
    private static readonly RollCallPalette Light = new(
        TextPrimary: Color.Parse("#1B1B1F"),
        TextSecondary: Color.Parse("#565666"),
        SurfaceAlt: Color.Parse("#F4F4F8"),
        Stage: Color.Parse("#F0EEFB"),
        Border: Color.Parse("#D6D2EB"),
        Accent: Color.Parse("#5A48D8"),
        OnAccent: Color.Parse("#FFFFFF"),
        CurrentRow: Color.Parse("#EAE6FB"),
        Danger: Color.Parse("#B42318"),
        Success: Color.Parse("#0F6B3A"),
        Warning: Color.Parse("#7A4900"));

    private static readonly RollCallPalette Dark = new(
        TextPrimary: Color.Parse("#F3F3F3"),
        TextSecondary: Color.Parse("#C1C1CC"),
        SurfaceAlt: Color.Parse("#2F2F35"),
        Stage: Color.Parse("#2B2940"),
        Border: Color.Parse("#4B4669"),
        Accent: Color.Parse("#6A5AE0"),
        OnAccent: Color.Parse("#FFFFFF"),
        CurrentRow: Color.Parse("#33314F"),
        Danger: Color.Parse("#FF9B9E"),
        Success: Color.Parse("#6FE0AC"),
        Warning: Color.Parse("#FFC56B"));

    public static RollCallPalette For(ThemeVariant variant) => variant == ThemeVariant.Dark ? Dark : Light;
}
