# Hot enable/disable cycling for one plugin, driven through the real Plugin Workspace toggle.

param(
    [Parameter(Mandatory = $true)][int]$X,
    [Parameter(Mandatory = $true)][int]$Y,
    [Parameter(Mandatory = $true)][string]$Label,
    [int]$Cycles = 50,
    [int]$SettleMs = 3500
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'test-lib.ps1')

$repoRoot = Get-RepoRoot
$statePath = Join-Path $repoRoot 'artifacts\hw-gui-state.json'
if (-not (Test-Path $statePath)) { Write-Host 'NO_STATE'; exit 1 }
$state = ([IO.File]::ReadAllText($statePath, [Text.Encoding]::UTF8) | ConvertFrom-Json)
$pidValue = [int]$state.Pid
$dataRoot = [string]$state.DataRoot
$handle = [IntPtr][int64]$state.Handle

Add-Type -Namespace ExusiCycle -Name Input -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, System.UIntPtr dwExtraInfo);
'@
$null = [ExusiCycle.Input]::SetProcessDPIAware()

function Invoke-Toggle {
    $null = [ExusiCycle.Input]::SetForegroundWindow($handle)
    Start-Sleep -Milliseconds 200
    for ($i = 0; $i -lt 2; $i++) {
        $null = [ExusiCycle.Input]::SetCursorPos($X, $Y)
        Start-Sleep -Milliseconds 100
        [ExusiCycle.Input]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 50
        [ExusiCycle.Input]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 200
    }
}

Write-Host ('CYCLE_BEGIN label=' + $Label + ' cycles=' + $Cycles)
$baseline = Get-Metrics -ProcessId $pidValue
if ($null -eq $baseline) { Write-Host 'BASELINE_UNAVAILABLE'; exit 1 }
Write-Host ('BASELINE ' + (Format-Metrics -Metrics $baseline))

$failures = 0
$halfIndex = [int]($Cycles / 2)
$mid = $null
$crashPath = Get-CrashLogPath -DataRoot $dataRoot
$crashStart = Get-FileBytesSafe -Path $crashPath

for ($i = 1; $i -le $Cycles; $i++) {
    $proc = Get-Process -Id $pidValue -ErrorAction SilentlyContinue
    if ($null -eq $proc) { Write-Host ('HOST_DIED_AT=' + $i); $failures++; break }

    Invoke-Toggle
    Start-Sleep -Milliseconds $SettleMs

    if ($i -eq $halfIndex) {
        $mid = Get-Metrics -ProcessId $pidValue
        if ($null -ne $mid) { Write-Host ('MID cycle=' + $i + ' ' + (Format-Metrics -Metrics $mid)) }
    }
    if ($i % 10 -eq 0) {
        $m = Get-Metrics -ProcessId $pidValue
        if ($null -ne $m) { Write-Host ('PROGRESS cycle=' + $i + ' ' + (Format-Metrics -Metrics $m)) }
    }
}

Start-Sleep -Seconds 6
$final = Get-Metrics -ProcessId $pidValue
$crashEnd = Get-FileBytesSafe -Path $crashPath
$log = Read-HostLogText -DataRoot $dataRoot
$pluginStops = ([regex]::Matches($log, 'stopping \(state')).Count
$pluginStarts = ([regex]::Matches($log, 'Extension .* started|is Running')).Count
$errors = ([regex]::Matches($log, '\[Error\]|Unhandled|crash')).Count

if ($null -eq $final) { Write-Host 'FINAL_UNAVAILABLE reason=host gone'; exit 1 }
Write-Host ('FINAL cycle=' + $Cycles + ' ' + (Format-Metrics -Metrics $final))
if ($null -ne $mid) {
    Write-Host ('GROWTH_PRIVATE_MB=' + [math]::Round($final.Private - $baseline.Private, 1) + ' secondHalf=' + [math]::Round($final.Private - $mid.Private, 1))
    Write-Host ('GROWTH_WS_MB=' + [math]::Round($final.WorkingSet - $baseline.WorkingSet, 1) + ' secondHalf=' + [math]::Round($final.WorkingSet - $mid.WorkingSet, 1))
    Write-Host ('GROWTH_HANDLES=' + ($final.Handles - $baseline.Handles) + ' secondHalf=' + ($final.Handles - $mid.Handles))
} else {
    Write-Host ('GROWTH_PRIVATE_MB=' + [math]::Round($final.Private - $baseline.Private, 1))
    Write-Host ('GROWTH_WS_MB=' + [math]::Round($final.WorkingSet - $baseline.WorkingSet, 1))
    Write-Host ('GROWTH_HANDLES=' + ($final.Handles - $baseline.Handles))
}
Write-Host ('GROWTH_THREADS=' + ($final.Threads - $baseline.Threads) + ' GDI=' + ($final.Gdi - $baseline.Gdi) + ' USER=' + ($final.User - $baseline.User))
Write-Host ('PLUGIN_STOPS=' + $pluginStops + ' PLUGIN_STARTS=' + $pluginStarts + ' LOG_ERRORS=' + $errors)
Write-Host ('CRASH_BYTES_DELTA=' + ($crashEnd - $crashStart))
Write-Host ('ALC_STATE=NOT_MEASURED reason=no in-process diagnostic port; Unload() is invoked by ExtensionRuntime for recyclable plugins and a plugin instance is held only while Running or SuspendedInstance')
Write-Host ('CYCLES_FAILED=' + $failures)
exit 0
