param([string]$Exe, [string]$Out, [int]$Rounds = 3)
$ErrorActionPreference='SilentlyContinue'
$lines=@()
for($k=1;$k -le $Rounds;$k++){
  taskkill /F /IM ExusiAI.Desktop.Avalonia.exe 2>&1 | Out-Null
  Start-Sleep -Milliseconds 1500
  $sw=[Diagnostics.Stopwatch]::StartNew()
  cmd /c start "" $Exe
  $cold=$null
  for($i=0;$i -lt 1200;$i++){
    Start-Sleep -Milliseconds 25
    $q=Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue | Select-Object -First 1
    if($null -ne $q -and $q.MainWindowHandle -ne 0){ $cold=$sw.ElapsedMilliseconds; break }
  }
  Start-Sleep -Seconds 25
  $q=Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue | Select-Object -First 1
  if($null -ne $q){
    $h1=$q.HandleCount; $c1=$q.TotalProcessorTime.TotalMilliseconds
    Start-Sleep -Seconds 12
    $q.Refresh()
    $c2=$q.TotalProcessorTime.TotalMilliseconds
    $lines += ('R' + $k + ' COLD=' + $cold + ' WS=' + [math]::Round($q.WorkingSet64/1MB,1) + ' PRIV=' + [math]::Round($q.PrivateMemorySize64/1MB,1) + ' H=' + $q.HandleCount + ' T=' + $q.Threads.Count + ' CPU=' + [math]::Round((($c2-$c1)/12000)*100,2) + ' HD=' + ($q.HandleCount-$h1))
  } else { $lines += ('R' + $k + ' NO_PROCESS') }
  Set-Content $Out $lines
}
Add-Content $Out 'DONE'