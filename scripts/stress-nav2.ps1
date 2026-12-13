param([string]$Exe, [string]$Out, [int]$Clicks = 100)
$ErrorActionPreference='SilentlyContinue'
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class SW2 {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr e);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
[SW2]::SetProcessDPIAware() | Out-Null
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
Start-Sleep -Seconds 20
$lines=@()
$q.Refresh()
$lines += ('BASELINE_IDLE: WS=' + [math]::Round($q.WorkingSet64/1MB,1) + ' PRIV=' + [math]::Round($q.PrivateMemorySize64/1MB,1) + ' H=' + $q.HandleCount)
$r = New-Object SW2+RECT
[SW2]::GetWindowRect($q.MainWindowHandle, [ref]$r) | Out-Null
$scale = ($r.Right - $r.Left) / 1400.0
$navYs = @(146,190,234,296,424,466)
[SW2]::SetForegroundWindow($q.MainWindowHandle) | Out-Null
Start-Sleep -Milliseconds 500
for($c=0;$c -lt $Clicks;$c++){
  $navY = $navYs[$c % $navYs.Count]
  [SW2]::SetCursorPos([int]($r.Left + 83 * $scale), [int]($r.Top + $navY * $scale)) | Out-Null
  Start-Sleep -Milliseconds 60
  [SW2]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
  [SW2]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 90
  $q.Refresh()
  if($q.HasExited){ $lines += ('CRASH_AT_CLICK=' + $c); Set-Content $Out $lines; exit }
}
Set-Content $Out $lines
foreach($t in @(5,10,20,30,40)){
  Start-Sleep -Seconds ($t - $(if($t -eq 5){0}else{0}))
  $q.Refresh()
  Add-Content $Out ('AFTER_' + $t + 's: WS=' + [math]::Round($q.WorkingSet64/1MB,1) + ' PRIV=' + [math]::Round($q.PrivateMemorySize64/1MB,1) + ' H=' + $q.HandleCount + ' T=' + $q.Threads.Count)
}
Add-Content $Out 'DONE'