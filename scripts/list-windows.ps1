param([int]$ProcId = 0)
Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public class WinEnum {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
$rows = New-Object System.Collections.ArrayList
$cb = [WinEnum+EnumProc]{
  param($h, $l)
  $pid2 = 0
  [WinEnum]::GetWindowThreadProcessId($h, [ref]$pid2) | Out-Null
  if ($ProcId -ne 0 -and $pid2 -ne $ProcId) { return $true }
  $sb = New-Object System.Text.StringBuilder 512
  [WinEnum]::GetWindowTextW($h, $sb, 512) | Out-Null
  $vis = [WinEnum]::IsWindowVisible($h)
  $r = New-Object WinEnum+RECT
  [WinEnum]::GetWindowRect($h, [ref]$r) | Out-Null
  $w = $r.Right - $r.Left; $ht = $r.Bottom - $r.Top
  if ($vis -and $w -gt 0 -and $ht -gt 0) {
    $null = $rows.Add(("{0}|{1}|{2},{3} {4}x{5}|{6}" -f $h, $pid2, $r.Left, $r.Top, $w, $ht, $sb.ToString()))
  }
  return $true
}
[WinEnum]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
$rows | ForEach-Object { Write-Output $_ }