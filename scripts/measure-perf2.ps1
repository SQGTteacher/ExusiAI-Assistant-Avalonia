$repoBase = Split-Path -Parent $PSScriptRoot
$ErrorActionPreference='SilentlyContinue'
$exe=(Join-Path $repoBase 'src\ExusiAI.Desktop.Avalonia\bin\Debug\net8.0-windows10.0.19041.0\ExusiAI.Desktop.Avalonia.exe')
$out=(Join-Path $repoBase 'artifacts\perf-round3.txt')
taskkill /F /IM ExusiAI.Desktop.Avalonia.exe 2>&1 | Out-Null
Start-Sleep -Milliseconds 1500
$sw=[Diagnostics.Stopwatch]::StartNew()
cmd /c start "" $exe
$cold=$null
for($i=0;$i -lt 1200;$i++){
  Start-Sleep -Milliseconds 25
  $q=Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue | Select-Object -First 1
  if($null -ne $q -and $q.MainWindowHandle -ne 0){ $cold=$sw.ElapsedMilliseconds; break }
}
Set-Content $out ('COLD_MS=' + $cold)
Start-Sleep -Seconds 25
$q=Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue | Select-Object -First 1
if($null -ne $q){
  $h1=$q.HandleCount; $c1=$q.TotalProcessorTime.TotalMilliseconds
  Start-Sleep -Seconds 12
  $q.Refresh()
  $c2=$q.TotalProcessorTime.TotalMilliseconds
  Add-Content $out ('WS_MB=' + [math]::Round($q.WorkingSet64/1MB,1))
  Add-Content $out ('PRIVATE_MB=' + [math]::Round($q.PrivateMemorySize64/1MB,1))
  Add-Content $out ('HANDLES=' + $q.HandleCount)
  Add-Content $out ('THREADS=' + $q.Threads.Count)
  Add-Content $out ('IDLE_CPU_PCT=' + [math]::Round((($c2-$c1)/12000)*100,2))
  Add-Content $out ('HANDLE_DELTA_12S=' + ($q.HandleCount-$h1))
} else { Add-Content $out 'NO_PROCESS_AT_MEASURE' }
Add-Content $out 'DONE'