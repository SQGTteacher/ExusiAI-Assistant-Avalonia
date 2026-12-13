<#
Long-run soak test (phase 3). Records a time series so "is memory still growing in the
latter half?" can be answered from data instead of eyeballing the end state.

Usage:
  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\longrun-soak.ps1 -Hours 8
  powershell ... -Hours 0.25 -SampleSeconds 15    # quick smoke of the harness itself

Outputs artifacts/longrun-<stamp>.csv plus a SUMMARY block on stdout.
Ctrl+C is safe: partial samples are flushed per row.
#>
param(
    [double]$Hours = 8,
    [int]$SampleSeconds = 60
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'test-lib.ps1')

$repoRoot = Get-RepoRoot
$stamp = Get-RunStamp
$exe = Join-Path $repoRoot 'src\ExusiAI.Desktop.Avalonia\bin\Debug\net8.0-windows10.0.19041.0\ExusiAI.Desktop.Avalonia.exe'
$dataRoot = Join-Path $repoRoot ('artifacts\testdata\longrun-' + $stamp)
$csv = Join-Path $repoRoot ('artifacts\longrun-' + $stamp + '.csv')

if (-not (Test-Path $exe)) { Write-Host 'EXE_MISSING'; exit 1 }

Initialize-IsolatedRoot -DataRoot $dataRoot
$crashPath = Get-CrashLogPath -DataRoot $dataRoot
$crashStart = Get-FileBytesSafe -Path $crashPath
$deadline = (Get-Date).AddHours($Hours)

$guard = $null
$descriptor = $null
$rows = New-Object System.Collections.Generic.List[object]
$lastCpuSeconds = 0.0
$lastStamp = Get-Date
$interrupted = $false

$header = 'Sample,ElapsedMinutes,PrivateMB,WorkingSetMB,ManagedHeapMB,Handles,Threads,Gdi,User,CpuSecondsDelta,CpuPercent,Alive,CrashBytes'
Set-Content -Path $csv -Value $header -Encoding UTF8

try {
    $guard = Enter-NamedGuard -Name 'GuiTest' -TimeoutMs 180000
    $descriptor = Start-IsolatedHost -Exe $exe -DataRoot $dataRoot
    $window = Wait-MainWindow -Descriptor $descriptor -TimeoutMs 90000
    if ($null -eq $window) { Write-Host 'NO_WINDOW'; exit 1 }

    $startedAt = Get-Date
    $index = 0
    Write-Host ('SOAK_START=' + $startedAt.ToString('s') + ' TARGET_HOURS=' + $Hours + ' SAMPLE_SECONDS=' + $SampleSeconds)

    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds $SampleSeconds
        $index++

        $alive = $false
        $metrics = $null
        try {
            $proc = Get-Process -Id $descriptor.ProcessId -ErrorAction Stop
            $alive = -not $proc.HasExited
            if ($alive) {
                $metrics = Get-Metrics -ProcessId $descriptor.ProcessId
                $cpuNow = $proc.TotalProcessorTime.TotalSeconds
            }
        } catch {
            $alive = $false
        }

        if (-not $alive) {
            Write-Host ('PROCESS_DIED_AT_SAMPLE=' + $index)
            break
        }

        $now = Get-Date
        $span = ($now - $lastStamp).TotalSeconds
        $cpuDelta = [math]::Round($cpuNow - $lastCpuSeconds, 2)
        $cpuPercent = if ($span -gt 0) { [math]::Round(100.0 * $cpuDelta / $span / [Environment]::ProcessorCount, 1) } else { 0 }
        $lastCpuSeconds = $cpuNow
        $lastStamp = $now

        $crashNow = Get-FileBytesSafe -Path $crashPath
        $elapsed = [math]::Round(($now - $startedAt).TotalMinutes, 1)
        $row = [pscustomobject]@{
            Sample          = $index
            ElapsedMinutes  = $elapsed
            PrivateMB       = $metrics.Private
            WorkingSetMB    = $metrics.WorkingSet
            ManagedHeapMB   = $metrics.ManagedHeap
            Handles         = $metrics.Handles
            Threads         = $metrics.Threads
            Gdi             = $metrics.Gdi
            User            = $metrics.User
            CpuSecondsDelta = $cpuDelta
            CpuPercent      = $cpuPercent
            Alive           = $alive
            CrashBytes      = $crashNow
        }
        $rows.Add($row)
        (@($row.Sample, $row.ElapsedMinutes, $row.PrivateMB, $row.WorkingSetMB, $row.ManagedHeapMB,
            $row.Handles, $row.Threads, $row.Gdi, $row.User, $row.CpuSecondsDelta, $row.CpuPercent,
            $row.Alive, $row.CrashBytes) -join ',') | Add-Content -Path $csv -Encoding UTF8
        Write-Host ('SAMPLE=' + $index + ' min=' + $elapsed + ' PRIV=' + $row.PrivateMB + ' WS=' + $row.WorkingSetMB + ' H=' + $row.Handles + ' T=' + $row.Threads + ' CPU%=' + $cpuPercent)
    }
} catch {
    $interrupted = $true
    Write-Host ('SOAK_EXCEPTION=' + $_.Exception.Message)
} finally {
    if ($null -ne $descriptor) {
        $proc = Get-Process -Id $descriptor.ProcessId -ErrorAction SilentlyContinue
        if ($null -ne $proc) { $null = $proc.CloseMainWindow(); Start-Sleep -Seconds 3 }
        $null = Stop-IsolatedHost -Descriptor $descriptor -GraceMs 20000
    }
    if ($null -ne $guard) { Exit-NamedGuard -Mutex $guard }
}

# Summarise: a leak shows up as monotonic growth in the second half. Report both halves
# so warmup (JIT, cache fill) is not mistaken for a leak.
if ($rows.Count -ge 4) {
    $half = [int]($rows.Count / 2)
    $firstHalf = $rows[0..($half - 1)]
    $secondHalf = $rows[$half..($rows.Count - 1)]
    $avg = { param($list, $prop) [math]::Round((($list | Measure-Object $prop -Average).Average), 1) }
    $firstPriv = & $avg $firstHalf 'PrivateMB'
    $lastPriv = & $avg $secondHalf 'PrivateMB'
    $firstHandles = & $avg $firstHalf 'Handles'
    $lastHandles = & $avg $secondHalf 'Handles'
    $maxCpu = ($rows | Measure-Object CpuPercent -Maximum).Maximum
    $avgCpu = & $avg $rows 'CpuPercent'
    $crashEnd = Get-FileBytesSafe -Path $crashPath
    Write-Host 'SUMMARY'
    Write-Host ('  samples=' + $rows.Count + ' csv=' + $csv)
    Write-Host ('  first_half_priv=' + $firstPriv + ' second_half_priv=' + $lastPriv + ' delta=' + [math]::Round($lastPriv - $firstPriv, 1))
    Write-Host ('  first_half_handles=' + $firstHandles + ' second_half_handles=' + $lastHandles + ' delta=' + [math]::Round($lastHandles - $firstHandles, 1))
    Write-Host ('  cpu_avg=' + $avgCpu + ' cpu_max=' + $maxCpu)
    Write-Host ('  crash_bytes_start=' + $crashStart + ' crash_bytes_end=' + $crashEnd + ' delta=' + ($crashEnd - $crashStart))
} else {
    Write-Host ('SUMMARY INSUFFICIENT_SAMPLES=' + $rows.Count + ' csv=' + $csv)
}

if ($deadline -gt (Get-Date) -and -not $interrupted) { Write-Host 'SOAK_TARGET_NOT_REACHED' }
Write-Host ('CSV=' + $csv)
exit 0
