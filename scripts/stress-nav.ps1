$repoBase = Split-Path -Parent $PSScriptRoot
param([int]$Clicks = 100, [string]$Exe = (Join-Path $repoBase 'src\ExusiAI.Desktop.Avalonia\bin\Debug\net8.0-windows10.0.19041.0\ExusiAI.Desktop.Avalonia.exe'), [string]$Out = (Join-Path $repoBase 'artifacts\stress-nav.txt'))
$ErrorActionPreference='SilentlyContinue'
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class SW {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr e);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
[SW]::SetProcessDPIAware() | Out-Null
taskkill /F /IM ExusiAI.Desktop.Avalonia.exe 2>&1 | Out-Null
Start-Sleep -Milliseconds 1500
cmd /c start "" $Exe
$q=$null
for($i=0;$i -lt 1200;$i++){
  Start-Sleep -Milliseconds 25
  $q=Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue | Select-Object -First 1
  if($null -ne $q -and $q.MainWindowHandle -ne 0){ break }
}
if($null -eq $q){ Set-Content $Out 'FAIL_NO_START'; exit }
Start-Sleep -Seconds 6
$h=[SW]::GetWindowRect
$r = New-Object SW+RECT
[SW]::GetWindowRect($q.MainWindowHandle, [ref]$r) | Out-Null
$scale = ($r.Right - $r.Left) / 1400.0
$navYs = @(146,190,234,296,424,466)
$lines=@()
$h0=$q.HandleCount
$m0=[math]::Round($q.PrivateMemorySize64/1MB,1)
[SW]::SetForegroundWindow($q.MainWindowHandle) | Out-Null
Start-Sleep -Milliseconds 500
for($c=0;$c -lt $Clicks;$c++){
  $navY = $navYs[$c % $navYs.Count]
  $x = [int]($r.Left + 83 * $scale)
  $y = [int]($r.Top + $navY * $scale)
  [SW]::SetCursorPos($x, $y) | Out-Null
  Start-Sleep -Milliseconds 60
  [SW]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
  [SW]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 90
  $q.Refresh()
  if($q.HasExited){ $lines += ('CRASH_AT_CLICK=' + $c); Set-Content $Out $lines; exit }
}
Start-Sleep -Seconds 8
$q.Refresh()
$lines += ('CLICKS=' + $Clicks)
$lines += ('ALIVE=' + (-not $q.HasExited))
$lines += ('H_BEFORE=' + $h0 + ' H_AFTER=' + $q.HandleCount + ' H_DELTA=' + ($q.HandleCount-$h0))
$lines += ('PRIV_BEFORE_MB=' + $m0 + ' PRIV_AFTER_MB=' + [math]::Round($q.PrivateMemorySize64/1MB,1))
$lines += ('WS_AFTER_MB=' + [math]::Round($q.WorkingSet64/1MB,1))
$lines += ('THREADS=' + $q.Threads.Count)
Set-Content $Out $lines
Add-Content $Out 'DONE'