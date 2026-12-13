$repoBase = Split-Path -Parent $PSScriptRoot
param(
    [ValidateSet('close', 'minimize')][string]$Mode = 'close',
    [int]$Cycles = 100,
    [string]$Label = ''
)
# Main-window lifecycle stress.
#   close    : full process lifecycle (launch -> window -> close -> exit) repeated N times.
#              This is what really exercises window teardown, shutdown protocol and the
#              "process exits cleanly" contract.
#   minimize : one process, minimize/restore N times, checking handle/user-object growth.
$ErrorActionPreference = 'Stop'
$root = $repoBase
. (Join-Path $root 'scripts\test-lib.ps1')

$stamp = Get-RunStamp
if (-not $Label) { $Label = $Mode }
$dataRoot = Join-Path $root ('artifacts\testdata\window-' + $Label + '-' + $stamp)
New-Item -ItemType Directory -Force -Path $dataRoot | Out-Null

$exe = Join-Path $root 'src\ExusiAI.Desktop.Avalonia\bin\Debug\net8.0-windows10.0.19041.0\ExusiAI.Desktop.Avalonia.exe'
$realPackages = Join-Path (Join-Path $env:LOCALAPPDATA 'ExusiAI') 'packages'
$linkPackages = Join-Path $dataRoot 'packages'
if ((Test-Path $realPackages) -and -not (Test-Path $linkPackages)) {
    Initialize-IsolatedRoot -DataRoot $dataRoot -SkipClassIslandData
}

$guard = Enter-NamedGuard -Name 'GuiTest' -TimeoutMs 60000
if ($null -eq $guard) { Write-Output 'GUARD_TIMEOUT'; exit 2 }

$descriptor = $null
try {
    if ($Mode -eq 'minimize') {
        $descriptor = Start-IsolatedHost -Exe $exe -DataRoot $dataRoot
        $window = Wait-MainWindow -Descriptor $descriptor -TimeoutMs 60000
        if ($window.Handle -eq [IntPtr]::Zero) {
            $null = Add-TestResult -Id 'W0' -Name 'main window appeared' -Passed $false -Measured 'no window'
        } else {
            $handle = $window.Handle
            Start-Sleep -Seconds 5
            $baseline = Get-Metrics -ProcessId $descriptor.Pid
            Write-Output ('BASELINE ' + (Format-Metrics -Metrics $baseline) + ' GDI=' + $baseline.Gdi + ' USER=' + $baseline.User)
            $failed = 0
            for ($i = 1; $i -le $Cycles; $i++) {
                $null = [ExusiWindowProbe]::ShowWindow($handle, 6)   # SW_MINIMIZE
                Start-Sleep -Milliseconds 120
                $null = [ExusiWindowProbe]::ShowWindow($handle, 9)   # SW_RESTORE
                Start-Sleep -Milliseconds 120
                if ($i % 20 -eq 0) {
                    $m = Get-Metrics -ProcessId $descriptor.Pid
                    Write-Output ('CYCLE=' + $i + ' ' + (Format-Metrics -Metrics $m) + ' GDI=' + $m.Gdi + ' USER=' + $m.User)
                    if ($null -eq $m) { $failed++; break }
                }
            }
            $final = Get-Metrics -ProcessId $descriptor.Pid
            Write-Output ('FINAL ' + (Format-Metrics -Metrics $final) + ' GDI=' + $final.Gdi + ' USER=' + $final.User)
            $alive = $null -ne $final
            $null = Add-TestResult -Id 'W1' -Name ('minimize/restore ' + $Cycles + ' times stays alive') -Passed ($alive -and $failed -eq 0) -Measured ('alive=' + $alive)
            # Handles must not grow linearly with cycles: allow +200 over baseline for
            # lazily created render/HWND resources, but not per-cycle growth.
            $handleGrowth = 0
            if ($null -ne $baseline -and $null -ne $final) { $handleGrowth = $final.Handles - $baseline.Handles }
            $null = Add-TestResult -Id 'W2' -Name 'handles bounded after minimize stress' -Passed ($handleGrowth -lt 200) -Measured ('growth=' + $handleGrowth)
            $gdiGrowth = 0
            if ($null -ne $baseline -and $null -ne $final) { $gdiGrowth = [int]$final.Gdi - [int]$baseline.Gdi }
            $null = Add-TestResult -Id 'W3' -Name 'GDI objects bounded' -Passed ($gdiGrowth -lt 100) -Measured ('growth=' + $gdiGrowth)
            $stopped = Stop-IsolatedHost -Descriptor $descriptor -GraceMs 20000
            $null = Add-TestResult -Id 'W4' -Name 'exits after stress' -Passed $stopped -Measured ('forced=' + (-not $stopped))
            $descriptor = $null
        }
    } else {
        $windowTimes = New-Object System.Collections.ArrayList
        $failed = 0
        $slowest = 0
        $firstMetrics = $null
        $lastMetrics = $null
        for ($i = 1; $i -le $Cycles; $i++) {
            $crashPath = Join-Path $dataRoot 'logs\startup-crash.log'
            $crashBefore = Get-FileBytesSafe -Path $crashPath
            $d = Start-IsolatedHost -Exe $exe -DataRoot $dataRoot
            $w = Wait-MainWindow -Descriptor $d -TimeoutMs 60000
            if ($w.Handle -eq [IntPtr]::Zero) {
                $failed++
                Write-Output ('CYCLE=' + $i + ' NO_WINDOW')
            } else {
                [void]$windowTimes.Add($w.ElapsedMs)
                if ($w.ElapsedMs -gt $slowest) { $slowest = $w.ElapsedMs }
                if ($i -eq 1) { $firstMetrics = Get-Metrics -ProcessId $d.Pid }
                if ($i -eq $Cycles) { $lastMetrics = Get-Metrics -ProcessId $d.Pid }
            }
            $closed = Stop-IsolatedHost -Descriptor $d -GraceMs 25000
            if (-not $closed) { $failed++; Write-Output ('CYCLE=' + $i + ' FORCED_KILL') }
            $crashAfter = Get-FileBytesSafe -Path $crashPath
            if (($crashAfter - $crashBefore) -ne 0) { $failed++; Write-Output ('CYCLE=' + $i + ' CRASH_DELTA=' + ($crashAfter - $crashBefore)) }
            if ($i % 10 -eq 0) {
                $m = Get-Metrics -ProcessId 0
                Write-Output ('CYCLE=' + $i + ' failed=' + $failed + ' slowest_ms=' + $slowest)
            }
        }
        $null = Add-TestResult -Id 'W1' -Name ('process lifecycle x' + $Cycles + ' clean') -Passed ($failed -eq 0) -Measured ('failed=' + $failed)
        $sorted = @($windowTimes | Sort-Object)
        if ($sorted.Count -gt 0) {
            $median = $sorted[[int][math]::Floor($sorted.Count / 2)]
            $p90 = $sorted[[int][math]::Ceiling($sorted.Count * 0.9) - 1]
            $null = Add-TestResult -Id 'W2' -Name 'window appear time recorded' -Passed $true -Measured ('n=' + $sorted.Count + ' min=' + $sorted[0] + ' median=' + $median + ' p90=' + $p90 + ' max=' + $sorted[$sorted.Count - 1])
        }
        if ($null -ne $firstMetrics -and $null -ne $lastMetrics) {
            Write-Output ('FIRST ' + (Format-Metrics -Metrics $firstMetrics))
            Write-Output ('LAST  ' + (Format-Metrics -Metrics $lastMetrics))
        }
    }
} catch {
    Write-Output ('WINDOW_STRESS_EXCEPTION=' + $_.Exception.Message)
} finally {
    if ($null -ne $descriptor) { $null = Stop-IsolatedHost -Descriptor $descriptor -GraceMs 10000 }
    Exit-NamedGuard -Mutex $guard
}

Write-Output ('DATA_ROOT=' + $dataRoot)
Complete-TestSuite -OutFile (Join-Path $dataRoot 'window-stress.txt')
