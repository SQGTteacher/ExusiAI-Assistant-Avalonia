param([string]$Src, [string]$Dst, [string]$Out)
$ErrorActionPreference='SilentlyContinue'
taskkill /F /IM ExusiAI.Desktop.Avalonia.exe 2>&1 | Out-Null
Start-Sleep -Milliseconds 1200
if (Test-Path $Dst) { Remove-Item $Dst -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Dst | Out-Null
Copy-Item (Join-Path $Src '*') $Dst -Recurse -Force
$lines = @()
$lines += ('COPY_FILES=' + (Get-ChildItem $Dst -File -Recurse).Count)
$exe = Join-Path $Dst 'ExusiAI.Desktop.Avalonia.exe'
$lines += ('EXE_EXISTS=' + (Test-Path $exe))
$crash = Join-Path $env:LOCALAPPDATA 'ExusiAI\logs\startup-crash.log'
$crashBefore = 0
if (Test-Path $crash) { $crashBefore = (Get-Item $crash).Length }
$logs = Join-Path $env:LOCALAPPDATA 'ExusiAI\logs'
$before = @(Get-ChildItem $logs -Filter 'exusiai-*.log' | Select-Object -ExpandProperty Name)
$sw=[Diagnostics.Stopwatch]::StartNew()
cmd /c start "" $exe
$q=$null; $cold=$null
for($i=0;$i -lt 1600;$i++){
  Start-Sleep -Milliseconds 25
  $q=Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue | Select-Object -First 1
  if($null -ne $q -and $q.MainWindowHandle -ne 0){ $cold=$sw.ElapsedMilliseconds; break }
  if($null -ne $q -and $q.HasExited){ break }
}
if($null -eq $q){ $lines += 'RESULT=NO_PROCESS'; Set-Content $Out $lines; exit }
$lines += ('WINDOW_MS=' + $cold)
Start-Sleep -Seconds 28
$q.Refresh()
$lines += ('ALIVE=' + (-not $q.HasExited))
$crashAfter = $crashBefore
if (Test-Path $crash) { $crashAfter = (Get-Item $crash).Length }
$lines += ('CRASH_BYTES_DELTA=' + ($crashAfter - $crashBefore))
$after = @(Get-ChildItem $logs -Filter 'exusiai-*.log' | Select-Object -ExpandProperty Name)
$newLogs = @($after | Where-Object { $before -notcontains $_ })
if ($newLogs.Count -gt 0) {
  $logName = $newLogs[0]
  $f = Join-Path $logs $logName
  $text = [IO.File]::ReadAllText($f, [Text.Encoding]::UTF8)
  $lines += ('LOG=' + $logName)
  $lines += ('FILE_NOT_FOUND=' + ([regex]::Matches($text,'FileNotFoundException')).Count)
  $lines += ('PLUGIN_READY=' + ([regex]::Matches($text,'Plugin runtime ready')).Count)
  $lines += ('SESSION_READY=' + ([regex]::Matches($text,'ClassIsland session ready')).Count)
  $lines += ('ERR_COUNT=' + ([regex]::Matches($text,'\[Error\]',[Text.RegularExpressions.RegexOptions]::None)).Count)
  $lines += ('RUNNING_PLUGINS=' + ([regex]::Matches($text,'is Running')).Count)
} else { $lines += 'NO_NEW_LOG' }
Set-Content $Out $lines
Add-Content $Out 'DONE'