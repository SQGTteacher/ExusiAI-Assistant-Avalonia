using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>
/// 触屏尺寸常量与控件工厂。生产环境是学校触控大屏，所有可点目标一律 ≥ 48 DIP，
/// 主操作 ≥ 56 DIP，并保留 8-12 DIP 间距，避免手指误触相邻按钮。
/// </summary>
internal static class TouchStyles
{
    /// <summary>最小可点尺寸（Material / Fluent 触控规范下限）。</summary>
    public const double TargetSize = 48;

    /// <summary>底部主操作栏高度。</summary>
    public const double PrimaryBarHeight = 72;

    /// <summary>科目卡片头部高度。</summary>
    public const double CardHeaderHeight = 56;

    /// <summary>元素间距。</summary>
    public const double Spacing = 12;

    public static Button Button(string text, double minWidth = 112, double height = TargetSize)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = minWidth,
            MinHeight = height,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 16,
        };
        AutomationProperties.SetName(button, text);
        return button;
    }

    public static Button PrimaryButton(string text)
    {
        var button = Button(text, 160, PrimaryBarHeight);
        button.FontSize = 20;
        button.FontWeight = Avalonia.Media.FontWeight.SemiBold;
        return button;
    }

    public static Button IconButton(string text, string automationName, double size = TargetSize)
    {
        var button = new Button
        {
            Content = text,
            Width = size,
            Height = size,
            MinWidth = size,
            MinHeight = size,
            Padding = new Avalonia.Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 18,
        };
        AutomationProperties.SetName(button, automationName);
        return button;
    }
}
