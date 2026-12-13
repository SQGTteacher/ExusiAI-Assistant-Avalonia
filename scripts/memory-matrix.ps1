<#
Memory matrix (phase 3). Drives the real host through repeated actions and records
per-stage process metrics, so growth can be attributed to a stage instead of guessed.

Scenarios:
  page-switch      keyboard-only (Ctrl+1..6), always runnable.
  close-reopen     delegates to stress-window.ps1 -Mode close.
  plugin-toggle    needs a click on the workspace toggle; pass -ToggleX/-ToggleY.
  theme-switch     needs a click on the theme combo; pass -ThemeX/-ThemeY.
  homework-board   needs a click on the board button; pass -BoardX/-BoardY.
  tray-menu        needs a click on the tray icon; intentionally NOT scripted
                   (its coordinates depend on the taskbar layout).

Every scenario records Private Bytes, Working Set, managed heap, handles, threads,
GDI/USER objects and process uptime at the start, after the first half, and at the end.
The latter half is what distinguishes warmup from a real leak, so both halves are printed.

Managed page/ViewModel instance counts cannot be read from outside the process without
a diagnostic port; that column is reported as NOT_MEASURED rather than faked.
#>
param(
    [ValidateSet('page-switch', 'close-reopen', 'plugin-toggle', 'theme-switch', 'homework-board')]
    [string]$Scenario = 'page-switch',
    [int]$Cycles = 1000,
    [int]$ToggleX = 0,
    [int]$ToggleY = 0,
    [int]$ThemeX = 0,
    [int]$ThemeY = 0,
    [int]$BoardX = 0,
    [int]$BoardY = 0
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'test-lib.ps1')

$repoRoot = Get-RepoRoot
$stamp = Get-RunStamp
$exe = Join-Path $repoRoot 'src\ExusiAI.Desktop.Avalonia\bin\Debug\net8.0-windows10.0.19041.0\ExusiAI.Desktop.Avalonia.exe'
$dataRoot = Join-Path $repoRoot ('artifacts\testdata\memory-' + $Scenario + '-' + $stamp)

Add-Type -Namespace ExusiKeys -Name Input -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
[DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, System.UIntPtr dwExtraInfo);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
[DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, System.UIntPtr dwExtraInfo);
'@

function Send-CtrlDigit([int]$digit) {
    $vk = 0x30 + $digit
    [ExusiKeys.Input]::keybd_event(0x11, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 20
    [ExusiKeys.Input]::keybd_event([byte]$vk, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 20
    [ExusiKeys.Input]::keybd_event([byte]$vk, 0, 2, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 20
    [ExusiKeys.Input]::keybd_event(0x11, 0, 2, [UIntPtr]::Zero)
}

function Invoke-Click([int]$x, [int]$y) {
    $null = [ExusiKeys.Input]::SetCursorPos($x, $y)
    Start-Sleep -Milliseconds 60
    [ExusiKeys.Input]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 40
    [ExusiKeys.Input]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
}

if ($Scenario -eq 'close-reopen') {
    # Full process restarts: reuse the dedicated harness rather than duplicating it here.
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'stress-window.ps1') -Mode close -Cycles $Cycles
    exit $LASTEXITCODE
}

if ($Scenario -eq 'plugin-toggle' -and ($ToggleX -eq 0 -or $ToggleY -eq 0)) {
    Write-Host 'NOT_TESTED scenario=plugin-toggle reason=no coordinates supplied (-ToggleX/-ToggleY)'
    exit 2
}
if ($Scenario -eq 'theme-switch' -and ($ThemeX -eq 0 -or $ThemeY -eq 0)) {
    Write-Host 'NOT_TESTED scenario=theme-switch reason=no coordinates supplied (-ThemeX/-ThemeY)'
    exit 2
}
if ($Scenario -eq 'homework-board' -and ($BoardX -eq 0 -or $BoardY -eq 0)) {
    Write-Host 'NOT_TESTED scenario=homework-board reason=no coordinates supplied (-BoardX/-BoardY)'
    exit 2
}

Initialize-IsolatedRoot -DataRoot $dataRoot
$crashPath = Get-CrashLogPath -DataRoot $dataRoot
$crashStart = Get-FileBytesSafe -Path $crashPath

$guard = $null
$descriptor = $null
try {
    $guard = Enter-NamedGuard -Name 'GuiTest' -TimeoutMs 180000
    $descriptor = Start-IsolatedHost -Exe $exe -DataRoot $dataRoot
    $window = Wait-MainWindow -Descriptor $descriptor -TimeoutMs 90000
    if ($null -eq $window -or $window.Handle -eq [IntPtr]::Zero) {
        $tail = Read-HostLogText -DataRoot $dataRoot
        if ($tail.Length -gt 700) { $tail = $tail.Substring($tail.Length - 700) }
        Write-Host 'NO_WINDOW'
        Write-Host ('LOG_TAIL=' + ($tail -replace "`r?`n", ' | '))
        exit 1
    }

    # Let first-frame warmup settle before the baseline, otherwise JIT and font cache
    # show up as "growth" in the very stage we are trying to measure.
    Start-Sleep -Seconds 12
    $baseline = Get-Metrics -ProcessId $descriptor.Pid
    if ($null -eq $baseline) {
        Write-Host 'BASELINE_METRICS_UNAVAILABLE reason=process gone before baseline'
        exit 1
    }
    Write-Host ('BASELINE ' + (Format-Metrics -Metrics $baseline))
    $handle = [IntPtr]$window.Handle
    $null = [ExusiKeys.Input]::SetForegroundWindow($handle)
    Start-Sleep -Milliseconds 400

    $half = [int]($Cycles / 2)
    $mid = $null
    for ($i = 1; $i -le $Cycles; $i++) {
        switch ($Scenario) {
            'page-switch' {
                $digit = ($i % 6) + 1
                Send-CtrlDigit -digit $digit
                Start-Sleep -Milliseconds 120
            }
            'plugin-toggle' {
                Invoke-Click -x $ToggleX -y $ToggleY
                Start-Sleep -Milliseconds 900
            }
            'theme-switch' {
                Invoke-Click -x $ThemeX -y $ThemeY
                Start-Sleep -Milliseconds 700
            }
            'homework-board' {
                Invoke-Click -x $BoardX -y $BoardY
                Start-Sleep -Milliseconds 1200
            }
        }

        if ($i -eq $half) {
            $mid = Get-Metrics -ProcessId $descriptor.Pid
            if ($null -eq $mid) {
                Write-Host ('PROCESS_DIED_AT_CYCLE=' + $i)
                break
            }
            Write-Host ('HALF cycle=' + $i + ' ' + (Format-Metrics -Metrics $mid))
        }
    }

    # Settle: give GC and the renderer a chance to reclaim before the final sample.
    Start-Sleep -Seconds 8
    $final = Get-Metrics -ProcessId $descriptor.Pid
    if ($null -eq $final) {
        Write-Host 'FINAL_METRICS_UNAVAILABLE reason=process gone before final sample'
        exit 1
    }
    $crashEnd = Get-FileBytesSafe -Path $crashPath
    Write-Host ('FINAL cycle=' + $Cycles + ' ' + (Format-Metrics -Metrics $final))
    Write-Host ('SCENARIO=' + $Scenario + ' CYCLES=' + $Cycles)
    Write-Host ('GROWTH_PRIVATE_MB=' + [math]::Round($final.Private - $baseline.Private, 1) + ' secondHalf=' + [math]::Round($final.Private - $mid.Private, 1))
    Write-Host ('GROWTH_WS_MB=' + [math]::Round($final.WorkingSet - $baseline.WorkingSet, 1) + ' secondHalf=' + [math]::Round($final.WorkingSet - $mid.WorkingSet, 1))
    Write-Host ('GROWTH_MANAGED_MB=' + [math]::Round($final.ManagedHeap - $baseline.ManagedHeap, 1) + ' secondHalf=' + [math]::Round($final.ManagedHeap - $mid.ManagedHeap, 1))
    Write-Host ('GROWTH_HANDLES=' + ($final.Handles - $baseline.Handles) + ' secondHalf=' + ($final.Handles - $mid.Handles))
    Write-Host ('GROWTH_THREADS=' + ($final.Threads - $baseline.Threads))
    Write-Host ('GROWTH_GDI=' + ($final.Gdi - $baseline.Gdi) + ' GROWTH_USER=' + ($final.User - $baseline.User))
    Write-Host ('PAGE_INSTANCES=NOT_MEASURED reason=no in-process diagnostic port')
    Write-Host ('CRASH_BYTES_DELTA=' + ($crashEnd - $crashStart))
    Write-Host ('DATA_ROOT=' + $dataRoot)
} finally {
    if ($null -ne $descriptor) {
        $proc = Get-Process -Id $descriptor.Pid -ErrorAction SilentlyContinue
        if ($null -ne $proc) { $null = $proc.CloseMainWindow(); Start-Sleep -Seconds 3 }
        $null = Stop-IsolatedHost -Descriptor $descriptor -GraceMs 20000
    }
    if ($null -ne $guard) { Exit-NamedGuard -Mutex $guard }
}
exit 0
