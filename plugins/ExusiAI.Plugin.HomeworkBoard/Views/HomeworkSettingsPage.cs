using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ExusiAI.Plugin.HomeworkBoard.Editing;
using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard.Views;

/// <summary>
/// 作业看板设置页。所有控件按触屏尺寸构建，可直接在大屏上点点操作。
/// </summary>
internal sealed class HomeworkSettingsPage : UserControl, IDisposable
{
    private readonly HomeworkBoardSession session;
    private readonly TextBox classNameBox;
    private readonly TextBlock subjectCounter;
    private readonly WrapPanel subjectPanel;
    private readonly StackPanel subjectManagerHost;
    private readonly TextBox newSubjectBox;
    private string subjectSignature = string.Empty;
    private readonly Dictionary<string, ToggleButton> subjectButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly ToggleButton sixRowsButton;
    private readonly ToggleButton twoRowsButton;
    private readonly ToggleButton threeRowsButton;
    private readonly Slider fontSlider;
    private readonly TextBlock fontValue;
    private readonly TextBlock screenValue;
    private readonly ToggleSwitch headerSwitch;
    private readonly ToggleSwitch swipeSwitch;
    private readonly ToggleSwitch rememberSwitch;
    private readonly ToggleSwitch topmostSwitch;
    private readonly ToggleSwitch exitButtonSwitch;
    private readonly TextBlock statusText;
    private readonly bool showPageTitle;
    private readonly Action<Func<RichTextBuffer, int, int, bool>>? applyFormat;
    private bool suppress;

    // 宿主回收本页（缓存淘汰/插件停用）后置位，避免会话事件再操作已失效的控件。
    private bool disposed;

    private static readonly string[] TextColors =
    [
        "#E96060", "#E8A248", "#6EC88C", "#5CA0F0", "#AC84E8", "#FFFFFF",
    ];

    private static readonly string[] HighlightColors =
    [
        "#E96060", "#5CA0F0", "#AC84E8", "#6EC88C",
    ];

    public HomeworkSettingsPage(
        HomeworkBoardSession session,
        bool showPageTitle = true,
        Action<Func<RichTextBuffer, int, int, bool>>? applyFormat = null)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.showPageTitle = showPageTitle;
        this.applyFormat = applyFormat;

        classNameBox = new TextBox
        {
            MinHeight = TouchStyles.TargetSize,
            FontSize = 20,
            Watermark = "例如：高一（3）班",
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(classNameBox, "班级名称");
        classNameBox.LostFocus += (_, _) => ApplyClassName();

        subjectCounter = new TextBlock { FontSize = 16, Foreground = new SolidColorBrush(Color.Parse("#A8A8B2")) };

        sixRowsButton = TemplateButton("六行两列（按科目逐行）");
        twoRowsButton = TemplateButton("二行三列（2x3 大分区）");
        threeRowsButton = TemplateButton("三行两列（2列×3行）");
        sixRowsButton.Click += (_, _) => ApplyTemplate(LayoutTemplates.SixRowsTwoColumns);
        twoRowsButton.Click += (_, _) => ApplyTemplate(LayoutTemplates.TwoRowsThreeColumns);
        threeRowsButton.Click += (_, _) => ApplyTemplate(LayoutTemplates.ThreeRowsTwoColumns);

        fontSlider = new Slider
        {
            Minimum = 0.6,
            Maximum = 1.6,
            TickFrequency = 0.05,
            IsSnapToTickEnabled = true,
            MinHeight = TouchStyles.TargetSize,
            Width = 420,
        };
        AutomationProperties.SetName(fontSlider, "全局字号倍率");
        fontValue = new TextBlock { FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
        fontSlider.PropertyChanged += (_, args) =>
        {
            if (args.Property != RangeBase.ValueProperty || suppress)
            {
                return;
            }

            fontValue.Text = fontSlider.Value.ToString("0.00") + " 倍";
            session.UpdateSettings(settings => settings.FontScale = fontSlider.Value);
        };

        screenValue = new TextBlock { FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
        headerSwitch = Switch("显示页眉");
        headerSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!suppress)
            {
                session.UpdateSettings(settings => settings.ShowHeader = headerSwitch.IsChecked == true);
            }
        };

        swipeSwitch = Switch("滑动切日期");
        swipeSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!suppress)
            {
                session.UpdateSettings(settings => settings.AllowSwipeDate = swipeSwitch.IsChecked == true);
            }
        };

        rememberSwitch = Switch("记住上次日期");
        rememberSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!suppress)
            {
                session.UpdateSettings(settings => settings.RememberLastDate = rememberSwitch.IsChecked == true);
            }
        };

        topmostSwitch = Switch("全屏时窗口置顶");
        topmostSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!suppress)
            {
                session.UpdateSettings(settings => settings.AlwaysOnTop = topmostSwitch.IsChecked == true);
            }
        };

        exitButtonSwitch = Switch("显示退出按钮");
        exitButtonSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!suppress)
            {
                session.UpdateSettings(settings => settings.ShowExitButton = exitButtonSwitch.IsChecked == true);
            }
        };

        statusText = new TextBlock
        {
            FontSize = 15,
            Foreground = new SolidColorBrush(Color.Parse("#A8A8B2")),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        subjectPanel = new WrapPanel { Orientation = Orientation.Horizontal };
        subjectManagerHost = new StackPanel { Spacing = 4 };

        newSubjectBox = new TextBox
        {
            MinHeight = TouchStyles.TargetSize,
            FontSize = 16,
            Width = 220,
            Watermark = "新科目名（1–12 字）",
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(newSubjectBox, "自定义科目名称");

        var addSubject = TouchStyles.Button("添加自定义科目", 168, TouchStyles.TargetSize);
        AutomationProperties.SetName(addSubject, "添加自定义科目");
        addSubject.Click += (_, _) =>
        {
            if (session.AddCustomSubject(newSubjectBox.Text ?? string.Empty))
            {
                newSubjectBox.Text = string.Empty;
            }
            else
            {
                Refresh();
            }
        };

        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        addRow.Children.Add(newSubjectBox);
        addRow.Children.Add(addSubject);

        var reset = TouchStyles.Button("恢复默认设置", 180);
        reset.Click += (_, _) => ResetDefaults();

        // 紧凑两列 + 整体靠下：大屏上站着操作时上方区域够不到，
        // 两列把总高度压进一屏，ScrollViewer 再把内容贴到页面下沿。
        var fontRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        fontRow.Children.Add(fontSlider);
        fontRow.Children.Add(fontValue);

        var templatePanel = new WrapPanel { Orientation = Orientation.Horizontal };
        templatePanel.Children.Add(sixRowsButton);
        templatePanel.Children.Add(twoRowsButton);
        templatePanel.Children.Add(threeRowsButton);

        var left = new StackPanel { Spacing = 8 };
        left.Children.Add(Card("班级", classNameBox));
        left.Children.Add(Card("启用科目（最多 " + SubjectCatalog.VisibleCount + " 门）", subjectCounter, subjectPanel));
        left.Children.Add(Card("科目管理", SubjectManagerIntro(), subjectManagerHost, addRow));
        left.Children.Add(Card("排版模板", templatePanel));

        var right = new StackPanel { Spacing = 8 };
        right.Children.Add(Card("全局字号", fontRow));
        if (applyFormat is not null)
        {
            right.Children.Add(Card("文字样式（作用于当前科目选中文字或整段）", BuildStylePanel()));
        }

        var behavior = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
        };
        behavior.Children.Add(headerSwitch);
        Grid.SetColumn(swipeSwitch, 1);
        behavior.Children.Add(swipeSwitch);
        Grid.SetRow(rememberSwitch, 1);
        behavior.Children.Add(rememberSwitch);
        Grid.SetRow(topmostSwitch, 1);
        Grid.SetColumn(topmostSwitch, 1);
        behavior.Children.Add(topmostSwitch);
        Grid.SetRow(exitButtonSwitch, 2);
        behavior.Children.Add(exitButtonSwitch);
        right.Children.Add(Card("展示行为", behavior));
        right.Children.Add(Card("其他", reset, statusText));

        var columns = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("3*,2*"),
            ColumnSpacing = 12,
        };
        columns.Children.Add(left);
        Grid.SetColumn(right, 1);
        columns.Children.Add(right);

        var body = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Bottom };
        if (showPageTitle)
        {
            body.Children.Add(PageTitle("作业设置", "这些设置作用于所有日期，保存在插件自己的数据目录。"));
        }
        body.Children.Add(columns);

        Content = new ScrollViewer
        {
            Padding = new Avalonia.Thickness(4, 4, 12, 12),
            VerticalContentAlignment = VerticalAlignment.Bottom,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = body,
        };

        this.session.Changed += OnSessionChanged;
        Refresh();
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        if (disposed)
        {
            return;
        }

        // 会话保证在 UI 线程触发；这里再兜一次底，绝不在后台线程改控件。
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!disposed)
                {
                    Refresh();
                }
            });
            return;
        }

        Refresh();
    }

    /// <summary>宿主淘汰页面缓存或插件停用时解订阅，防止 session 长期持有已失效的页面。</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        session.Changed -= OnSessionChanged;
    }

    private void Refresh()
    {
        if (disposed)
        {
            return;
        }

        suppress = true;
        try
        {
            var settings = session.Settings;
            EnsureSubjectControls(settings);
            classNameBox.Text = settings.ClassName;
            foreach (var (id, toggle) in subjectButtons)
            {
                toggle.IsChecked = settings.VisibleSubjects.Contains(id, StringComparer.OrdinalIgnoreCase);
            }

            var count = settings.VisibleSubjects.Count;
            subjectCounter.Text = "已选 " + count + " / " + SubjectCatalog.VisibleCount + " 门，最多同时启用 " + SubjectCatalog.VisibleCount + " 门。";
            sixRowsButton.IsChecked = settings.Template == LayoutTemplates.SixRowsTwoColumns;
            twoRowsButton.IsChecked = settings.Template == LayoutTemplates.TwoRowsThreeColumns;
            threeRowsButton.IsChecked = settings.Template == LayoutTemplates.ThreeRowsTwoColumns;
            fontSlider.Value = settings.FontScale;
            fontValue.Text = settings.FontScale.ToString("0.00") + " 倍";
            screenValue.Text = "第 " + (settings.TargetScreenIndex + 1) + " 块屏幕";
            headerSwitch.IsChecked = settings.ShowHeader;
            swipeSwitch.IsChecked = settings.AllowSwipeDate;
            rememberSwitch.IsChecked = settings.RememberLastDate;
            topmostSwitch.IsChecked = settings.AlwaysOnTop;
            exitButtonSwitch.IsChecked = settings.ShowExitButton;
            statusText.Text = session.LastError ?? ("数据目录：" + session.Store.Root);
        }
        finally
        {
            suppress = false;
        }
    }

    /// <summary>
    /// 科目定义（id 或名字）变了才重建启用开关与科目管理行；
    /// 避免滑杆等普通刷新把正在输入的文字清掉。
    /// </summary>
    private void EnsureSubjectControls(BoardSettings settings)
    {
        var subjects = SubjectCatalog.Resolve(settings);
        var signature = string.Join("|", subjects.Select(subject => subject.Id + "=" + subject.Name));
        if (string.Equals(signature, subjectSignature, StringComparison.Ordinal))
        {
            return;
        }

        subjectSignature = signature;
        subjectButtons.Clear();
        subjectPanel.Children.Clear();
        foreach (var subject in subjects)
        {
            var toggle = new ToggleButton
            {
                Content = subject.Name,
                MinHeight = 44,
                Height = 44,
                MinWidth = 110,
                Margin = new Avalonia.Thickness(0, 0, 6, 6),
                FontSize = 16,
            };
            AutomationProperties.SetName(toggle, "启用科目 " + subject.Name);
            var id = subject.Id;
            toggle.Click += (_, _) => ToggleSubject(id);
            subjectButtons[id] = toggle;
            subjectPanel.Children.Add(toggle);
        }

        RebuildSubjectManager(settings);
    }

    private void RebuildSubjectManager(BoardSettings settings)
    {
        subjectManagerHost.Children.Clear();
        foreach (var subject in SubjectCatalog.Resolve(settings))
        {
            var isBuiltin = SubjectCatalog.Find(subject.Id) is not null;
            var id = subject.Id;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            var nameBox = new TextBox
            {
                Text = subject.Name,
                MinHeight = TouchStyles.TargetSize,
                FontSize = 16,
                Margin = new Avalonia.Thickness(0, 0, 6, 0),
                Watermark = isBuiltin ? "留空恢复默认名" : "科目名称",
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(nameBox, "科目名称 " + subject.Name);
            row.Children.Add(nameBox);

            var rename = TouchStyles.Button("改名", 64, TouchStyles.TargetSize);
            AutomationProperties.SetName(rename, "改名 " + subject.Name);
            rename.Margin = new Avalonia.Thickness(0, 0, 6, 0);
            rename.Click += (_, _) =>
            {
                if (!session.RenameSubject(id, nameBox.Text ?? string.Empty))
                {
                    Refresh();
                }
            };
            row.Children.Add(rename);
            Grid.SetColumn(rename, 1);

            if (!isBuiltin)
            {
                var remove = TouchStyles.Button("删除", 64, TouchStyles.TargetSize);
                AutomationProperties.SetName(remove, "删除自定义科目 " + subject.Name);
                remove.Click += (_, _) =>
                {
                    if (!session.RemoveCustomSubject(id))
                    {
                        Refresh();
                    }
                };
                row.Children.Add(remove);
                Grid.SetColumn(remove, 2);
            }

            subjectManagerHost.Children.Add(row);
        }
    }

    private static TextBlock SubjectManagerIntro() => new()
    {
        Text = "内置科目可改名（清空名字再点改名 = 恢复默认）；可新增 1–12 字的自定义科目，在「启用科目」里勾选后才会显示。删除只影响以后的选择，不会删掉历史作业。",
        FontSize = 14,
        Foreground = new SolidColorBrush(Color.Parse("#A8A8B2")),
        TextWrapping = TextWrapping.Wrap,
    };

    private void ApplyClassName()
    {
        var text = (classNameBox.Text ?? string.Empty).Trim();
        if (string.Equals(text, session.Settings.ClassName, StringComparison.Ordinal))
        {
            return;
        }

        session.UpdateSettings(settings => settings.ClassName = text);
    }

    private void ApplyTemplate(string template)
    {
        session.SetTemplate(template);
        Refresh();
    }

    private void ToggleSubject(string subjectId)
    {
        if (!session.ToggleSubject(subjectId))
        {
            Refresh();
        }
    }

    private void MoveScreen(int delta)
    {
        var count = Math.Max(1, (TopLevel.GetTopLevel(this) as Window)?.Screens?.All.Count ?? 1);
        var next = (session.Settings.TargetScreenIndex + delta) % count;
        if (next < 0)
        {
            next += count;
        }

        session.UpdateSettings(settings => settings.TargetScreenIndex = next);
        Refresh();
    }

    private void ResetDefaults()
    {
        session.UpdateSettings(settings =>
        {
            // 科目改名与自定义科目属于用户数据：恢复默认不清空，避免历史条目的名字丢失。
            var defaults = new BoardSettings();
            var className = settings.ClassName;
            settings.EnabledSubjects = defaults.EnabledSubjects;
            settings.Template = defaults.Template;
            settings.FontScale = defaults.FontScale;
            settings.ShowHeader = defaults.ShowHeader;
            settings.AllowSwipeDate = defaults.AllowSwipeDate;
            settings.RememberLastDate = defaults.RememberLastDate;
            settings.AlwaysOnTop = defaults.AlwaysOnTop;
            settings.ShowExitButton = defaults.ShowExitButton;
            settings.ClassName = className;
        });
        Refresh();
    }

    private static ToggleButton TemplateButton(string text)
    {
        var button = new ToggleButton
        {
            Content = text,
            MinHeight = 48,
            MinWidth = 210,
            Margin = new Avalonia.Thickness(0, 0, 10, 6),
            FontSize = 16,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(button, text);
        return button;
    }

    private static ToggleSwitch Switch(string text) => new()
    {
        Content = text,
        OnContent = "开",
        OffContent = "关",
        MinHeight = 40,
        FontSize = 16,
        Margin = new Avalonia.Thickness(0, 0, 0, 0),
    };

    private Control BuildStylePanel()
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(StyleButton("B", "加粗", (buffer, start, length) => buffer.ApplyBold(start, length)));
        panel.Children.Add(FormatTag("文字色"));
        foreach (var color in TextColors)
        {
            panel.Children.Add(ColorSwatch(color, "文字颜色 " + color, (buffer, start, length) => buffer.ApplyColor(start, length, color)));
        }

        panel.Children.Add(FormatTag("高亮"));
        foreach (var color in HighlightColors)
        {
            panel.Children.Add(ColorSwatch(color, "高亮 " + color, (buffer, start, length) => buffer.ApplyHighlight(start, length, color)));
        }

        panel.Children.Add(StyleButton("清除", "清除格式", (buffer, start, length) => buffer.ClearFormatting(start, length), 96));
        return panel;
    }

    private Button StyleButton(string text, string automationName, Func<RichTextBuffer, int, int, bool> apply, double width = TouchStyles.TargetSize)
    {
        var button = TouchStyles.IconButton(text, automationName, TouchStyles.TargetSize);
        button.Width = width;
        button.MinWidth = width;
        button.Margin = new Avalonia.Thickness(0, 0, 8, 0);
        button.FontSize = 16;
        button.Click += (_, _) => applyFormat?.Invoke(apply);
        return button;
    }

    private Control ColorSwatch(string colorHex, string automationName, Func<RichTextBuffer, int, int, bool> apply)
    {
        var swatch = new Border
        {
            Width = 40,
            Height = 40,
            Margin = new Avalonia.Thickness(0, 0, 6, 6),
            CornerRadius = new Avalonia.CornerRadius(8),
            Background = new SolidColorBrush(Color.Parse(colorHex)),
            BorderBrush = new SolidColorBrush(Color.Parse("#4A4A55")),
            BorderThickness = new Avalonia.Thickness(1),
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        AutomationProperties.SetName(swatch, automationName);
        swatch.PointerPressed += (_, _) => applyFormat?.Invoke(apply);
        return swatch;
    }

    private static TextBlock FormatTag(string text) => new()
    {
        Text = text,
        FontSize = 14,
        Foreground = new SolidColorBrush(Color.Parse("#A8A8B2")),
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Avalonia.Thickness(4, 0, 8, 0),
    };

    private static Control PageTitle(string title, string description)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 26, FontWeight = FontWeight.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 15,
            Foreground = new SolidColorBrush(Color.Parse("#A8A8B2")),
            TextWrapping = TextWrapping.Wrap,
        });
        return panel;
    }

    private static Border Card(string title, params Control[] children)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold });
        foreach (var child in children)
        {
            panel.Children.Add(child);
        }

        return new Border
        {
            Background = new SolidColorBrush(Color.Parse("#24242D")),
            BorderBrush = new SolidColorBrush(Color.Parse("#35353D")),
            BorderThickness = new Avalonia.Thickness(1),
            CornerRadius = new Avalonia.CornerRadius(10),
            Padding = new Avalonia.Thickness(14, 10, 14, 10),
            Child = panel,
        };
    }
}
