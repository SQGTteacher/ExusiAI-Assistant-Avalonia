using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace ExusiAI.Plugin.RollCall;

/// <summary>
/// 课堂点名页。名单、状态与抽取历史都保存在插件自己的数据目录；
/// 抽取使用操作系统 CSPRNG，保证本轮不重复且不可预测。
/// </summary>
internal sealed class RollCallPage : UserControl
{
    private RollCallSession session = new(Array.Empty<RosterEntry>());

    private readonly TextBlock currentName = new()
    {
        Text = "导入名单后开始",
        FontSize = 40,
        FontWeight = FontWeight.SemiBold,
        HorizontalAlignment = HorizontalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center
    };

    private readonly TextBlock currentDetail = new() { Foreground = Brushes.Gray, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock progress = new() { FontSize = 14, Foreground = Brushes.Gray };
    private readonly TextBlock status = new() { Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
    private readonly ListBox roster = new() { MinHeight = 240 };
    private readonly Button absentButton = new() { Content = "标记缺席", MinWidth = 96 };
    private readonly Button undoButton = new() { Content = "撤销", MinWidth = 72 };

    public RollCallPage()
    {
        Content = BuildLayout();
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        var snapshot = await RollCallStore.LoadAsync().ConfigureAwait(true);
        if (snapshot is not null)
        {
            session = new RollCallSession(snapshot);
        }

        Refresh();
    }

    private Control BuildLayout()
    {
        var left = new StackPanel { Spacing = 12 };
        left.Children.Add(new TextBlock { Text = "课堂点名", FontSize = 24, FontWeight = FontWeight.SemiBold });
        left.Children.Add(new TextBlock
        {
            Text = "名单只保存在本机；每次抽取使用操作系统 CSPRNG（不可预测），且本轮不重复。",
            Foreground = Brushes.Gray,
            TextWrapping = TextWrapping.Wrap
        });

        var stageBody = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        stageBody.Children.Add(currentName);
        stageBody.Children.Add(currentDetail);
        var stage = new Border
        {
            MinHeight = 220,
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.Parse("#26262D")),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.Parse("#3A3A44")),
            Child = stageBody
        };
        left.Children.Add(stage);

        var draw = new Button { Content = "抽取下一位", MinWidth = 130, HorizontalContentAlignment = HorizontalAlignment.Center };
        AutomationProperties.SetName(draw, "抽取下一位");
        draw.Click += (_, _) => _ = DrawAsync();
        var reset = new Button { Content = "重置本轮", MinWidth = 96 };
        reset.Click += (_, _) => _ = ResetAsync();
        absentButton.Click += (_, _) => _ = MarkAbsentAsync();
        undoButton.Click += (_, _) => _ = UndoAsync();
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8 };
        actions.Children.Add(draw);
        actions.Children.Add(absentButton);
        actions.Children.Add(undoButton);
        actions.Children.Add(reset);
        left.Children.Add(actions);
        left.Children.Add(status);

        var import = new Button { Content = "导入名单（CSV / TXT / XLSX）", HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(import, "导入名单");
        import.Click += async (_, _) => await ImportAsync();
        var paste = new Button { Content = "从剪贴板导入", HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(paste, "从剪贴板导入");
        paste.Click += async (_, _) => await ImportFromClipboardAsync();
        var importRow = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8 };
        importRow.Children.Add(import);
        importRow.Children.Add(paste);
        roster.SelectionChanged += (_, _) => UpdateCurrentDetail();

        var right = new StackPanel { Spacing = 8, Margin = new Thickness(20, 0, 0, 0) };
        right.Children.Add(progress);
        right.Children.Add(importRow);
        right.Children.Add(roster);

        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,2*"), RowDefinitions = new RowDefinitions("*") };
        root.Children.Add(left);
        Grid.SetColumn(right, 1);
        root.Children.Add(right);
        return root;
    }

    private async Task<bool> SaveAsync()
    {
        var saved = await RollCallStore.TrySaveAsync(session.Snapshot()).ConfigureAwait(true);
        if (!saved)
        {
            status.Text = "名单保存失败，仅本次会话有效。";
        }

        return saved;
    }

    private async Task DrawAsync()
    {
        if (session.RemainingCount == 0)
        {
            status.Text = session.Students.Count == 0 ? "请先导入名单。" : "本轮已全部点名，可以重置后开始新一轮。";
            return;
        }

        var chosen = session.DrawNext();
        if (chosen is null)
        {
            return;
        }

        await SaveAsync();
        status.Text = "已抽取 " + chosen.Name;
        Refresh();
    }

    private async Task MarkAbsentAsync()
    {
        if (session.Current is null)
        {
            status.Text = "请先抽取一位同学。";
            return;
        }

        var name = session.Current.Name;
        session.MarkCurrentAbsent();
        await SaveAsync();
        status.Text = "已标记缺席：" + name;
        Refresh();
    }

    private async Task UndoAsync()
    {
        if (session.Events.Count == 0)
        {
            status.Text = "没有可撤销的记录。";
            return;
        }

        var name = session.Events[^1].Name;
        session.Undo();
        await SaveAsync();
        status.Text = "已撤销：" + name;
        Refresh();
    }

    private async Task ResetAsync()
    {
        session.ResetRound();
        await SaveAsync();
        status.Text = "已重置本轮。";
        Refresh();
    }

    private void Refresh()
    {
        roster.ItemsSource = session.Students.Select(Row).ToList();
        var called = session.Students.Count(student => student.Status != RollCallStatus.Pending);
        progress.Text = "进度 " + called + " / " + session.Students.Count;
        absentButton.IsEnabled = session.Current is not null;
        undoButton.IsEnabled = session.Events.Count > 0;
        currentName.Text = session.Current?.Name ?? (session.Students.Count == 0 ? "导入名单后开始" : "准备抽取");
        UpdateCurrentDetail();
    }

    private void UpdateCurrentDetail()
    {
        var current = session.Current;
        if (current is null)
        {
            currentDetail.Text = string.Empty;
            return;
        }

        currentDetail.Text = (string.IsNullOrWhiteSpace(current.ClassName) ? string.Empty : current.ClassName + " · ")
            + (string.IsNullOrWhiteSpace(current.StudentId) ? string.Empty : "学号 " + current.StudentId + " · ")
            + StatusText(current.Status);
    }

    private static string Row(RollCallStudent student) => student.Name
        + (string.IsNullOrWhiteSpace(student.StudentId) ? string.Empty : "（" + student.StudentId + "）")
        + (string.IsNullOrWhiteSpace(student.ClassName) ? string.Empty : " · " + student.ClassName)
        + " · " + StatusText(student.Status);

    private static string StatusText(RollCallStatus status) => status switch
    {
        RollCallStatus.Called => "已点到",
        RollCallStatus.Absent => "缺席",
        _ => "待点名"
    };

    private async Task ImportFromClipboardAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                status.Text = "当前窗口不可用。";
                return;
            }

            var text = await clipboard.TryGetTextAsync();
            if (string.IsNullOrWhiteSpace(text))
            {
                status.Text = "剪贴板没有文本。";
                return;
            }

            await ApplyRosterAsync(RosterImporter.Parse(text));
        }
        catch (Exception exception)
        {
            status.Text = "导入失败：" + exception.Message;
        }
    }

    private async Task ApplyRosterAsync(IReadOnlyList<RosterEntry> entries)
    {
        if (entries.Count == 0)
        {
            status.Text = "未解析出名单，请确认每行第一列是姓名。";
            return;
        }

        session = new RollCallSession(entries);
        var saved = await SaveAsync();
        status.Text = "已导入 " + entries.Count + " 人" + (saved ? "。" : "（名单保存失败，仅本次会话有效）。");
        Refresh();
    }

    private async Task ImportAsync()
    {
        try
        {
            var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (provider is null)
            {
                status.Text = "当前窗口不可用。";
                return;
            }

            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择名单文件",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("名单文件")
                    {
                        Patterns = new[] { "*.csv", "*.txt", "*.xlsx" }
                    },
                    FilePickerFileTypes.All
                }
            });

            var file = files.FirstOrDefault();
            if (file is null)
            {
                return;
            }

            await ApplyRosterAsync(await RosterImporter.ParseFileAsync(file.Path.LocalPath));
        }
        catch (Exception exception)
        {
            status.Text = "导入失败：" + exception.Message;
        }
    }
}
