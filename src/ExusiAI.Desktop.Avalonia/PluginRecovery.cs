using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Extension.Runtime;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

internal sealed record PluginFailure(string Id, string Reason, string LogPath, bool Reloaded);

/// <summary>
/// 插件启动失败后的自愈流程：先留存启动日志，再判断是不是关键组件缺失；
/// 不是的话自动重载一次，仍然失败就在启动后弹出可复制的错误窗口。
/// </summary>
internal static class PluginRecovery
{
    public static PluginFailure[] Recover(ExtensionRuntime runtime, string logsDirectory, ILogger logger)
    {
        var failures = new List<PluginFailure>();
        var failed = runtime.Entries.Where(entry => entry.State == PackageState.Failed).ToArray();
        foreach (var entry in failed)
        {
            var id = entry.Package.Manifest.Id;
            var logPath = PersistLog(entry, logsDirectory);
            logger.LogInformation("Plugin {Id} startup log saved to {Path}.", id, logPath);

            if (IsCriticalComponentMissing(entry.FailureMessage))
            {
                logger.LogWarning("Plugin {Id} is missing a critical component; reload skipped.", id);
                failures.Add(new PluginFailure(id, entry.FailureMessage ?? "关键组件缺失", logPath, false));
                continue;
            }

            try
            {
                runtime.SetEnabledAsync(id, false).GetAwaiter().GetResult();
                runtime.SetEnabledAsync(id, true).GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Plugin {Id} reload attempt failed.", id);
            }

            var after = runtime.Entries.FirstOrDefault(candidate =>
                string.Equals(candidate.Package.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));
            if (after is { State: PackageState.Running })
            {
                logger.LogInformation("Plugin {Id} recovered after one reload.", id);
                continue;
            }

            failures.Add(new PluginFailure(id, after?.FailureMessage ?? entry.FailureMessage ?? "未知错误", logPath, true));
        }

        return failures.ToArray();
    }

    public static void ShowWindow(Window? owner, IReadOnlyList<PluginFailure> failures, string logsDirectory)
    {
        if (failures.Count == 0)
        {
            return;
        }

        var report = BuildReport(failures);
        var reportBox = new TextBox
        {
            Text = report,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 240,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI")
        };

        var copyButton = new Button { Content = "复制诊断信息", MinWidth = 120 };
        copyButton.Click += async (_, _) =>
        {
            var clipboard = TopLevel.GetTopLevel(copyButton)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(report);
                copyButton.Content = "已复制";
            }
        };

        var openButton = new Button { Content = "打开日志目录", MinWidth = 120 };
        openButton.Click += (_, _) =>
        {
            try
            {
                global::ClassIsland.Helpers.ShellFolderHelper.OpenDirectory(logsDirectory);
            }
            catch (Exception)
            {
            }
        };

        var closeButton = new Button { Content = "关闭", MinWidth = 96, IsDefault = true };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = "插件启动失败", FontSize = 22, FontWeight = FontWeight.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = "以下插件没能启动。诊断信息可以复制，插件日志已保存到日志目录。",
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(reportBox);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(copyButton);
        buttons.Children.Add(openButton);
        buttons.Children.Add(closeButton);
        panel.Children.Add(buttons);

        var window = new Window
        {
            Title = "插件启动失败",
            Width = 640,
            Height = 480,
            MinWidth = 480,
            MinHeight = 360,
            Background = new SolidColorBrush(Color.Parse("#1B1B23")),
            RequestedThemeVariant = ThemeVariant.Dark,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Content = panel
        };
        closeButton.Click += (_, _) => window.Close();
        if (owner is not null)
        {
            window.Show(owner);
        }
        else
        {
            window.Show();
        }
    }

    private static bool IsCriticalComponentMissing(string? failureMessage) =>
        failureMessage is not null &&
        (failureMessage.Contains("Could not load file or assembly", StringComparison.OrdinalIgnoreCase) ||
         failureMessage.Contains("Could not load type", StringComparison.OrdinalIgnoreCase) ||
         failureMessage.Contains("TypeLoadException", StringComparison.OrdinalIgnoreCase) ||
         failureMessage.Contains("BadImageFormat", StringComparison.OrdinalIgnoreCase));

    private static string PersistLog(ExtensionRuntimeEntry entry, string logsDirectory)
    {
        var id = entry.Package.Manifest.Id;
        var safeId = string.Concat(id.Select(character => char.IsLetterOrDigit(character) || character is '.' or '-' or '_' ? character : '_'));
        var path = Path.Combine(logsDirectory, $"plugin-{safeId}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        var content = new StringBuilder();
        content.AppendLine($"id: {id}");
        content.AppendLine($"state: {entry.State}");
        content.AppendLine($"failureCode: {entry.FailureCode}");
        content.AppendLine($"failureMessage: {entry.FailureMessage}");
        content.AppendLine($"packagePath: {entry.Package.RootPath}");
        content.AppendLine($"time: {DateTimeOffset.Now:O}");
        try
        {
            Directory.CreateDirectory(logsDirectory);
            File.WriteAllText(path, content.ToString());
        }
        catch (Exception)
        {
            return logsDirectory;
        }

        return path;
    }

    private static string BuildReport(IReadOnlyList<PluginFailure> failures)
    {
        var builder = new StringBuilder();
        foreach (var failure in failures)
        {
            builder.AppendLine($"# {failure.Id}");
            builder.AppendLine($"原因：{failure.Reason}");
            builder.AppendLine($"已重载：{(failure.Reloaded ? "是" : "否（关键组件缺失）")}");
            builder.AppendLine($"日志：{failure.LogPath}");
            builder.AppendLine();
        }

        return builder.ToString().TrimEnd();
    }
}
