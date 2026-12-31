using System.Runtime.InteropServices;
using Avalonia.Controls;
using Microsoft.Extensions.Logging;

namespace ExusiAI.Desktop.Avalonia;

/// <summary>
/// Windows 注销/关机被应用否决时，给系统提供可见的阻止原因。只在确认平台消息回调内登记，
/// 不读盘、不写盘、不等待线程；普通退出时销毁登记。真实系统是否展示该文本仍须交互式注销验证。
/// </summary>
internal sealed class WindowsShutdownBlockReason : IDisposable
{
    internal const string Message = "ExusiAI 正在保护当前教学工具会话。请先正常退出 ExusiAI，再重试注销或关机。";
    private static readonly IntPtr NoWindow = IntPtr.Zero;
    private readonly ILogger? logger;
    private IntPtr windowHandle;

    private WindowsShutdownBlockReason(IntPtr windowHandle, ILogger? logger)
    {
        this.windowHandle = windowHandle;
        this.logger = logger;
    }

    /// <summary>仅为仍存活的宿主顶层窗登记原因；非 Windows、无窗口或系统拒绝登记都安全退化为仅否决查询。</summary>
    internal static WindowsShutdownBlockReason? TryRegister(Window? window, ILogger? logger)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var handle = window?.TryGetPlatformHandle()?.Handle ?? NoWindow;
            if (handle == NoWindow)
            {
                logger?.LogWarning("System shutdown block reason was not registered: the host window has no platform handle.");
                return null;
            }
            if (!ShutdownBlockReasonCreate(handle, Message))
            {
                logger?.LogWarning("System shutdown block reason was refused by Windows: {ErrorCode}.", Marshal.GetLastPInvokeError());
                return null;
            }
            return new WindowsShutdownBlockReason(handle, logger);
        }
        catch (Exception exception)
        {
            // 阻止原因只是否决后的可见说明，登记失败不能反过来让平台查询回调抛到 WndProc。
            logger?.LogWarning(exception, "System shutdown block reason could not be registered; the query is still vetoed safely.");
            return null;
        }
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref windowHandle, NoWindow);
        if (handle == NoWindow || !OperatingSystem.IsWindows()) return;
        try
        {
            if (!ShutdownBlockReasonDestroy(handle))
                logger?.LogDebug("System shutdown block reason was already gone when the host exited: {ErrorCode}.", Marshal.GetLastPInvokeError());
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "System shutdown block reason could not be explicitly destroyed at host exit.");
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, string pwszReason);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr hWnd);
}
