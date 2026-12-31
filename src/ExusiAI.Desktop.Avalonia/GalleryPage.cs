using System;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;

namespace ExusiAI.Desktop.Avalonia;

internal sealed class GalleryPage : UserControl
{
    private const double MaxContentWidth = 960;

    public GalleryPage()
    {
        var panel = new StackPanel { Spacing = 16 };
        panel.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                Ui.Label("控件库", "pageTitle"),
                Ui.Label("FluentAvalonia 主题下的基础控件，用于与 ClassIsland 的视觉对齐检查。", "secondary"),
            },
        });

        panel.Children.Add(Section("按钮", new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 8,
            Children =
            {
                new Button { Content = "默认按钮" },
                new Button { Content = "强调按钮" }.WithClass("accent"),
                new Button { Content = "禁用按钮", IsEnabled = false },
            },
        }));

        panel.Children.Add(Section("输入", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBox { Watermark = "单行输入框" },
                new ComboBox { ItemsSource = new[] { "选项 A", "选项 B", "选项 C" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 200 },
                new Slider { Minimum = 0, Maximum = 100, Value = 40, Width = 260, HorizontalAlignment = HorizontalAlignment.Left },
                new ToggleSwitch { Content = "开关", IsChecked = true, HorizontalAlignment = HorizontalAlignment.Left },
            },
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
                    Message = "InfoBar 提示条示例：与 ClassIsland 的提示栏一致。",
                },
            },
        }));

        panel.Children.Add(Section("日期与选择", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new CalendarDatePicker { SelectedDate = new DateTime(2026, 9, 1), Width = 200, HorizontalAlignment = HorizontalAlignment.Left },
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    ItemSpacing = 12,
                    Children =
                    {
                        new RadioButton { Content = "选项一", IsChecked = true, GroupName = "gallery" },
                        new RadioButton { Content = "选项二", GroupName = "gallery" },
                    },
                },
            },
        }));

        var tabs = new TabControl { Width = 380, HorizontalAlignment = HorizontalAlignment.Left };
        tabs.Items.Add(new TabItem { Header = "常规", Content = new TextBlock { Text = "选项卡内容一" } });
        tabs.Items.Add(new TabItem { Header = "高级", Content = new TextBlock { Text = "选项卡内容二" } });
        panel.Children.Add(Section("选项卡", tabs));

        var card = Ui.Card(new StackPanel
        {
            Spacing = 6,
            Children =
            {
                Ui.Label("卡片标题", "cardTitle"),
                Ui.Label("卡片正文，用于设置页分组与插件卡片。", "body"),
                new ProgressBar { Value = 62, Height = 6 },
            },
        });
        card.Margin = new global::Avalonia.Thickness(16, 0, 0, 0);

        panel.Children.Add(Section("列表与卡片", new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("240,*"),
            Children =
            {
                new ListBox
                {
                    ItemsSource = new[] { "列表项一", "列表项二", "列表项三" },
                    SelectedIndex = 0,
                },
                card,
            },
        }));
        Grid.SetColumn(card, 1);

        panel.Children.Add(FocusAndErrorSection());

        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Border
            {
                MaxWidth = MaxContentWidth,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new global::Avalonia.Thickness(28, 24, 28, 24),
                Child = panel,
            },
        };
    }

    private static Border FocusAndErrorSection()
    {
        var focusTarget = new TextBox
        {
            Text = "示例文本",
            Watermark = "输入内容后按 Tab，或点击下方按钮查看焦点环",
        };
        AutomationProperties.SetName(focusTarget, "焦点示例输入框");

        var focusButton = new Button { Content = "聚焦上面的输入框", HorizontalAlignment = HorizontalAlignment.Left };
        focusButton.Click += (_, _) => focusTarget.Focus();
        AutomationProperties.SetName(focusButton, "聚焦焦点示例输入框");

        var errorInput = new TextBox
        {
            Text = "student@invalid",
            Watermark = "邮箱地址",
        };
        AutomationProperties.SetName(errorInput, "错误状态输入框");
        DataValidationErrors.SetError(errorInput, new DataValidationException("错误示例：请输入完整的邮箱地址。"));

        var body = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                Ui.Label("键盘焦点", "cardTitle"),
                Ui.Label("按 Tab 可在控件间移动；点击按钮会把焦点移到上方输入框，以便检查 Fluent 焦点环。", "secondary"),
                focusTarget,
                focusButton,
                Ui.Label("错误状态", "cardTitle"),
                Ui.Label("无效输入会通过 DataValidationErrors 呈现错误样式与提示。", "secondary"),
                errorInput,
                Ui.Label("错误示例：请输入完整的邮箱地址。", "danger"),
                new FluentAvalonia.UI.Controls.InfoBar
                {
                    IsOpen = true,
                    Severity = FluentAvalonia.UI.Controls.InfoBarSeverity.Error,
                    Title = "保存失败",
                    Message = "错误反馈示例：输入内容不符合要求，请修改后再试。",
                },
            },
        };

        return Section("焦点与错误", body);
    }

    private static Border Section(string title, Control content)
    {
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(Ui.Label(title, "sectionTitle"));
        body.Children.Add(new Border { Height = 1 }
            .Themed(Border.BackgroundProperty, "ExusiDividerBrush"));
        body.Children.Add(content);
        return Ui.Card(body);
    }
}
