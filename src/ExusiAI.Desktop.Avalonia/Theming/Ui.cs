using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// 纯 C# 建 UI 时的小工具：绑定主题资源、挂样式类。
/// 颜色一律走 DynamicResource，这样切换 Light/Dark 不需要重建窗口或页面。
/// </summary>
internal static class Ui
{
    public static T Themed<T>(this T control, AvaloniaProperty<IBrush?> property, string key)
        where T : AvaloniaObject
    {
        control.Bind(property, new DynamicResourceExtension(key));
        return control;
    }

    public static T WithClass<T>(this T control, string className) where T : StyledElement
    {
        control.Classes.Add(className);
        return control;
    }

    public static TextBlock Label(string text, string className) =>
        new TextBlock { Text = text }.WithClass(className);

    /// <summary>
    /// 卡片底板。这里直接绑属性而不是挂样式类：Border 的类选择器在宿主的样式链里
    /// 会被上游 Border 样式覆盖，实测背景不生效，改成显式绑定后行为可预测。
    /// </summary>
    public static Border Card(Control child, bool outlined = true)
    {
        var border = new Border
        {
            Child = child,
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(10),
        }.Themed(Border.BackgroundProperty, "ExusiSurfaceBrush");

        if (outlined)
        {
            border.BorderThickness = new Thickness(1);
            border.Themed(Border.BorderBrushProperty, "ExusiDividerBrush");
        }

        return border;
    }

    public static Border Pill(string text, string brushKey)
    {
        var dot = new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
        }.Themed(Border.BackgroundProperty, brushKey);

        var row = new StackPanel
        {
            Orientation = global::Avalonia.Layout.Orientation.Horizontal,
            Spacing = 6,
            Children = { dot, Label(text, "secondary") },
        };

        return new Border { Child = row }.WithClass("pill");
    }
}
