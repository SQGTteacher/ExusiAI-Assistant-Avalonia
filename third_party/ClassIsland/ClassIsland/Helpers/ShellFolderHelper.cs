using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace ClassIsland.Helpers;

/// <summary>
/// 在资源管理器里打开文件夹。
/// 直接启动 explorer.exe 在提权进程里会 0xc0000142；ShellExecute 在受限宿主里也可能被拒，
/// 所以优先走 shell32 的 SHOpenFolderAndSelectItems，让系统转发给已经在运行的资源管理器。
/// </summary>
public static class ShellFolderHelper
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr[]? apidl, uint dwFlags);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    public static void OpenDirectory(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(fullPath);

        if (SHParseDisplayName(fullPath, IntPtr.Zero, out var pidl, 0, out _) == 0)
        {
            try
            {
                if (SHOpenFolderAndSelectItems(pidl, 0, null, 0) == 0)
                {
                    return;
                }
            }
            finally
            {
                CoTaskMemFree(pidl);
            }
        }

        // 原生接口不可用时退回 ShellExecute；仍失败就把路径带进异常，至少让用户能手动打开。
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fullPath,
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            throw new IOException($"无法打开目录：{fullPath}", exception);
        }
    }
}
