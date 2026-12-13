$repoBase = Split-Path -Parent $PSScriptRoot
param(
    [string]$Configuration = 'Release',
    [string]$Base = 'artifacts\publish'
)
# Publish matrix: framework-dependent and self-contained, each into a fresh directory.
# Takes the shared build guard so it can never collide with a GUI stress run.
$ErrorActionPreference = 'Stop'
$root = $repoBase
. (Join-Path $root 'scripts\test-lib.ps1')

$guard = Enter-NamedGuard -Name 'Build' -TimeoutMs 300000
if ($null -eq $guard) { Write-Output 'BUILD_GUARD_TIMEOUT'; exit 2 }

try {
    $probe = [System.Threading.Mutex]::new($false, 'Global\ExusiAI.GuiTest')
    $taken = $false
    try { $taken = -not $probe.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $taken = $false }
    if (-not $taken) { try { $probe.ReleaseMutex() } catch { } }
    $probe.Dispose()
    if ($taken) { Write-Output 'TEST_LOCK_HELD'; exit 3 }

    $project = Join-Path $root 'src\ExusiAI.Desktop.Avalonia\ExusiAI.Desktop.Avalonia.csproj'
    $baseDir = Join-Path $root $Base

    function Publish-One([string]$name, [string[]]$extraArgs) {
        $out = Join-Path $baseDir $name
        if (Test-Path $out) { Remove-Item $out -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $out | Out-Null
        $args = @('publish', $project, '-c', $Configuration, '-o', $out, '--nologo') + $extraArgs
        $output = & dotnet $args 2>&1
        $errors = $output | Select-String -Pattern ': error '
        if ($errors) {
            Write-Output ($name + '_PUBLISH_ERRORS:')
            $errors | Select-Object -First 5 | ForEach-Object { Write-Output $_.Line }
            return
        }
        $files = @(Get-ChildItem $out -Recurse -File)
        $exes = @($files | Where-Object { $_.Extension -eq '.exe' } | ForEach-Object { $_.Name })
        $sizeMb = [math]::Round((($files | Measure-Object Length -Sum).Sum) / 1MB, 1)
        Write-Output ($name + '|FILES=' + $files.Count + '|SIZE_MB=' + $sizeMb + '|EXES=' + ($exes -join ','))
    }

    Publish-One 'fdd3' @()
    Publish-One 'scd3' @('-r', 'win-x64', '--self-contained', 'true')
} finally {
    Exit-NamedGuard -Mutex $guard
}
