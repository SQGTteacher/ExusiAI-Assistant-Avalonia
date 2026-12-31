using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// 应用内浮层通知。不走系统通知中心，也不抢键盘焦点。
/// 多条通知在右下角向上堆叠，避免以前"每条都盖在同一像素位置"的问题。
/// </summary>
internal static class Notifier
{
    private const double CardWidth = 360;
    private const int ScreenGap = 20;
    private const int StackGap = 8;
    private const double MinCardHeight = 96;
    private const double MaxCardHeight = 320;

    private static readonly List<Window> active = new();

    /// <summary>在 UI 线程显示一条通知，返回是否成功创建了通知窗口。</summary>
    public static async Task<bool> Notify(string title, string message)
    {
        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                return Show(title, message);
            }

            return await Dispatcher.UIThread.InvokeAsync(() => Show(title, message));
        }
        catch (Exception exception)
        {
            App.Logger?.LogError(exception, "Failed to queue an in-app notification.");
            return false;
        }
    }

    private static bool Show(string title, string message)
    {
        try
        {
            var panel = new StackPanel { Margin = new Thickness(16), Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = title }.WithClass("cardTitle"));
            panel.Children.Add(new TextBlock
            {
                Text = message,
                MaxLines = 4,
                TextTrimming = TextTrimming.CharacterEllipsis,
            }.WithClass("secondary"));

            var card = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = panel,
            }.Themed(Border.BackgroundProperty, "ExusiSurfaceBrush")
             .Themed(Border.BorderBrushProperty, "ExusiDividerBrush");

            // 窗口高度按内容量算：旧实现写死 104，长消息会被直接裁掉一半。
            card.Measure(new Size(CardWidth, double.PositiveInfinity));
            var height = Math.Clamp(card.DesiredSize.Height, MinCardHeight, MaxCardHeight);

            var window = new Window
            {
                Width = CardWidth,
                Height = height,
                SystemDecorations = SystemDecorations.None,
                CanResize = false,
                ShowInTaskbar = false,
                Topmost = true,
                // 通知窗抢走键盘焦点会打断老师正在输入的内容。
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Background = Brushes.Transparent,
                Content = card,
            };

            active.Add(window);
            window.Closed += (_, _) =>
            {
                active.Remove(window);
                Reposition();
            };

            // 位置必须在 Show 之前算好，否则窗口会先在默认位置出现再"跳"到右下角。
            Reposition(window);

            window.Show();
            DispatcherTimer.RunOnce(() =>
            {
                try
                {
                    window.Close();
                }
                catch (Exception exception)
                {
                    App.Logger?.LogWarning(exception, "Failed to close a notification window.");
                }
            }, TimeSpan.FromSeconds(6));
            return true;
        }
        catch (Exception exception)
        {
            // 通知失败绝不能影响主流程，记录后静默放弃。
            App.Logger?.LogError(exception, "Failed to show an in-app notification.");
            return false;
        }
    }

    private static void Reposition(Window? pending = null)
    {
        var anchor = pending ?? (active.Count > 0 ? active[^1] : null);
        if (anchor is null)
        {
            return;
        }

        try
        {
            var screen = anchor.Screens.Primary;
            if (screen is null)
            {
                return;
            }

            var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
            var area = screen.WorkingArea;
            var width = (int)Math.Round(CardWidth * scaling);
            var bottom = area.Bottom - ScreenGap;

            for (var index = active.Count - 1; index >= 0; index--)
            {
                var window = active[index];
                var height = (int)Math.Round((double.IsNaN(window.Height) ? MinCardHeight : window.Height) * scaling);
                window.Position = new PixelPoint(area.Right - width - ScreenGap, bottom - height);
                bottom -= height + StackGap;
            }
        }
        catch (Exception exception)
        {
            App.Logger?.LogWarning(exception, "Failed to position a notification window.");
        }
    }
}
