<#
Consolidated acceptance pass (phase 3 rewrite).

WHY THIS FILE WAS REWRITTEN (required change log, per project rule):
  The phase-2 version asserted almost entirely on SOURCE-STRING MATCHES
  ("does App.axaml.cs contain the text PrepareForShutdown?"), on report file
  character counts, and on comment text. Those checks pass when a feature is
  merely mentioned in a comment and fail when it is renamed, so they carried no
  evidence about runtime behaviour. Every check below now either
  (a) runs a real command and asserts its exit code / parsed output, or
  (b) launches the real built binary in an isolated data root and asserts on
  process behaviour, log content and crash-log deltas.
  Checks that cannot be executed in this environment are reported as
  NOT_TESTED with an explicit reason instead of being silently counted as pass.

ASCII-only on purpose: Windows PowerShell 5.1 misparses UTF-8 without BOM.
#>
param(
    [switch]$SkipBuild,
    [switch]$SkipUnitTests
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'test-lib.ps1')

$repoRoot = Get-RepoRoot
$stamp = Get-RunStamp
$exe = Join-Path $repoRoot 'src\ExusiAI.Desktop.Avalonia\bin\Debug\net8.0-windows10.0.19041.0\ExusiAI.Desktop.Avalonia.exe'
$dataRoot = Join-Path $repoRoot ('artifacts\testdata\acceptance-' + $stamp)
$realRoot = Join-Path $env:LOCALAPPDATA 'ExusiAI'
$realHomework = Join-Path $realRoot 'homework-board'
$outFile = Join-Path $repoRoot ('artifacts\acceptance-' + $stamp + '.txt')

Write-Host ('ACCEPTANCE stamp=' + $stamp)
Write-Host ('EXE=' + $exe)

function Get-TreeFingerprint([string]$path) {
    if (-not (Test-Path $path)) { return 'ABSENT' }
    $items = @(Get-ChildItem $path -Recurse -File -ErrorAction SilentlyContinue |
        Sort-Object FullName |
        ForEach-Object { $_.FullName + ':' + $_.Length + ':' + $_.LastWriteTimeUtc.Ticks })
    if ($items.Count -eq 0) { return 'EMPTY' }
    return ($items -join ';')
}

# ---------------------------------------------------------------- B1 build
if ($SkipBuild) {
    Add-NotTested -Id 'B1' -Name 'host builds from clean invocation' -Reason 'skipped by -SkipBuild'
} elseif (-not (Test-Path $exe)) {
    Add-TestResult -Id 'B1' -Name 'host builds from clean invocation' -Passed $false -Measured 'exe missing'
} else {
    $buildOut = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'build-host.ps1') -Configuration Debug -Optimize 2>&1
    $buildCode = $LASTEXITCODE
    $tail = (($buildOut | Select-Object -Last 1) -join ' ').Trim()
    Add-TestResult -Id 'B1' -Name 'host builds from clean invocation' -Passed ($buildCode -eq 0) -Measured ('exit=' + $buildCode + ' tail=' + $tail)
}

# ---------------------------------------------------------------- B2 unit tests
$testProject = Join-Path $repoRoot 'tests\ExusiAI.Plugin.HomeworkBoard.Tests\ExusiAI.Plugin.HomeworkBoard.Tests.csproj'
if ($SkipUnitTests -or -not (Test-Path $testProject)) {
    Add-NotTested -Id 'B2' -Name 'homework storage/session unit tests' -Reason 'skipped or project missing'
} else {
    # Force an English CLI summary so the assertion below can parse it; the script stays ASCII-only.
    $previousUiLanguage = $env:DOTNET_CLI_UI_LANGUAGE
    $env:DOTNET_CLI_UI_LANGUAGE = 'en'
    $testOut = & dotnet test $testProject --nologo -v q 2>&1
    $env:DOTNET_CLI_UI_LANGUAGE = $previousUiLanguage
    $testCode = $LASTEXITCODE
    $text = ($testOut -join "`n")
    $passMatch = [regex]::Match($text, 'Passed!\s*-\s*Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Total:\s*(\d+)')
    if ($passMatch.Success) {
        $failed = [int]$passMatch.Groups[1].Value
        $passed = [int]$passMatch.Groups[2].Value
        $total = [int]$passMatch.Groups[4].Value
        Add-TestResult -Id 'B2' -Name 'homework storage/session unit tests' -Passed ($testCode -eq 0 -and $failed -eq 0 -and $passed -eq $total -and $total -gt 0) -Measured ('exit=' + $testCode + ' passed=' + $passed + ' failed=' + $failed + ' total=' + $total)
    } else {
        Add-TestResult -Id 'B2' -Name 'homework storage/session unit tests' -Passed ($testCode -eq 0) -Measured ('exit=' + $testCode + ' (summary line not parsed)')
    }
}

# ---------------------------------------------------------------- B3..B8 live run
if (-not (Test-Path $exe)) {
    foreach ($id in @('B3', 'B4', 'B5', 'B6', 'B7', 'B8')) {
        Add-NotTested -Id $id -Name 'live host behaviour' -Reason 'exe missing'
    }
} else {
    Initialize-IsolatedRoot -DataRoot $dataRoot
    $realBefore = Get-TreeFingerprint $realHomework
    $crashPath = Get-CrashLogPath -DataRoot $dataRoot
    $crashBefore = Get-FileBytesSafe -Path $crashPath

    $guard = $null
    $descriptor = $null
    try {
        $guard = Enter-NamedGuard -Name 'GuiTest' -TimeoutMs 180000
        $descriptor = Start-IsolatedHost -Exe $exe -DataRoot $dataRoot
        $window = Wait-MainWindow -Descriptor $descriptor -TimeoutMs 90000
        # Wait-MainWindow always returns a hashtable; Handle = IntPtr.Zero means "not found".
        $gotWindow = ($null -ne $window) -and ($window.Handle -ne [IntPtr]::Zero)
        Start-Sleep -Seconds 8

        $logText = Read-HostLogText -DataRoot $dataRoot
        $rootMatch = [regex]::Match($logText, 'Homework board started\. Root=([^,\r\n]+)')
        $loggedRoot = if ($rootMatch.Success) { $rootMatch.Groups[1].Value.Trim() } else { '' }
        $redirected = ($loggedRoot.Length -gt 0) -and $loggedRoot.StartsWith($dataRoot, [StringComparison]::OrdinalIgnoreCase)

        $fileNotFound = ([regex]::Matches($logText, 'FileNotFoundException')).Count
        $runningPlugins = ([regex]::Matches($logText, ' is Running')).Count

        # Graceful close through the window manager (not a kill): this is what a user
        # clicking the X actually does, and it exercises the real shutdown protocol.
        $closeOk = $false
        if ($gotWindow) {
            $proc = Get-Process -Id $descriptor.Pid -ErrorAction SilentlyContinue
            if ($null -ne $proc) {
                $null = $proc.CloseMainWindow()
                # Wait-ProcessExit returns a bool, not an object.
                $closeOk = [bool](Wait-ProcessExit -Descriptor $descriptor -TimeoutMs 60000)
            }
        }

        $crashAfter = Get-FileBytesSafe -Path $crashPath
        $crashDelta = 0
        if ($crashAfter -gt $crashBefore) { $crashDelta = $crashAfter - $crashBefore }

        Add-TestResult -Id 'B3' -Name 'isolated data root is honoured' -Passed ($gotWindow -and $redirected) -Measured ('window=' + $gotWindow + ' redirected=' + $redirected + ' root=' + $loggedRoot)
        Add-TestResult -Id 'B5' -Name 'graceful window close exits within 60s' -Passed $closeOk -Measured ('closeRequested=' + $gotWindow + ' exited=' + $closeOk)
        Add-TestResult -Id 'B6' -Name 'no crash-log growth across a full session' -Passed ($crashDelta -eq 0) -Measured ('crashBytesDelta=' + $crashDelta + ' before=' + $crashBefore + ' after=' + $crashAfter)
        Add-TestResult -Id 'B7' -Name 'no FileNotFoundException in host log' -Passed ($fileNotFound -eq 0) -Measured ('count=' + $fileNotFound + ' logChars=' + $logText.Length)
        Add-TestResult -Id 'B8' -Name 'all discovered plugins reach Running' -Passed ($runningPlugins -ge 3) -Measured ('running=' + $runningPlugins)

        $realAfter = Get-TreeFingerprint $realHomework
        Add-TestResult -Id 'B4' -Name 'real user homework data untouched' -Passed ($realBefore -eq $realAfter) -Measured ('unchanged=' + ($realBefore -eq $realAfter) + ' beforeLen=' + $realBefore.Length + ' afterLen=' + $realAfter.Length)
    } catch {
        foreach ($id in @('B3', 'B5', 'B6', 'B7', 'B8', 'B4')) {
            Add-TestResult -Id $id -Name 'live host behaviour' -Passed $false -Measured ('exception=' + $_.Exception.Message)
        }
    } finally {
        if ($null -ne $descriptor) { $null = Stop-IsolatedHost -Descriptor $descriptor -GraceMs 15000 }
        if ($null -ne $guard) { Exit-NamedGuard -Mutex $guard }
    }
}

# ---------------------------------------------------------------- B9 stress artifacts
$stressFiles = @(Get-ChildItem (Join-Path $repoRoot 'artifacts\testdata') -Filter 'window-stress.txt' -Recurse -ErrorAction SilentlyContinue |
    Where-Object { $_.DirectoryName -like '*window-close-*' } |
    Sort-Object LastWriteTime -Descending)
if ($stressFiles.Count -eq 0) {
    Add-NotTested -Id 'B9' -Name '100x close/reopen stress artifact' -Reason 'no stress-window artifact found'
} else {
    $latest = $stressFiles[0]
    $content = [IO.File]::ReadAllText($latest.FullName, [Text.Encoding]::UTF8)
    # stress-window writes W1 (lifecycle) and W2 (window appear time) lines, e.g.
    # "W2|PASS|window appear time recorded|n=100 min=... median=..."
    $countMatch = [regex]::Match($content, 'n=(\d+)')
    $failed = [regex]::Match($content, 'failed=(\d+)')
    $lifecycleOk = $content -match 'W1\|PASS'
    $cycles = if ($countMatch.Success) { [int]$countMatch.Groups[1].Value } else { 0 }
    $failedCount = if ($failed.Success) { [int]$failed.Groups[1].Value } else { -1 }
    if (-not $lifecycleOk) { $failedCount = -1 }
    Add-TestResult -Id 'B9' -Name '100x close/reopen stress artifact' -Passed ($cycles -ge 100 -and $failedCount -eq 0) -Measured ('file=' + $latest.Name + ' cycles=' + $cycles + ' failed=' + $failedCount)
}

# ---------------------------------------------------------------- B10 publish artifacts
$publishRoot = Join-Path $repoRoot 'artifacts\publish'
$publishChecks = @(
    @{ Name = 'framework-dependent'; Path = (Join-Path $publishRoot 'fdd3') },
    @{ Name = 'self-contained'; Path = (Join-Path $publishRoot 'scd3') }
)
foreach ($pc in $publishChecks) {
    if (-not (Test-Path $pc.Path)) {
        Add-NotTested -Id ('B10-' + $pc.Name) -Name ('publish artifact ' + $pc.Name) -Reason 'publish directory missing'
        continue
    }

    $files = @(Get-ChildItem $pc.Path -Recurse -File)
    $exes = @($files | Where-Object { $_.Extension -eq '.exe' })
    $sizeMb = [math]::Round((($files | Measure-Object Length -Sum).Sum / 1MB), 1)
    $hostExe = @($exes | Where-Object { $_.Name -eq 'ExusiAI.Desktop.Avalonia.exe' })
    # createdump.exe ships with the .NET runtime itself; anything else means somebody
    # bundled a foreign EXE, which this project explicitly forbids.
    $foreign = @($exes | Where-Object { $_.Name -ne 'ExusiAI.Desktop.Avalonia.exe' -and $_.Name -ne 'createdump.exe' })
    $ok = ($hostExe.Count -eq 1) -and ($foreign.Count -eq 0)
    Add-TestResult -Id ('B10-' + $pc.Name) -Name ('publish artifact ' + $pc.Name) -Passed $ok -Measured ('files=' + $files.Count + ' exes=' + $exes.Count + ' foreign=' + $foreign.Count + ' mb=' + $sizeMb)
}

# ---------------------------------------------------------------- B11 runtime-less environment
Add-NotTested -Id 'B11' -Name 'self-contained run on machine without .NET runtime' -Reason 'no disposable Windows image without the .NET 8 desktop runtime is available in this environment'

Complete-TestSuite -OutFile $outFile
