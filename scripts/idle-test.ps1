param([string]$Exe, [string]$Out, [int]$Wait = 60)
$ErrorActionPreference='SilentlyContinue'
$crash = Join-Path $env:LOCALAPPDATA 'ExusiAI\logs\startup-crash.log'
$crashBefore = 0
if (Test-Path $crash) { $crashBefore = (Get-Item $crash).Length }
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
$lines=@()
for($t=0;$t -lt $Wait;$t+=15){
  Start-Sleep -Seconds 15
  $q.Refresh()
  $lines += ('T' + ($t+15) + 's ALIVE=' + (-not $q.HasExited) + ' PRIV=' + $(if($q.HasExited){0}else{[math]::Round($q.PrivateMemorySize64/1MB,1)}))
  Set-Content $Out $lines
}
$crashAfter = $crashBefore
if (Test-Path $crash) { $crashAfter = (Get-Item $crash).Length }
$lines += ('CRASH_BYTES_DELTA=' + ($crashAfter - $crashBefore))
Set-Content $Out $lines
Add-Content $Out 'DONE'