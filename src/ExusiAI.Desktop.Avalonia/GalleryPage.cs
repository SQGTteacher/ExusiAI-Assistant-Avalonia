using Avalonia.Controls;
using Avalonia.Layout;

namespace ExusiAI.Desktop.Avalonia;

internal sealed class GalleryPage : UserControl
{
    public GalleryPage()
    {
        var panel = new StackPanel { Spacing = 18 };
        panel.Children.Add(new TextBlock { Text = "控件库", FontSize = 24, FontWeight = global::Avalonia.Media.FontWeight.SemiBold });
        panel.Children.Add(new TextBlock { Text = "FluentAvalonia 主题下的基础控件，用于与 ClassIsland 的视觉对齐检查。" });

        panel.Children.Add(Section("按钮", new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemHeight = 40,
            Children =
            {
                new Button { Content = "默认按钮", Margin = new global::Avalonia.Thickness(0, 0, 8, 8) },
                new Button { Content = "强调按钮", Classes = { "accent" }, Margin = new global::Avalonia.Thickness(0, 0, 8, 8) },
                new Button { Content = "禁用按钮", IsEnabled = false, Margin = new global::Avalonia.Thickness(0, 0, 8, 8) }
            }
        }));

        panel.Children.Add(Section("输入", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBox { Watermark = "单行输入框" },
                new ComboBox { ItemsSource = new[] { "选项 A", "选项 B", "选项 C" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 200 },
                new Slider { Minimum = 0, Maximum = 100, Value = 40, Width = 260, HorizontalAlignment = HorizontalAlignment.Left },
                new ToggleSwitch { Content = "开关", IsChecked = true, HorizontalAlignment = HorizontalAlignment.Left }
            }
        }));

        panel.Children.Add(Section("进度与反馈", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new ProgressBar { Value = 60, Width = 260, HorizontalAlignment = HorizontalAlignment.Left },
                new ProgressBar { IsIndeterminate = true, Width = 260, HorizontalAlignment = HorizontalAlignment.Left },
                new FluentAvalonia.UI.Controls.InfoBar
                {
                    IsOpen = true,
                    Severity = FluentAvalonia.UI.Controls.InfoBarSeverity.Informational,
                    Message = "InfoBar 提示条示例：与 ClassIsland 的提示栏一致。"
                }
            }
        }));

        panel.Children.Add(Section("日期与选择", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new CalendarDatePicker { SelectedDate = new global::System.DateTime(2026, 9, 1), Width = 200, HorizontalAlignment = HorizontalAlignment.Left },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 12,
                    Children =
                    {
                        new RadioButton { Content = "选项一", IsChecked = true, GroupName = "gallery" },
                        new RadioButton { Content = "选项二", GroupName = "gallery" }
                    }
                }
            }
        }));

        var tabs = new TabControl { Width = 380, HorizontalAlignment = HorizontalAlignment.Left };
        tabs.Items.Add(new TabItem { Header = "常规", Content = new TextBlock { Text = "选项卡内容一" } });
        tabs.Items.Add(new TabItem { Header = "高级", Content = new TextBlock { Text = "选项卡内容二" } });
        panel.Children.Add(Section("选项卡", tabs));

        panel.Children.Add(Section("列表与卡片", new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("260,*"),
            Children =
            {
                new ListBox
                {
                    ItemsSource = new[] { "列表项一", "列表项二", "列表项三" },
                    SelectedIndex = 0
                },
                new Border
                {
                    [global::Avalonia.Controls.Grid.ColumnProperty] = 1,
                    Margin = new global::Avalonia.Thickness(16, 0, 0, 0),
                    Padding = new global::Avalonia.Thickness(16),
                    CornerRadius = new global::Avalonia.CornerRadius(8),
                    BorderThickness = new global::Avalonia.Thickness(1),
                    BorderBrush = global::Avalonia.Media.Brushes.DimGray,
                    Child = new StackPanel
                    {
                        Spacing = 6,
                        Children =
                        {
                            new TextBlock { Text = "卡片标题", FontWeight = global::Avalonia.Media.FontWeight.SemiBold },
                            new TextBlock { Text = "卡片正文，用于设置页分组与插件卡片。" },
                            new ProgressBar { Value = 62, Height = 6 }
                        }
                    }
                }
            }
        }));

        Content = new ScrollViewer { Content = panel };
    }

    private static Border Section(string title, Control content) =>
        new()
        {
            Padding = new global::Avalonia.Thickness(16),
            CornerRadius = new global::Avalonia.CornerRadius(8),
            BorderThickness = new global::Avalonia.Thickness(1),
            BorderBrush = global::Avalonia.Media.Brushes.DimGray,
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = title, FontWeight = global::Avalonia.Media.FontWeight.SemiBold },
                    content
                }
            }
        };
}