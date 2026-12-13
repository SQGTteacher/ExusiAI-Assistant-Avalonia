param([string]$Exe, [string]$Out, [int]$WaitSec = 30)
$ErrorActionPreference='SilentlyContinue'
$crash = Join-Path $env:LOCALAPPDATA 'ExusiAI\logs\startup-crash.log'
$crashBefore = 0
if (Test-Path $crash) { $crashBefore = (Get-Item $crash).Length }
$logs = Join-Path $env:LOCALAPPDATA 'ExusiAI\logs'
$before = @(Get-ChildItem $logs -Filter 'exusiai-*.log' | Select-Object -ExpandProperty Name)
taskkill /F /IM ExusiAI.Desktop.Avalonia.exe 2>&1 | Out-Null
Start-Sleep -Milliseconds 1200
$sw=[Diagnostics.Stopwatch]::StartNew()
cmd /c start "" $Exe
$q=$null
$cold=$null
for($i=0;$i -lt 1600;$i++){
  Start-Sleep -Milliseconds 25
  $q=Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue | Select-Object -First 1
  if($null -ne $q -and $q.MainWindowHandle -ne 0){ $cold=$sw.ElapsedMilliseconds; break }
  if($null -ne $q -and $q.HasExited){ break }
}
$lines=@()
if($null -eq $q){ $lines += 'RESULT=NO_PROCESS'; Set-Content $Out $lines; exit }
$lines += ('PID=' + $q.Id)
$lines += ('WINDOW_MS=' + $cold)
Start-Sleep -Seconds $WaitSec
$q.Refresh()
$alive = -not $q.HasExited
$lines += ('ALIVE=' + $alive)
$crashAfter = $crashBefore
if (Test-Path $crash) { $crashAfter = (Get-Item $crash).Length }
$lines += ('CRASH_BYTES_DELTA=' + ($crashAfter - $crashBefore))
$after = @(Get-ChildItem $logs -Filter 'exusiai-*.log' | Select-Object -ExpandProperty Name)
$newLogs = $after | Where-Object { $before -notcontains $_ }
if ($newLogs.Count -gt 0) {
  $f = Join-Path $logs $newLogs[0]
  $lines += ('LOG=' + $newLogs[0])
  $text = [IO.File]::ReadAllText($f, [Text.Encoding]::UTF8)
  $lines += ('FILE_NOT_FOUND=' + ([regex]::Matches($text,'FileNotFoundException')).Count)
  $lines += ('FATAL_ERRORS=' + ([regex]::Matches($text,'\[Error\]')).Count)
  foreach($pat in @('Plugin runtime ready','ClassIsland session ready','Shell started','Plugin exusiai')){
    $m = [regex]::Matches($text, [regex]::Escape($pat)).Count
    $lines += ('COUNT[' + $pat + ']=' + $m)
  }
  $errs = [regex]::Matches($text, '\[Error\][^\r\n]{0,160}')
  foreach($e in $errs){ $lines += ('ERR: ' + $e.Value) }
}
Set-Content $Out $lines
Add-Content $Out 'DONE'