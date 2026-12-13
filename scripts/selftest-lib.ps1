$repoBase = Split-Path -Parent $PSScriptRoot
# Self-test for scripts/test-lib.ps1 and for the EXUSIAI_DATA_ROOT isolation.
# Proves two things before any real GUI acceptance runs:
#   1. the harness can launch, observe, measure and stop an isolated host;
#   2. the host really writes into the isolated data root and leaves the user's real
#      %LOCALAPPDATA%\ExusiAI untouched.
$ErrorActionPreference = 'Stop'
$root = $repoBase
. (Join-Path $root 'scripts\test-lib.ps1')

$stamp = Get-RunStamp
$dataRoot = Join-Path $root ('artifacts\testdata\selftest-' + $stamp)
$exe = Join-Path $root 'src\ExusiAI.Desktop.Avalonia\bin\Debug\net8.0-windows10.0.19041.0\ExusiAI.Desktop.Avalonia.exe'
$realRoot = Join-Path $env:LOCALAPPDATA 'ExusiAI'
$realSettings = Join-Path $realRoot 'settings.json'

New-Item -ItemType Directory -Force -Path $dataRoot | Out-Null

# Plugins are read-only input for a test run; junction them in so the isolated host has
# the same plugin set without copying gigabytes or mutating the real packages folder.
$realPackages = Join-Path $realRoot 'packages'
$linkPackages = Join-Path $dataRoot 'packages'
if ((Test-Path $realPackages) -and -not (Test-Path $linkPackages)) {
    try { New-Item -ItemType Junction -Path $linkPackages -Target $realPackages | Out-Null }
    catch { Write-Output ('JUNCTION_FAILED=' + $_.Exception.Message) }
}

$realBefore = 0
if (Test-Path $realSettings) { $realBefore = (Get-Item $realSettings).LastWriteTimeUtc.Ticks }
$realLogsBefore = @(Get-ChildItem (Join-Path $realRoot 'logs') -Filter 'exusiai-*.log' -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })

$crashBefore = Get-FileBytesSafe -Path (Get-CrashLogPath -DataRoot $dataRoot)

$guard = Enter-NamedGuard -Name 'GuiTest' -TimeoutMs 30000
if ($null -eq $guard) { Write-Output 'GUARD_TIMEOUT'; exit 2 }

$descriptor = $null
$exitCode = 0
try {
    $descriptor = Start-IsolatedHost -Exe $exe -DataRoot $dataRoot
    Write-Output ('STARTED pid=' + $descriptor.Pid + ' root=' + $dataRoot)

    $window = Wait-MainWindow -Descriptor $descriptor -TimeoutMs 60000
    $windowOk = $window.Handle -ne [IntPtr]::Zero
    $null = Add-TestResult -Id 'S1' -Name 'isolated host shows main window' -Passed $windowOk -Measured ('window_ms=' + $window.ElapsedMs)

    Start-Sleep -Seconds 8
    $metrics = Get-Metrics -ProcessId $descriptor.Pid
    Write-Output ('METRICS ' + (Format-Metrics -Metrics $metrics) + ' GDI=' + $metrics.Gdi + ' USER=' + $metrics.User)
    $null = Add-TestResult -Id 'S2' -Name 'metrics readable (ws/priv/handles/threads/gdi/user)' -Passed ($null -ne $metrics -and $metrics.Handles -gt 0) -Measured ((Format-Metrics -Metrics $metrics) + ' GDI=' + $metrics.Gdi)

    # --- isolation assertions -------------------------------------------------
    # settings.json is written lazily (only when a setting actually changes), so asserting
    # on it here would test nothing. What proves redirection is that EnsureDirectories ran
    # against the isolated root: plugin-data and temp only exist under the overridden root.
    $isolatedPluginData = Join-Path $dataRoot 'plugin-data'
    $isolatedTemp = Join-Path $dataRoot 'temp'
    $created = (Test-Path $isolatedPluginData) -and (Test-Path $isolatedTemp)
    $null = Add-TestResult -Id 'S3' -Name 'host created its data layout in isolated root' -Passed $created -Measured ('plugin-data=' + (Test-Path $isolatedPluginData) + ' temp=' + (Test-Path $isolatedTemp))

    $isolatedLogs = @(Get-HostLogs -DataRoot $dataRoot)
    $null = Add-TestResult -Id 'S4' -Name 'logs written into isolated root' -Passed ($isolatedLogs.Count -gt 0) -Measured ('logs=' + $isolatedLogs.Count)

    $realAfter = 0
    if (Test-Path $realSettings) { $realAfter = (Get-Item $realSettings).LastWriteTimeUtc.Ticks }
    $realUntouched = ($realAfter -eq $realBefore)
    $null = Add-TestResult -Id 'S5' -Name 'user real settings untouched' -Passed $realUntouched -Measured ('before=' + $realBefore + ' after=' + $realAfter)

    $realLogsAfter = @(Get-ChildItem (Join-Path $realRoot 'logs') -Filter 'exusiai-*.log' -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
    $newRealLogs = @($realLogsAfter | Where-Object { $realLogsBefore -notcontains $_ }).Count
    $null = Add-TestResult -Id 'S6' -Name 'no new host logs in real root' -Passed ($newRealLogs -eq 0) -Measured ('new_real_logs=' + $newRealLogs)

    # --- orderly shutdown -----------------------------------------------------
    $stopped = Stop-IsolatedHost -Descriptor $descriptor -GraceMs 20000
    $null = Add-TestResult -Id 'S7' -Name 'host exits on window close' -Passed $stopped -Measured ('forced_kill=' + (-not $stopped))

    $crashAfter = Get-FileBytesSafe -Path (Get-CrashLogPath -DataRoot $dataRoot)
    $null = Add-TestResult -Id 'S8' -Name 'no crash log delta' -Passed (($crashAfter - $crashBefore) -eq 0) -Measured ('delta=' + ($crashAfter - $crashBefore))

    $logText = Read-HostLogText -DataRoot $dataRoot
    $fileNotFound = ([regex]::Matches($logText, 'FileNotFoundException')).Count
    $null = Add-TestResult -Id 'S9' -Name 'no FileNotFoundException in isolated run' -Passed ($fileNotFound -eq 0) -Measured ('count=' + $fileNotFound)
    $descriptor = $null
} catch {
    Write-Output ('SELFTEST_EXCEPTION=' + $_.Exception.Message)
    $exitCode = 1
} finally {
    if ($null -ne $descriptor) { $null = Stop-IsolatedHost -Descriptor $descriptor -GraceMs 10000 }
    Exit-NamedGuard -Mutex $guard
}

Write-Output ('DATA_ROOT=' + $dataRoot)
if ($exitCode -ne 0) { exit $exitCode }
Complete-TestSuite -OutFile (Join-Path $dataRoot 'selftest-results.txt')
