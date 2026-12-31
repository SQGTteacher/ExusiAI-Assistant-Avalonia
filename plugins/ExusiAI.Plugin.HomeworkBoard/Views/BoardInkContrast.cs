using Avalonia.Media;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>
/// 富文本颜色来自暗色编辑页；白底看板上需要在显示时做对比度保护。
/// 只改显示用画刷，不改 HomeworkDay.Runs 里保存的原值。
/// </summary>
internal static class BoardInkContrast
{
    public const double NormalTextContrast = 4.5;

    public static double RelativeLuminance(Color color)
    {
        var r = Linear(color.R / 255.0);
        var g = Linear(color.G / 255.0);
        var b = Linear(color.B / 255.0);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    public static double Contrast(Color first, Color second)
    {
        var a = RelativeLuminance(first);
        var b = RelativeLuminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    /// <summary>把浅色高亮映射为白底上的浅底色，默认黑字仍可读。</summary>
    public static Color FitHighlight(Color highlight)
    {
        if (Contrast(Colors.Black, highlight) >= NormalTextContrast)
        {
            return highlight;
        }

        for (var step = 1; step <= 20; step++)
        {
            var amount = step / 20.0;
            var candidate = Blend(highlight, Colors.White, amount);
            if (Contrast(Colors.Black, candidate) >= NormalTextContrast)
            {
                return candidate;
            }
        }

        return Colors.White;
    }

    /// <summary>把前景色向黑色收，直到对给定底色达到对比度要求。</summary>
    public static Color FitForeground(Color foreground, Color background)
    {
        if (Contrast(foreground, background) >= NormalTextContrast)
        {
            return foreground;
        }

        for (var step = 1; step <= 20; step++)
        {
            var source = foreground;
            var candidate = Blend(source, Colors.Black, step / 20.0);
            if (Contrast(candidate, background) >= NormalTextContrast)
            {
                return candidate;
            }
        }

        return Colors.Black;
    }

    private static Color Blend(Color from, Color to, double amount)
    {
        var r = (byte)Math.Round(from.R + (to.R - from.R) * amount);
        var g = (byte)Math.Round(from.G + (to.G - from.G) * amount);
        var b = (byte)Math.Round(from.B + (to.B - from.B) * amount);
        return Color.FromArgb(from.A, r, g, b);
    }

    private static double Linear(double value) =>
        value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
}
