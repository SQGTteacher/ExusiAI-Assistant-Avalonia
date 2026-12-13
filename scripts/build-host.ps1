$repoBase = Split-Path -Parent $PSScriptRoot
param(
    [string]$Configuration = 'Debug',
    [switch]$Optimize,
    [switch]$AllowWhileTesting
)

# Unified host build entry point.
# Two independent hazards this script must handle:
#   1. MSBuild cannot overwrite the host exe while it is running (MSB3027/MSB3021).
#   2. A previous version killed host processes by NAME, which also killed a GUI stress
#      test running at the same time and was then misread as an application crash.
# So: take the shared build guard, refuse to run while a GUI test holds its guard, and
# only stop host processes whose executable path matches this build output.

$ErrorActionPreference = 'Stop'
$root = $repoBase
. (Join-Path $root 'scripts\test-lib.ps1')

$buildGuard = Enter-NamedGuard -Name 'Build' -TimeoutMs 180000
if ($null -eq $buildGuard) {
    Write-Output 'BUILD_GUARD_TIMEOUT'
    exit 2
}

try {
    if (-not $AllowWhileTesting) {
        $taken = $false
        $probe = [System.Threading.Mutex]::new($false, 'Global\ExusiAI.GuiTest')
        try { $taken = -not $probe.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $taken = $false }
        if (-not $taken) { try { $probe.ReleaseMutex() } catch { } }
        $probe.Dispose()
        if ($taken) {
            Write-Output 'TEST_LOCK_HELD'
            Write-Output 'A GUI test is running. Refusing to build (it would kill the test process).'
            exit 3
        }
    }

    $project = Join-Path $root 'src\ExusiAI.Desktop.Avalonia\ExusiAI.Desktop.Avalonia.csproj'
    $binDir = Join-Path $root ('src\ExusiAI.Desktop.Avalonia\bin\' + $Configuration + '\net8.0-windows10.0.19041.0')
    $exe = Join-Path $binDir 'ExusiAI.Desktop.Avalonia.exe'

    $stopped = @()
    foreach ($candidate in @(Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue)) {
        $path = $null
        try { $path = $candidate.MainModule.FileName } catch { }
        if ($null -eq $path) { continue }
        if (-not [string]::Equals($path, $exe, [StringComparison]::OrdinalIgnoreCase)) { continue }
        $startTicks = 0
        try { $startTicks = $candidate.StartTime.Ticks } catch { }
        $descriptor = [pscustomobject]@{ Process = $candidate; Pid = $candidate.Id; StartTicks = $startTicks; Path = $exe; DataRoot = '' }
        $null = Stop-IsolatedHost -Descriptor $descriptor -GraceMs 5000
        $stopped += $candidate.Id
    }
    if ($stopped.Count -gt 0) { Write-Output ('STOP_HOST pid=' + ($stopped -join ',')) }

    $lockFree = $false
    for ($i = 0; $i -lt 20; $i++) {
        if (-not (Test-Path $exe)) { $lockFree = $true; break }
        try {
            $fs = [IO.File]::Open($exe, 'Open', 'ReadWrite', 'None')
            $fs.Close()
            $lockFree = $true
            break
        } catch {
            Start-Sleep -Milliseconds 500
        }
    }
    if ($lockFree) { Write-Output 'LOCK_FREE=1' } else { Write-Output 'LOCK_FREE=0' }
    if (-not $lockFree) {
        Write-Output 'BUILD_SKIPPED_LOCK=1'
        exit 2
    }

    $dotnetArgs = @('build', $project, '-c', $Configuration, '--nologo')
    if ($Optimize) { $dotnetArgs += '-p:Optimize=true' }

    $output = & dotnet $dotnetArgs 2>&1
    $errors = $output | Select-String -Pattern ': error '
    if ($errors) {
        Write-Output 'BUILD_ERRORS:'
        $errors | Select-Object -First 10 | ForEach-Object { Write-Output $_.Line }
        exit 1
    }
    Write-Output 'BUILD_OK'
    $output | Select-String -Pattern 'warning\(s\)|error\(s\)' | Select-Object -Last 2 | ForEach-Object { Write-Output $_.Line.Trim() }
} finally {
    Exit-NamedGuard -Mutex $buildGuard
}
