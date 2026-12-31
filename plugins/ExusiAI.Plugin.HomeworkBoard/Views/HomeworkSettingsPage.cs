using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ExusiAI.Plugin.HomeworkBoard.Editing;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>
/// 作业设置页。既可独立作为插件页，也可内嵌在编辑页的设置弹层里。
/// 独立页与弹层都是「修改立即生效并自动保存」，不再显示只对编辑页选区有意义的格式色板。
/// </summary>
internal sealed class HomeworkSettingsPage : UserControl, IDisposable
{
    private static readonly FontFamily UiFont = new("Microsoft YaHei UI");
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#A8A8B2"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#E96060"));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#5B9BFF"));
    private static readonly IBrush CardBrush = new SolidColorBrush(Color.Parse("#24242D"));
    private static readonly IBrush OutlineBrush = new SolidColorBrush(Color.Parse("#35353D"));
    private static readonly IBrush SelectedCardBrush = new SolidColorBrush(Color.Parse("#2C3550"));
    private static readonly IBrush IdleCardBrush = new SolidColorBrush(Color.Parse("#20202A"));
    private static readonly IBrush PreviewForeground = new SolidColorBrush(Color.Parse("#D8D8DE"));

    private readonly HomeworkBoardSession session;
    private readonly bool showPageTitle;

    private readonly TextBox classNameBox;
    private readonly TextBlock subjectCounter;
    private readonly StackPanel subjectListHost;
    private readonly TextBox newSubjectBox;
    private readonly Button addSubjectButton;
    private readonly Dictionary<string, CheckBox> subjectChecks = new(StringComparer.Ordinal);
    private string subjectSignature = string.Empty;

    private readonly List<TemplateChoice> templateChoices = [];

    private readonly Slider fontSlider;
    private readonly TextBlock fontValue;
    private readonly TextBlock fontScaleSample;
    private readonly Button fontResetButton;

    private readonly ToggleSwitch headerSwitch;
    private readonly ToggleSwitch swipeSwitch;
    private readonly ToggleSwitch rememberSwitch;
    private readonly ToggleSwitch topmostSwitch;
    private readonly ToggleSwitch exitButtonSwitch;

    private readonly StackPanel previewContent;
    private readonly ComboBox screenCombo;
    private readonly TextBlock screenNote;
    private string screenSignature = string.Empty;
    private bool updatingScreenChoices;

    private readonly TextBlock saveStatusText;
    private readonly Button retryButton;
    private readonly Button recoveryButton;
    private readonly TextBlock noticeText;
    private readonly TextBlock pathText;
    private readonly TextBlock copyStatusText;
    private readonly Button copyPathButton;
    private readonly TextBlock resetStatusText;

    private readonly Grid columns;
    private readonly StackPanel leftColumn;
    private readonly StackPanel rightColumn;
    private bool columnsStacked;
    private bool suppress;
    private bool recovering;
    private bool disposed;

    public HomeworkSettingsPage(
        HomeworkBoardSession session,
        bool showPageTitle = true,
        Action<Func<RichTextBuffer, int, int, bool>>? applyFormat = null)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.showPageTitle = showPageTitle;
        // applyFormat 保留为兼容旧调用；格式操作现在只存在于编辑页的明确选区上。
        _ = applyFormat;

        classNameBox = new TextBox
        {
            MinHeight = TouchStyles.TargetSize,
            FontSize = 20,
            Watermark = "例如：高一（3）班",
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(classNameBox, "班级名称");
        classNameBox.LostFocus += (_, _) => ApplyClassName();
        classNameBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ApplyClassName();
                e.Handled = true;
            }
        };

        subjectCounter = new TextBlock
        {
            FontSize = 15,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        subjectListHost = new StackPanel { Spacing = 6 };

        newSubjectBox = new TextBox
        {
            MinHeight = TouchStyles.TargetSize,
            MinWidth = 200,
            FontSize = 16,
            Watermark = "新科目名（1–12 字）",
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(newSubjectBox, "自定义科目名称");
        newSubjectBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                AddCustomSubjectFromText();
                e.Handled = true;
            }
        };

        addSubjectButton = TouchStyles.Button("添加自定义科目", 168, TouchStyles.TargetSize);
        AutomationProperties.SetName(addSubjectButton, "添加自定义科目");
        addSubjectButton.Click += (_, _) => AddCustomSubjectFromText();

        fontSlider = new Slider
        {
            Minimum = 0.6,
            Maximum = 1.6,
            TickFrequency = 0.05,
            IsSnapToTickEnabled = true,
            MinHeight = TouchStyles.TargetSize,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(fontSlider, "全局字号倍率");
        fontValue = new TextBlock
        {
            FontSize = 18,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        fontScaleSample = new TextBlock
        {
            Text = "字号示意：1.00 倍时这行字的大小",
            FontSize = 16,
            FontFamily = UiFont,
            Foreground = PreviewForeground,
            TextWrapping = TextWrapping.Wrap,
        };
        fontResetButton = TouchStyles.Button("重置为 1.00", 120, 40);
        fontResetButton.FontSize = 14;
        fontResetButton.Click += (_, _) =>
        {
            if (!suppress && !disposed)
            {
                session.UpdateSettings(settings => settings.FontScale = 1.0);
            }
        };
        fontSlider.PropertyChanged += (_, args) =>
        {
            if (args.Property != RangeBase.ValueProperty || suppress || disposed)
            {
                return;
            }

            UpdateFontValue(fontSlider.Value);
            session.UpdateSettings(settings => settings.FontScale = fontSlider.Value);
        };

        headerSwitch = Switch("显示页眉");
        headerSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!suppress && !disposed)
            {
                session.UpdateSettings(settings => settings.ShowHeader = headerSwitch.IsChecked == true);
            }
        };
        swipeSwitch = Switch("滑动切日期");
        swipeSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!suppress && !disposed)
            {
                session.UpdateSettings(settings => settings.AllowSwipeDate = swipeSwitch.IsChecked == true);
            }
        };
        rememberSwitch = Switch("记住上次日期");
        rememberSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!suppress && !disposed)
            {
                session.UpdateSettings(settings => settings.RememberLastDate = rememberSwitch.IsChecked == true);
            }
        };
        topmostSwitch = Switch("全屏时窗口置顶");
        topmostSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!suppress && !disposed)
            {
                session.UpdateSettings(settings => settings.AlwaysOnTop = topmostSwitch.IsChecked == true);
            }
        };
        exitButtonSwitch = Switch("显示退出按钮");
        exitButtonSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!suppress && !disposed)
            {
                session.UpdateSettings(settings => settings.ShowExitButton = exitButtonSwitch.IsChecked == true);
            }
        };

        previewContent = new StackPanel { Spacing = 6 };

        screenCombo = new ComboBox
        {
            MinHeight = TouchStyles.TargetSize,
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(screenCombo, "全屏显示屏幕");
        screenCombo.SelectionChanged += (_, _) =>
        {
            if (suppress || updatingScreenChoices || disposed || screenCombo.SelectedIndex < 0)
            {
                return;
            }

            var index = screenCombo.SelectedIndex;
            if (index == session.Settings.TargetScreenIndex)
            {
                return;
            }

            session.UpdateSettings(settings => settings.TargetScreenIndex = index);
        };
        screenNote = new TextBlock
        {
            FontSize = 14,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };

        saveStatusText = new TextBlock
        {
            FontSize = 15,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        retryButton = TouchStyles.Button("重试保存", 112, 44);
        retryButton.FontSize = 14;
        retryButton.Margin = new Thickness(8, 0, 0, 0);
        retryButton.IsVisible = false;
        retryButton.Click += async (_, _) =>
        {
            try
            {
                if (!session.IsDayWritable || !session.IsSettingsWritable) session.Load();
                else await session.RetrySaveAsync();
            }
            catch (Exception ex)
            {
                noticeText!.Text = "操作未完成：" + ex.Message;
                noticeText.IsVisible = true;
            }
        };
        recoveryButton = TouchStyles.Button("恢复设置…", 136, 48);
        recoveryButton.FontSize = 14;
        recoveryButton.Margin = new Thickness(8, 0, 0, 0);
        recoveryButton.IsVisible = false;
        recoveryButton.Click += async (_, _) => await RecoverFromFileAsync();
        noticeText = new TextBlock
        {
            FontSize = 15,
            Foreground = DangerBrush,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };

        pathText = new TextBlock
        {
            Text = session.Store.Root,
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
        };
        copyStatusText = new TextBlock
        {
            FontSize = 14,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        copyPathButton = TouchStyles.Button("复制路径", 104, 44);
        copyPathButton.FontSize = 14;
        copyPathButton.Click += async (_, _) => await CopyDataPathAsync();
        resetStatusText = new TextBlock
        {
            FontSize = 14,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };

        leftColumn = new StackPanel { Spacing = 10 };
        leftColumn.Children.Add(BuildTemplatesSection());
        leftColumn.Children.Add(BuildClassNameSection());
        leftColumn.Children.Add(BuildSubjectsSection());

        rightColumn = new StackPanel { Spacing = 10 };
        rightColumn.Children.Add(BuildFontSection());
        rightColumn.Children.Add(BuildPreviewSection());
        rightColumn.Children.Add(BuildOptionsSection());
        rightColumn.Children.Add(BuildScreenSection());

        columns = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("3*,2*"),
            ColumnSpacing = 12,
        };
        columns.Children.Add(leftColumn);
        columns.Children.Add(rightColumn);
        Grid.SetColumn(rightColumn, 1);
        ApplyColumnLayout(true);
        columns.SizeChanged += (_, e) => ApplyColumnLayout(e.NewSize.Width < 820);

        var body = new StackPanel { Spacing = 10 };
        if (showPageTitle)
        {
            body.Children.Add(PageTitle(
                "作业设置",
                "这些设置作用于所有日期，保存在插件自己的数据目录。修改立即生效并自动保存，没有需要手动确认的步骤。"));
        }

        body.Children.Add(BuildStatusArea());
        body.Children.Add(columns);
        body.Children.Add(BuildStorageSection());
        body.Children.Add(BuildResetSection());

        Content = new ScrollViewer
        {
            Padding = new Thickness(4, 4, 12, 12),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalContentAlignment = VerticalAlignment.Top,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = body,
        };

        session.Changed += OnSessionChanged;
        session.SaveStatusChanged += OnSaveStatusChanged;
        SyncFromSession();
    }

    private static ToggleSwitch Switch(string text) => new()
    {
        Content = text,
        OnContent = "开",
        OffContent = "关",
        MinHeight = 40,
        FontSize = 15,
        Margin = new Thickness(0, 0, 16, 4),
    };

    private Control BuildStatusArea()
    {
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        line.Children.Add(saveStatusText);
        var statusActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        statusActions.Children.Add(retryButton);
        statusActions.Children.Add(recoveryButton);
        Grid.SetColumn(statusActions, 1);
        line.Children.Add(statusActions);

        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(line);
        panel.Children.Add(noticeText);

        return new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1E1E26")),
            BorderBrush = OutlineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8),
            Child = panel,
        };
    }

    private Control BuildTemplatesSection()
    {
        var choices = new WrapPanel { Orientation = Orientation.Horizontal };
        choices.Children.Add(CreateTemplateChoice(
            LayoutTemplates.SixRowsTwoColumns,
            "六行两列（按科目逐行）",
            "默认排版。每科一行，左侧科目名、右侧作业内容。"));
        choices.Children.Add(CreateTemplateChoice(
            LayoutTemplates.TwoRowsThreeColumns,
            "二行三列（2x3 大分区）",
            "两行三列共六格，每格内部仍左窄右宽。"));
        choices.Children.Add(CreateTemplateChoice(
            LayoutTemplates.ThreeRowsTwoColumns,
            "三行两列（2列×3行）",
            "三行两列共六格，每格内部仍左窄右宽。"));

        return Card(
            "排版模板",
            new TextBlock
            {
                Text = "决定全屏看板与导出图片的分区；点选立即生效。编辑页仍按科目纵向排列。",
                FontSize = 14,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
            },
            choices);
    }

    private Button CreateTemplateChoice(string template, string title, string description)
    {
        var check = new TextBlock
        {
            FontSize = 14,
            Foreground = AccentBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        var content = new StackPanel { Spacing = 4 };
        content.Children.Add(BuildTemplateThumbnail(template));
        content.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 13,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(check);

        var button = new Button
        {
            Content = content,
            Width = 214,
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 10, 10),
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = IdleCardBrush,
            BorderBrush = OutlineBrush,
            BorderThickness = new Thickness(1),
        };
        button.Click += (_, _) =>
        {
            if (!suppress && !disposed)
            {
                session.SetTemplate(template);
            }
        };
        templateChoices.Add(new TemplateChoice(template, title, button, check));
        return button;
    }

    /// <summary>用最小的色块画模板的分区结构，不复制看板的渲染器，也不改任何作业数据。</summary>
    private static Control BuildTemplateThumbnail(string template)
    {
        var columns = LayoutTemplates.Columns(template);
        var grid = new Grid { Height = 76, ColumnSpacing = 3, RowSpacing = 3 };
        switch (columns)
        {
            case 3:
                grid.ColumnDefinitions = new ColumnDefinitions("*,*,*");
                grid.RowDefinitions = new RowDefinitions("*,*");
                break;
            case 2:
                grid.ColumnDefinitions = new ColumnDefinitions("*,*");
                grid.RowDefinitions = new RowDefinitions("*,*,*");
                break;
            default:
                grid.ColumnDefinitions = new ColumnDefinitions("*");
                grid.RowDefinitions = new RowDefinitions("*,*,*,*,*,*");
                break;
        }

        for (var i = 0; i < 6; i++)
        {
            var cell = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions(columns == 1 ? "28*,72*" : "32*,68*"),
                ColumnSpacing = 2,
            };
            cell.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse("#5C7DB8")),
                CornerRadius = new CornerRadius(2),
            });
            var line = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#3D4455")),
                CornerRadius = new CornerRadius(2),
            };
            Grid.SetColumn(line, 1);
            cell.Children.Add(line);
            grid.Children.Add(cell);
            Grid.SetRow(cell, i / columns);
            Grid.SetColumn(cell, i % columns);
        }

        return grid;
    }

    private Control BuildClassNameSection() => Card(
        "班级名称",
        new TextBlock
        {
            Text = "显示在页眉和导出图片里；修改后失焦或按回车即保存。",
            FontSize = 14,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        },
        classNameBox);

    private Control BuildSubjectsSection()
    {
        var intro = new TextBlock
        {
            Text = "勾选要在编辑页和看板里显示的科目，最多 6 门。名称修改后点「改名」或按回车；内置科目清空名字再改名即恢复默认名。删除自定义科目不会删掉历史作业。",
            FontSize = 14,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        var addRow = new WrapPanel { Orientation = Orientation.Horizontal };
        newSubjectBox.Margin = new Thickness(0, 0, 8, 6);
        addRow.Children.Add(newSubjectBox);
        addRow.Children.Add(addSubjectButton);

        return Card("科目与启用", intro, subjectCounter, subjectListHost, addRow);
    }

    private Control BuildFontSection()
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 4) };
        row.Children.Add(fontValue);
        Grid.SetColumn(fontResetButton, 1);
        row.Children.Add(fontResetButton);

        var preview = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1B1B22")),
            BorderBrush = OutlineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6),
            Child = fontScaleSample,
        };

        return Card(
            "字号倍率",
            new TextBlock
            {
                Text = "缩放看板、导出图片与上面的示意字号（0.60–1.60 倍，步进 0.05）。不改变保存的文字内容。",
                FontSize = 14,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
            },
            fontSlider,
            row,
            preview,
            new TextBlock
            {
                Text = "加粗、文字颜色、高亮等格式，请在「每日作业」编辑页选中文字后设置；独立设置页不提供无目标色板。",
                FontSize = 13,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
    }

    private Control BuildPreviewSection()
    {
        var preview = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1B1B22")),
            BorderBrush = OutlineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = previewContent,
        };
        return Card(
            "即时预览",
            preview,
            new TextBlock
            {
                Text = "示意随模板、字号倍率和页眉开关更新；不改变任何已保存内容，也不替代全屏看板。",
                FontSize = 13,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
    }

    private Control BuildOptionsSection()
    {
        var switches = new WrapPanel { Orientation = Orientation.Horizontal };
        switches.Children.Add(headerSwitch);
        switches.Children.Add(swipeSwitch);
        switches.Children.Add(rememberSwitch);
        switches.Children.Add(topmostSwitch);
        switches.Children.Add(exitButtonSwitch);
        return Card(
            "展示行为",
            new TextBlock
            {
                Text = "全部开关修改后立即生效并自动保存。",
                FontSize = 14,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
            },
            switches);
    }

    private Control BuildScreenSection() => Card(
        "全屏屏幕",
        new TextBlock
        {
            Text = "选择「全屏展示」使用的屏幕。列表来自当前宿主提供的真实显示器；只有一块屏幕时无需选择。",
            FontSize = 14,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        },
        screenCombo,
        screenNote);

    private Control BuildStorageSection()
    {
        var copyRow = new WrapPanel { Orientation = Orientation.Horizontal };
        copyRow.Children.Add(copyPathButton);
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = "作业与设置保存在插件自己的数据目录，下面只读展示当前路径。",
            FontSize = 14,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(pathText);
        panel.Children.Add(copyRow);
        panel.Children.Add(copyStatusText);
        return Card("数据目录", panel);
    }

    private Control BuildResetSection()
    {
        var reset = TouchStyles.Button("恢复默认设置", 168);
        reset.Click += (_, _) => ResetDefaults();
        AutomationProperties.SetName(reset, "恢复默认显示设置");
        return Card(
            "恢复默认设置",
            new TextBlock
            {
                Text = "只恢复排版模板、字号倍率、全屏屏幕和展示行为为默认值。不会清空班级名称、启用科目、科目名称或自定义科目，也不会改动或删除任何一天的作业内容。",
                FontSize = 14,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
            },
            reset,
            resetStatusText);
    }

    private static Control PageTitle(string title, string description)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 26,
            FontWeight = FontWeight.SemiBold,
        });
        panel.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 15,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        return panel;
    }

    private static Border Card(string title, params Control[] children)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
        });
        foreach (var child in children)
        {
            panel.Children.Add(child);
        }

        return new Border
        {
            Background = CardBrush,
            BorderBrush = OutlineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Child = panel,
        };
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (disposed)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!disposed)
                {
                    SyncFromSession();
                }
            });
            return;
        }

        SyncFromSession();
    }

    private void OnSaveStatusChanged(object? sender, EventArgs e)
    {
        if (disposed)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateStatusDisplay);
            return;
        }

        UpdateStatusDisplay();
    }

    private void SyncFromSession()
    {
        if (disposed)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(SyncFromSession);
            return;
        }

        suppress = true;
        try
        {
            var settings = session.Settings;
            if (!classNameBox.IsFocused && !string.Equals(classNameBox.Text, settings.ClassName, StringComparison.Ordinal))
            {
                classNameBox.Text = settings.ClassName;
            }

            EnsureSubjectRows(settings);
            var enabledCount = settings.VisibleSubjects.Count;
            var atLimit = enabledCount >= SubjectCatalog.VisibleCount;
            subjectCounter.Text = "已选 " + enabledCount.ToString(CultureInfo.InvariantCulture) + " / "
                + SubjectCatalog.VisibleCount.ToString(CultureInfo.InvariantCulture) + " 门"
                + (atLimit ? "。已达上限：先取消一门，才能再启用其他科目。" : "，最多同时启用 " + SubjectCatalog.VisibleCount.ToString(CultureInfo.InvariantCulture) + " 门。");
            foreach (var (id, check) in subjectChecks)
            {
                var enabled = settings.VisibleSubjects.Contains(id, StringComparer.OrdinalIgnoreCase);
                if (check.IsChecked != enabled)
                {
                    check.IsChecked = enabled;
                }

                check.IsEnabled = enabled || !atLimit;
                ToolTip.SetTip(check, !enabled && atLimit ? "已达 6 门上限：先取消一门再启用这项。" : null);
            }

            UpdateTemplateSelection(settings.Template);

            var scale = Math.Clamp(settings.FontScale, 0.6, 1.6);
            if (Math.Abs(fontSlider.Value - scale) > 0.0001)
            {
                fontSlider.Value = scale;
            }

            UpdateFontValue(scale);

            headerSwitch.IsChecked = settings.ShowHeader;
            swipeSwitch.IsChecked = settings.AllowSwipeDate;
            rememberSwitch.IsChecked = settings.RememberLastDate;
            topmostSwitch.IsChecked = settings.AlwaysOnTop;
            exitButtonSwitch.IsChecked = settings.ShowExitButton;

            columns.IsEnabled = session.IsDayWritable && session.IsSettingsWritable;
            retryButton.Content = columns.IsEnabled ? "重试保存" : "重新读取";
            pathText.Text = session.Store.Root;
            RefreshScreenChoices();
        }
        finally
        {
            suppress = false;
        }

        UpdateLivePreview();
        UpdateStatusDisplay();
    }

    private void UpdateTemplateSelection(string template)
    {
        foreach (var choice in templateChoices)
        {
            var selected = string.Equals(choice.Template, template, StringComparison.Ordinal);
            choice.Check.Text = selected ? "✓ 已选择" : string.Empty;
            choice.Button.BorderBrush = selected ? AccentBrush : OutlineBrush;
            choice.Button.BorderThickness = selected ? new Thickness(2) : new Thickness(1);
            choice.Button.Background = selected ? SelectedCardBrush : IdleCardBrush;
            AutomationProperties.SetName(
                choice.Button,
                "排版模板 " + choice.Title + (selected ? "，已选择" : "，未选择"));
        }
    }

    private void UpdateFontValue(double scale)
    {
        fontValue.Text = scale.ToString("0.00", CultureInfo.InvariantCulture) + " 倍";
        fontScaleSample.FontSize = Math.Clamp(16 * scale, 10, 30);
    }

    private void EnsureSubjectRows(BoardSettings settings)
    {
        var subjects = SubjectCatalog.Resolve(settings);
        var signature = string.Join("\n", subjects.Select(subject => subject.Id + "=" + subject.Name));
        if (string.Equals(signature, subjectSignature, StringComparison.Ordinal))
        {
            return;
        }

        subjectSignature = signature;
        subjectChecks.Clear();
        subjectListHost.Children.Clear();

        foreach (var subject in subjects)
        {
            var id = subject.Id;
            var isBuiltin = SubjectCatalog.Find(id) is not null;
            var check = new CheckBox
            {
                IsChecked = settings.VisibleSubjects.Contains(id, StringComparer.OrdinalIgnoreCase),
                MinHeight = TouchStyles.TargetSize,
                MinWidth = 48,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(check, "启用科目 " + subject.Name);
            ToolTip.SetTip(check, "启用或停用 " + subject.Name);
            check.IsCheckedChanged += (_, _) =>
            {
                if (suppress || disposed)
                {
                    return;
                }

                if (!session.ToggleSubject(id))
                {
                    SyncFromSession();
                }
            };
            subjectChecks[id] = check;

            var nameBox = new TextBox
            {
                Text = subject.Name,
                MinHeight = TouchStyles.TargetSize,
                FontSize = 16,
                Watermark = isBuiltin ? "留空恢复默认名" : "科目名称",
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(nameBox, "科目名称 " + subject.Name);

            var rename = TouchStyles.Button("改名", 64, TouchStyles.TargetSize);
            AutomationProperties.SetName(rename, "科目改名 " + subject.Name);
            rename.Click += (_, _) =>
            {
                if (suppress || disposed)
                {
                    return;
                }

                if (!session.RenameSubject(id, nameBox.Text ?? string.Empty))
                {
                    SyncFromSession();
                }
            };

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 6 };
            row.Children.Add(check);
            Grid.SetColumn(nameBox, 1);
            row.Children.Add(nameBox);
            Grid.SetColumn(rename, 2);
            row.Children.Add(rename);

            if (isBuiltin)
            {
                var kind = new TextBlock
                {
                    Text = "内置",
                    FontSize = 13,
                    Foreground = MutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(2, 0, 0, 0),
                };
                Grid.SetColumn(kind, 3);
                row.Children.Add(kind);
            }
            else
            {
                var remove = TouchStyles.Button("删除", 64, TouchStyles.TargetSize);
                AutomationProperties.SetName(remove, "删除自定义科目 " + subject.Name);
                remove.Click += (_, _) =>
                {
                    if (!suppress && !disposed && !session.RemoveCustomSubject(id))
                    {
                        SyncFromSession();
                    }
                };
                Grid.SetColumn(remove, 3);
                row.Children.Add(remove);
            }

            subjectListHost.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse("#1E1E26")),
                BorderBrush = OutlineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 6),
                Child = row,
            });
        }
    }

    private void RefreshScreenChoices()
    {
        if (disposed)
        {
            return;
        }

        var screens = TopLevel.GetTopLevel(this)?.Screens?.All;
        var labels = new List<string>();
        if (screens is not null)
        {
            for (var i = 0; i < screens.Count; i++)
            {
                var screen = screens[i];
                var primary = screen.IsPrimary ? " · 主屏" : string.Empty;
                var displayName = string.IsNullOrWhiteSpace(screen.DisplayName) ? string.Empty : " · " + screen.DisplayName;
                labels.Add(
                    "第 " + (i + 1).ToString(CultureInfo.InvariantCulture) + " 块 · "
                    + screen.Bounds.Width.ToString(CultureInfo.InvariantCulture) + "×"
                    + screen.Bounds.Height.ToString(CultureInfo.InvariantCulture) + primary + displayName);
            }
        }

        var index = session.Settings.TargetScreenIndex;
        var signature = string.Join("\n", labels) + "|" + index.ToString(CultureInfo.InvariantCulture);
        if (string.Equals(signature, screenSignature, StringComparison.Ordinal))
        {
            return;
        }

        screenSignature = signature;
        updatingScreenChoices = true;
        try
        {
            if (labels.Count == 0)
            {
                screenCombo.ItemsSource = new[] { "当前无法读取显示器信息" };
                screenCombo.SelectedIndex = -1;
                screenCombo.IsEnabled = false;
                screenNote.Text = "宿主未提供显示器信息；保留第 " + (index + 1).ToString(CultureInfo.InvariantCulture)
                    + " 块屏幕的设置（默认主屏）。";
                return;
            }

            screenCombo.ItemsSource = labels;
            screenCombo.IsEnabled = true;
            if (index >= 0 && index < labels.Count)
            {
                screenCombo.SelectedIndex = index;
                screenNote.Text = "全屏展示时在第 " + (index + 1).ToString(CultureInfo.InvariantCulture)
                    + " 块屏幕上打开（" + (screens![index].IsPrimary ? "主屏" : "非主屏") + "）。";
            }
            else
            {
                screenCombo.SelectedIndex = -1;
                screenNote.Text = "设置指向第 " + (index + 1).ToString(CultureInfo.InvariantCulture)
                    + " 块屏幕，但本机只报告了 " + labels.Count.ToString(CultureInfo.InvariantCulture)
                    + " 块。保留原设置；可从列表重新选择。";
            }
        }
        finally
        {
            updatingScreenChoices = false;
        }
    }

    private void UpdateLivePreview()
    {
        if (disposed)
        {
            return;
        }

        var settings = session.Settings;
        previewContent.Children.Clear();

        if (settings.ShowHeader)
        {
            var className = string.IsNullOrWhiteSpace(settings.ClassName) ? "班级" : settings.ClassName;
            previewContent.Children.Add(new TextBlock
            {
                Text = className + " · 每日作业",
                FontSize = Math.Clamp(19 * settings.FontScale, 12, 30),
                FontFamily = UiFont,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        previewContent.Children.Add(BuildTemplateThumbnail(settings.Template));
        previewContent.Children.Add(new TextBlock
        {
            Text = "字号 " + settings.FontScale.ToString("0.00", CultureInfo.InvariantCulture)
                + " 倍" + (settings.ShowHeader ? string.Empty : " · 页眉已隐藏") + " · 仅示意",
            FontSize = 13,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
        });
    }

    /// <summary>仅损坏状态可选的显式恢复入口；授权用户选择可信副本，保留原件，成功后显式重新读取解锁。</summary>
    private async Task RecoverFromFileAsync()
    {
        if (disposed || recovering) return;
        var settingsCorrupt = session.SettingsLoadStatus == HomeworkReadStatus.Corrupt;
        var dayCorrupt = session.DayLoadStatus == HomeworkReadStatus.Corrupt;
        if (!settingsCorrupt && !dayCorrupt) return;
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null)
        {
            SetRecoveryNotice("当前窗口不可用，无法打开文件选择器；数据未改变。", true);
            return;
        }

        recovering = true;
        recoveryButton.IsEnabled = false;
        try
        {
            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = settingsCorrupt ? "选择有效的设置副本" : "选择有效的当天作业副本",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("JSON 或备份副本") { Patterns = new[] { "*.json", "*.bak", "*.bad", "*.txt" } },
                    FilePickerFileTypes.All,
                },
            });
            var file = files.FirstOrDefault();
            if (file is null || disposed) return;
            if (!file.Path.IsFile)
            {
                SetRecoveryNotice("所选位置不是本机文件，未作任何更改。", true);
                return;
            }

            var sourcePath = file.Path.LocalPath;
            var result = settingsCorrupt
                ? session.Store.TryRestoreSettingsFromFile(sourcePath)
                : session.Store.TryRestoreDayFromFile(session.CurrentDate, sourcePath);
            if (!result.Restored)
            {
                SetRecoveryNotice(result.Error ?? "显式恢复未完成，数据未改变。", true);
                return;
            }

            var reloaded = session.Load();
            var preserved = new[] { result.PreservedMainPath, result.PreservedBackupPath }
                .Where(path => !string.IsNullOrEmpty(path))
                .Select(path => Path.GetFileName(path!))
                .ToArray();
            var message = settingsCorrupt ? "已从所选文件验证并恢复设置。" : "已从所选文件验证并恢复当天作业。";
            if (preserved.Length > 0)
                message += " 原损坏文件已另存：" + string.Join("、", preserved) + "。";
            if (!reloaded)
                message += " 对应文件已恢复，但仍有其他数据只读；请按新的状态提示处理。";
            SetRecoveryNotice(message, false);
        }
        catch (Exception ex)
        {
            if (!disposed) SetRecoveryNotice("显式恢复未完成：" + ex.Message, true);
        }
        finally
        {
            recovering = false;
            if (!disposed)
            {
                recoveryButton.IsEnabled = true;
                UpdateRecoveryButton();
            }
        }
    }

    private void SetRecoveryNotice(string text, bool error)
    {
        noticeText.Text = text;
        noticeText.Foreground = error ? DangerBrush : MutedBrush;
        noticeText.IsVisible = true;
    }

    private void UpdateRecoveryButton()
    {
        var settingsCorrupt = session.SettingsLoadStatus == HomeworkReadStatus.Corrupt;
        var dayCorrupt = session.DayLoadStatus == HomeworkReadStatus.Corrupt;
        recoveryButton.IsVisible = settingsCorrupt || dayCorrupt;
        if (!recoveryButton.IsVisible)
        {
            recoveryButton.Content = "恢复设置…";
            return;
        }

        recoveryButton.Content = settingsCorrupt ? "恢复设置…" : "恢复当天作业…";
        var name = settingsCorrupt ? "从用户选择的有效文件显式恢复设置" : "从用户选择的有效文件显式恢复当天作业";
        AutomationProperties.SetName(recoveryButton, name);
        ToolTip.SetTip(recoveryButton, "仅在明确选择有效副本后恢复；原损坏文件会另存保留。文件选择器取消不会改变数据。");
    }

    private void UpdateStatusDisplay()
    {
        if (disposed)
        {
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateStatusDisplay);
            return;
        }

        UpdateRecoveryButton();
        var lastError = session.LastError;
        if (!string.IsNullOrWhiteSpace(lastError))
        {
            noticeText.Text = "操作未完成：" + lastError;
            noticeText.IsVisible = true;
        }
        else
        {
            noticeText.Text = string.Empty;
            noticeText.IsVisible = false;
        }

        var status = session.SaveStatus;
        if (!session.IsDayWritable || !session.IsSettingsWritable)
        {
            var readError = status.Error ?? lastError ?? "数据读取失败，当前仅可只读查看。";
            saveStatusText.Foreground = DangerBrush;
            saveStatusText.Text = "读取失败：" + ShortenError(readError);
            ToolTip.SetTip(saveStatusText, readError);
            retryButton.IsVisible = true;
            return;
        }

        switch (status.Phase)
        {
            case HomeworkSavePhase.Failed:
                var error = status.Error ?? lastError ?? "保存失败。";
                saveStatusText.Foreground = DangerBrush;
                saveStatusText.Text = "保存失败：" + ShortenError(error);
                ToolTip.SetTip(saveStatusText, error);
                retryButton.IsVisible = true;
                break;
            case HomeworkSavePhase.Pending:
                saveStatusText.Foreground = MutedBrush;
                saveStatusText.Text = "正在保存…";
                ToolTip.SetTip(saveStatusText, null);
                retryButton.IsVisible = false;
                break;
            case HomeworkSavePhase.Saved:
                saveStatusText.Foreground = MutedBrush;
                saveStatusText.Text = status.SavedAt is { } saved
                    ? "已保存 " + saved.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                    : "已保存";
                ToolTip.SetTip(saveStatusText, null);
                retryButton.IsVisible = false;
                break;
            default:
                saveStatusText.Foreground = MutedBrush;
                saveStatusText.Text = "修改会立即生效并自动保存。";
                ToolTip.SetTip(saveStatusText, null);
                retryButton.IsVisible = false;
                break;
        }
    }

    private static string ShortenError(string error)
    {
        const int limit = 120;
        return error.Length <= limit ? error : error[..limit] + "…";
    }

    private void ApplyColumnLayout(bool stack)
    {
        if (stack == columnsStacked)
        {
            return;
        }

        columnsStacked = stack;
        if (stack)
        {
            columns.ColumnDefinitions = new ColumnDefinitions("*");
            columns.ColumnSpacing = 0;
            columns.RowDefinitions = new RowDefinitions("Auto,Auto");
            Grid.SetColumn(leftColumn, 0);
            Grid.SetRow(leftColumn, 0);
            Grid.SetColumn(rightColumn, 0);
            Grid.SetRow(rightColumn, 1);
            rightColumn.Margin = new Thickness(0, 10, 0, 0);
        }
        else
        {
            columns.ColumnDefinitions = new ColumnDefinitions("3*,2*");
            columns.ColumnSpacing = 12;
            columns.RowDefinitions = new RowDefinitions("Auto");
            Grid.SetColumn(leftColumn, 0);
            Grid.SetRow(leftColumn, 0);
            Grid.SetColumn(rightColumn, 1);
            Grid.SetRow(rightColumn, 0);
            rightColumn.Margin = new Thickness(0);
        }
    }

    private void ApplyClassName()
    {
        if (suppress || disposed)
        {
            return;
        }

        var text = (classNameBox.Text ?? string.Empty).Trim();
        if (string.Equals(text, session.Settings.ClassName, StringComparison.Ordinal))
        {
            if (!string.Equals(classNameBox.Text, text, StringComparison.Ordinal))
            {
                classNameBox.Text = text;
            }

            return;
        }

        session.UpdateSettings(settings => settings.ClassName = text);
    }

    private void AddCustomSubjectFromText()
    {
        if (suppress || disposed)
        {
            return;
        }

        if (session.AddCustomSubject(newSubjectBox.Text ?? string.Empty))
        {
            newSubjectBox.Text = string.Empty;
        }
        else
        {
            SyncFromSession();
        }
    }

    private void ResetDefaults()
    {
        if (suppress || disposed)
        {
            return;
        }

        session.UpdateSettings(settings =>
        {
            var defaults = new BoardSettings();
            settings.Template = defaults.Template;
            settings.FontScale = defaults.FontScale;
            settings.TargetScreenIndex = defaults.TargetScreenIndex;
            settings.ShowHeader = defaults.ShowHeader;
            settings.AllowSwipeDate = defaults.AllowSwipeDate;
            settings.RememberLastDate = defaults.RememberLastDate;
            settings.AlwaysOnTop = defaults.AlwaysOnTop;
            settings.ShowExitButton = defaults.ShowExitButton;
        });
        resetStatusText.Text = "已恢复模板、字号倍率、全屏屏幕和展示行为的默认值。班级、科目和作业内容未改动。";
    }

    private async Task CopyDataPathAsync()
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            copyStatusText.Foreground = DangerBrush;
            copyStatusText.Text = "当前窗口无法访问剪贴板。";
            return;
        }

        try
        {
            await clipboard.SetTextAsync(session.Store.Root);
            copyStatusText.Foreground = MutedBrush;
            copyStatusText.Text = "已复制数据目录路径。";
        }
        catch (Exception ex)
        {
            copyStatusText.Foreground = DangerBrush;
            copyStatusText.Text = "复制失败：" + ex.Message;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!disposed)
        {
            RefreshScreenChoices();
            UpdateLivePreview();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        session.Changed -= OnSessionChanged;
        session.SaveStatusChanged -= OnSaveStatusChanged;
    }

    private sealed record TemplateChoice(string Template, string Title, Button Button, TextBlock Check);
}
