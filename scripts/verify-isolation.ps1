$repoBase = Split-Path -Parent $PSScriptRoot
$ErrorActionPreference = 'Stop'
$root = $repoBase
. (Join-Path $root 'scripts\test-lib.ps1')
$stamp = Get-RunStamp
$dataRoot = Join-Path $root ('artifacts\testdata\isolation-' + $stamp)
New-Item -ItemType Directory -Force -Path $dataRoot | Out-Null
Initialize-IsolatedRoot -DataRoot $dataRoot

$realHw = Join-Path $env:LOCALAPPDATA 'ExusiAI\homework-board'
$realBefore = ''
if (Test-Path $realHw) {
    $realBefore = (@(Get-ChildItem $realHw -Recurse -File) | ForEach-Object { $_.FullName + ':' + $_.Length } | Sort-Object) -join ';'
}
$realHashBefore = if ($realBefore) { $realBefore.GetHashCode() } else { 0 }

$guard = Enter-NamedGuard -Name 'GuiTest' -TimeoutMs 30000
$d = $null
try {
    $d = Start-IsolatedHost -Exe (Join-Path $root 'src\ExusiAI.Desktop.Avalonia\bin\Debug\net8.0-windows10.0.19041.0\ExusiAI.Desktop.Avalonia.exe') -DataRoot $dataRoot
    $w = Wait-MainWindow -Descriptor $d -TimeoutMs 60000
    Start-Sleep -Seconds 10
    $hwRoot = Join-Path $dataRoot 'plugin-data\homework-board'
    $existed = Test-Path $hwRoot
    $logText = Read-HostLogText -DataRoot $dataRoot
    $match = [regex]::Match($logText, 'Homework board started\. Root=([^,\r\n]+)')
    $loggedRoot = if ($match.Success) { $match.Groups[1].Value.Trim() } else { '(not found)' }
    Write-Output ('ISOLATED_HW_ROOT_EXISTS=' + $existed)
    Write-Output ('LOGGED_ROOT=' + $loggedRoot)
    $redirected = $loggedRoot.StartsWith($dataRoot, [StringComparison]::OrdinalIgnoreCase)
    Write-Output ('ROOT_REDIRECTED=' + $redirected)

    $realAfter = ''
    if (Test-Path $realHw) {
        $realAfter = (@(Get-ChildItem $realHw -Recurse -File) | ForEach-Object { $_.FullName + ':' + $_.Length } | Sort-Object) -join ';'
    }
    $realHashAfter = if ($realAfter) { $realAfter.GetHashCode() } else { 0 }
    Write-Output ('REAL_HW_UNTOUCHED=' + ($realHashBefore -eq $realHashAfter))
    $null = Stop-IsolatedHost -Descriptor $d -GraceMs 20000
    $d = $null
} finally {
    if ($null -ne $d) { $null = Stop-IsolatedHost -Descriptor $d -GraceMs 10000 }
    Exit-NamedGuard -Mutex $guard
}
Write-Output ('DATA_ROOT=' + $dataRoot)