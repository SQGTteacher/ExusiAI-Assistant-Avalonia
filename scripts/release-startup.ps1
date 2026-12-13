# Measure real Release startup, FDD and SCD separately, interleaved.

param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [string]$Label = 'release',
    [int]$Rounds = 10,
    [int]$WarmupRounds = 2
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'test-lib.ps1')

$repoRoot = Get-RepoRoot
$stamp = Get-RunStamp
$dataRoot = Join-Path $repoRoot ('artifacts\testdata\startup-' + $Label + '-' + $stamp)
Initialize-IsolatedRoot -DataRoot $dataRoot

$exePath = (Resolve-Path $Exe).Path
$rows = New-Object System.Collections.Generic.List[object]

Write-Host ('MEASURE label=' + $Label + ' exe=' + $exePath + ' rounds=' + $Rounds + ' warmup=' + $WarmupRounds)

$totalRounds = $Rounds + $WarmupRounds
for ($i = 1; $i -le $totalRounds; $i++) {
    $isWarmup = $i -le $WarmupRounds
    $guard = $null
    $descriptor = $null
    try {
        $guard = Enter-NamedGuard -Name 'GuiTest' -TimeoutMs 180000
        $descriptor = Start-IsolatedHost -Exe $exePath -DataRoot $dataRoot
        $window = Wait-MainWindow -Descriptor $descriptor -TitleContains 'ExusiAI' -TimeoutMs 90000
        $windowMs = $window.ElapsedMs
        $handle = $window.Handle

        # Give the startup trace a moment to log session-ready, then close gracefully.
        Start-Sleep -Seconds 3
        $logText = Read-HostLogText -DataRoot $dataRoot
        $trace = [regex]::Matches($logText, '\[startup\] (.*)')
        $last = if ($trace.Count -gt 0) { $trace[$trace.Count - 1].Groups[1].Value } else { '' }

        $metric = $null
        try { $metric = Get-Metrics -ProcessId $descriptor.Pid } catch { }

        if ($null -ne $metric) {
            $proc = Get-Process -Id $descriptor.Pid -ErrorAction SilentlyContinue
            if ($null -ne $proc) { $null = $proc.CloseMainWindow() }
        }
        $exited = Wait-ProcessExit -Descriptor $descriptor -TimeoutMs 60000

        $totalMatch = [regex]::Match($last, 'total=(\d+)ms')
        $totalMs = if ($totalMatch.Success) { [int]$totalMatch.Groups[1].Value } else { -1 }
        $frameMatch = [regex]::Match($last, 'framework-ready=(\d+)ms')
        $frameMs = if ($frameMatch.Success) { [int]$frameMatch.Groups[1].Value } else { -1 }
        $pluginsMatch = [regex]::Match($last, 'plugins-ready=(\d+)ms')
        $pluginsMs = if ($pluginsMatch.Success) { [int]$pluginsMatch.Groups[1].Value } else { -1 }
        $sessionMatch = [regex]::Match($last, 'session-ready=(\d+)ms')
        $sessionMs = if ($sessionMatch.Success) { [int]$sessionMatch.Groups[1].Value } else { -1 }
        $openedMatch = [regex]::Match($last, 'window-opened=(\d+)ms')
        $openedMs = if ($openedMatch.Success) { [int]$openedMatch.Groups[1].Value } else { -1 }

        $row = [pscustomobject]@{
            Round        = $i
            Warmup       = $isWarmup
            WindowMs     = $windowMs
            WindowShown  = $openedMs
            FrameworkMs  = $frameMs
            PluginsMs    = $pluginsMs
            SessionMs    = $sessionMs
            TotalMs      = $totalMs
            Exited       = $exited
            Handle       = [int64]$handle
        }
        $rows.Add($row)
        Write-Host ('ROUND=' + $i + ' warmup=' + $isWarmup + ' window=' + $windowMs + ' shown=' + $openedMs + ' fw=' + $frameMs + ' plugins=' + $pluginsMs + ' session=' + $sessionMs + ' total=' + $totalMs + ' exited=' + $exited)
    } catch {
        Write-Host ('ROUND=' + $i + ' ERROR=' + $_.Exception.Message)
    } finally {
        if ($null -ne $descriptor) { $null = Stop-IsolatedHost -Descriptor $descriptor -GraceMs 20000 }
        if ($null -ne $guard) { Exit-NamedGuard -Mutex $guard }
    }
}

$measured = @($rows | Where-Object { -not $_.Warmup })
function Get-Stats($values) {
    $arr = @($values | Where-Object { $_ -gt 0 } | Sort-Object)
    if ($arr.Count -eq 0) { return "n=0" }
    $median = if ($arr.Count % 2 -eq 1) { $arr[[int](($arr.Count - 1) / 2)] } else { [int](($arr[$arr.Count / 2 - 1] + $arr[$arr.Count / 2]) / 2) }
    $p90Index = [Math]::Min($arr.Count - 1, [int][Math]::Ceiling($arr.Count * 0.9) - 1)
    return ('n=' + $arr.Count + ' min=' + $arr[0] + ' median=' + $median + ' p90=' + $arr[$p90Index] + ' max=' + $arr[$arr.Count - 1])
}

Write-Host ('STATS ' + $Label + ' window_ms      ' + (Get-Stats ($measured | ForEach-Object { $_.WindowMs })))
Write-Host ('STATS ' + $Label + ' window_shown   ' + (Get-Stats ($measured | ForEach-Object { $_.WindowShown })))
Write-Host ('STATS ' + $Label + ' framework_ms   ' + (Get-Stats ($measured | ForEach-Object { $_.FrameworkMs })))
Write-Host ('STATS ' + $Label + ' plugins_ms     ' + (Get-Stats ($measured | ForEach-Object { $_.PluginsMs })))
Write-Host ('STATS ' + $Label + ' session_ms     ' + (Get-Stats ($measured | ForEach-Object { $_.SessionMs })))
Write-Host ('STATS ' + $Label + ' total_ms       ' + (Get-Stats ($measured | ForEach-Object { $_.TotalMs })))
Write-Host ('RAW ' + $Label + ' ' + (($measured | ForEach-Object { $_.WindowMs }) -join ','))

$csv = Join-Path $repoRoot ('artifacts\startup-' + $Label + '-' + $stamp + '.csv')
$measured | Select-Object Round, WindowMs, WindowShown, FrameworkMs, PluginsMs, SessionMs, TotalMs, Exited |
    Export-Csv -Path $csv -NoTypeInformation -Encoding UTF8
Write-Host ('CSV=' + $csv)
Write-Host ('DATA_ROOT=' + $dataRoot)
