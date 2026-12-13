param([string]$Exe, [string]$Out)
$ErrorActionPreference='SilentlyContinue'
$crash = Join-Path $env:LOCALAPPDATA 'ExusiAI\logs\startup-crash.log'
Remove-Item $Out -ErrorAction SilentlyContinue
function Log([string]$m) { Add-Content $Out $m }
function CrashLen { if (Test-Path $crash) { return (Get-Item $crash).Length } else { return 0 } }
function WaitWindow([int]$timeoutMs) {
  $sw=[Diagnostics.Stopwatch]::StartNew()
  for($i=0;$i -lt ($timeoutMs/25);$i++){
    Start-Sleep -Milliseconds 25
    $q=Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue | Select-Object -First 1
    if($null -ne $q -and $q.MainWindowHandle -ne 0){ return @{proc=$q; ms=$sw.ElapsedMilliseconds} }
    if($null -ne $q -and $q.HasExited){ return @{proc=$null; ms=$sw.ElapsedMilliseconds} }
  }
  return @{proc=$null; ms=-1}
}
function WaitExit([int]$procId, [int]$timeoutMs) {
  $sw=[Diagnostics.Stopwatch]::StartNew()
  while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
    Start-Sleep -Milliseconds 100
    $q = Get-Process -Id $procId -ErrorAction SilentlyContinue
    if ($null -eq $q) { return $true }
  }
  return $false
}
taskkill /F /IM ExusiAI.Desktop.Avalonia.exe 2>&1 | Out-Null
Start-Sleep -Milliseconds 1500
$c0 = CrashLen
Log ('CRASH_BEFORE=' + $c0)
cmd /c start "" $Exe
$r = WaitWindow 40000
if ($null -eq $r.proc) { Log 'RUN1=NO_WINDOW'; Log 'DONE'; exit }
$p = $r.proc
Log ('RUN1_PID=' + $p.Id)
Log ('RUN1_WINDOW_MS=' + $r.ms)
Start-Sleep -Seconds 15
$p.Refresh()
Log ('RUN1_ALIVE=' + (-not $p.HasExited))
Log ('RUN1_HANDLES=' + $p.HandleCount)
$pid1 = $p.Id
$p.CloseMainWindow() | Out-Null
$exited1 = WaitExit $pid1 15000
Log ('RUN1_EXITED=' + $exited1)
Log ('CLOSE_CRASH_DELTA=' + ((CrashLen) - $c0))
if (-not $exited1) { taskkill /F /IM ExusiAI.Desktop.Avalonia.exe 2>&1 | Out-Null; Start-Sleep -Milliseconds 1500 }
$c1 = CrashLen
cmd /c start "" $Exe
$r2 = WaitWindow 40000
if ($null -eq $r2.proc) { Log 'RUN2=NO_WINDOW'; Log 'DONE'; exit }
$p2 = $r2.proc
Log ('RUN2_PID=' + $p2.Id)
Log ('RUN2_WINDOW_MS=' + $r2.ms)
Start-Sleep -Seconds 12
$p2.Refresh()
Log ('RUN2_ALIVE=' + (-not $p2.HasExited))
$pid2 = $p2.Id
$p2.CloseMainWindow() | Out-Null
$exited2 = WaitExit $pid2 15000
Log ('RUN2_EXITED=' + $exited2)
Log ('RESTART_CRASH_DELTA=' + ((CrashLen) - $c1))
if (-not $exited2) { taskkill /F /IM ExusiAI.Desktop.Avalonia.exe 2>&1 | Out-Null }
Log 'DONE'