using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;

namespace ExusiAI.Desktop.Avalonia;

internal static class ShellHelper
{
    public static bool Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + target + "\"") { UseShellExecute = false });
            return true;
        }
        catch (Exception)
        {
        }

        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", "/c start \"\" \"" + target + "\"") { UseShellExecute = false, CreateNoWindow = true });
            return true;
        }
        catch (Exception)
        {
        }

        return false;
    }

    public static async Task OpenWithFallbackAsync(Control owner, string target, TextBlock? status = null)
    {
        if (Open(target))
        {
            if (status is not null)
            {
                status.Text = "已打开：" + target;
                status.IsVisible = true;
            }

            return;
        }

        try
        {
            if (TopLevel.GetTopLevel(owner)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(target);
            }
        }
        catch (Exception)
        {
        }

        if (status is not null)
        {
            status.Text = "无法调用系统打开，路径已复制到剪贴板：" + target;
            status.IsVisible = true;
        }
    }

    /// <summary>复制文本到剪贴板。失败返回 false，由调用方给出可见反馈。</summary>
    public static async Task<bool> TryCopyAsync(Control owner, string text)
    {
        try
        {
            if (TopLevel.GetTopLevel(owner)?.Clipboard is not { } clipboard)
            {
                return false;
            }

            await clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
