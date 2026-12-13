$repoBase = Split-Path -Parent $PSScriptRoot
param([string]$NavY = '190')
$ErrorActionPreference='Continue'
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class Win {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
[Win]::SetProcessDPIAware() | Out-Null
$p = Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue | Select-Object -First 1
if ($null -eq $p) {
  cmd /c start "" (Join-Path $repoBase 'src\ExusiAI.Desktop.Avalonia\bin\Debug\net8.0-windows10.0.19041.0\ExusiAI.Desktop.Avalonia.exe')
  Start-Sleep -Seconds 14
  $p = Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue | Select-Object -First 1
}
if ($null -eq $p) { Write-Output 'NO_PROCESS'; exit }
$h = $p.MainWindowHandle
[Win]::ShowWindow($h, 9) | Out-Null
[Win]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 700
$r = New-Object Win+RECT
[Win]::GetWindowRect($h, [ref]$r) | Out-Null
$w = $r.Right - $r.Left
$scale = $w / 1400.0
$x = [int]($r.Left + 83 * $scale)
$y = [int]($r.Top + [double]$NavY * $scale)
Write-Output ("RECT=" + $r.Left + "," + $r.Top + " " + $w + "x" + ($r.Bottom-$r.Top) + " scale=" + [math]::Round($scale,3))
Write-Output ("CLICK=" + $x + "," + $y)
[Win]::SetCursorPos($x, $y) | Out-Null
Start-Sleep -Milliseconds 250
[Win]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
[Win]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)

