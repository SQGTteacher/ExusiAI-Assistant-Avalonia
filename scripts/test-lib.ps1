$repoBase = Split-Path -Parent $PSScriptRoot
# Shared harness for every GUI/stress script in this repo.
# ASCII-only on purpose: Windows PowerShell 5.1 misparses UTF-8 without BOM when the
# file contains non-ASCII characters.
#
# Design rules that come from real incidents in this project:
# 1. Build and GUI-stress must never run at the same time. A previous build script
#    killed the host process while a 500-click stress test was running, which was then
#    misdiagnosed as a crash. Guarded by two named mutexes.
# 2. Never Stop-Process by name: it kills the user's own instances. Processes are
#    identified by (pid, start time, executable path).
# 3. GUI children must not inherit our stdio handles, otherwise the caller's pipe stays
#    open and background jobs never return. Children run with UseShellExecute=false and
#    redirected streams going to files under the run directory.
# 4. Every run gets an isolated data root via EXUSIAI_DATA_ROOT so tests never touch the
#    user's real settings, homework data or plugin state.

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$script:TestRoot = $repoBase
$script:Results = New-Object System.Collections.ArrayList

function Get-RepoRoot { return $script:TestRoot }

# Build an isolated data root for a test run.
# IMPORTANT: copy, never junction. A junction would let "install/uninstall plugin" style
# tests write straight through into the user's real packages folder. Both trees are small
# (~10 MB packages, ~13 MB ClassIsland data), so a copy is cheap insurance.
function Initialize-IsolatedRoot {
    param(
        [Parameter(Mandatory = $true)][string]$DataRoot,
        [switch]$SkipClassIslandData
    )

    New-Item -ItemType Directory -Force -Path $DataRoot | Out-Null
    $real = Join-Path $env:LOCALAPPDATA 'ExusiAI'

    $realPackages = Join-Path $real 'packages'
    $targetPackages = Join-Path $DataRoot 'packages'
    if ((Test-Path $realPackages) -and -not (Test-Path $targetPackages)) {
        Copy-Item $realPackages -Destination $targetPackages -Recurse -Force
    }

    if (-not $SkipClassIslandData) {
        # A copy of the real session data keeps the timetable / theme / island config
        # realistic while every write stays inside the isolated root.
        $realCi = Join-Path $real 'plugin-data\exusiai.classisland'
        $targetCi = Join-Path $DataRoot 'plugin-data\exusiai.classisland'
        if ((Test-Path $realCi) -and -not (Test-Path $targetCi)) {
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $targetCi) | Out-Null
            Copy-Item $realCi -Destination $targetCi -Recurse -Force
        }
    }
}

function Get-RunStamp {
    return (Get-Date -Format 'yyyyMMdd-HHmmss')
}

# ---------------------------------------------------------------- mutexes

function Enter-NamedGuard {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [int]$TimeoutMs = 120000
    )
    # Must use ::new(): New-Object parses trailing arguments as -ArgumentList and
    # positional binding fails for this constructor.
    $mutex = [System.Threading.Mutex]::new($false, 'Global\ExusiAI.' + $Name)
    try {
        $acquired = $mutex.WaitOne($TimeoutMs)
    } catch [System.Threading.AbandonedMutexException] {
        # Previous owner died while holding it; we own it now and that is fine.
        $acquired = $true
    }
    if (-not $acquired) {
        $mutex.Dispose()
        return $null
    }
    return $mutex
}

function Exit-NamedGuard {
    param($Mutex)
    if ($null -eq $Mutex) { return }
    try { $Mutex.ReleaseMutex() } catch { }
    try { $Mutex.Dispose() } catch { }
}

# ---------------------------------------------------------------- process control

function Get-TestProcess {
    param([Parameter(Mandatory = $true)][System.Diagnostics.Process]$Process)
    try { return $Process.StartTime.Ticks } catch { return 0 }
}

# Start a host process in full isolation. Returns a descriptor we can safely stop later.
# A live host left behind by an earlier run holds the single-instance lock, so every new
# launch exits 0 with no window and no log. That failure mode is indistinguishable from a
# crash unless we check for it first, so refuse to start instead of reporting a phantom bug.
function Assert-NoStaleHost {
    param([Parameter(Mandatory = $true)][string]$Exe)
    $exePath = (Resolve-Path $Exe).Path
    $stale = @(Get-Process -Name 'ExusiAI.Desktop.Avalonia' -ErrorAction SilentlyContinue | Where-Object {
            try { $_.MainModule.FileName -eq $exePath } catch { $false }
        })
    if ($stale.Count -gt 0) {
        $details = ($stale | ForEach-Object { 'pid=' + $_.Id + '@' + $_.StartTime.ToString('HH:mm:ss') }) -join ','
        throw ('STALE_HOST_INSTANCE ' + $details + ' exe=' + $exePath + ' - close it first; it holds the single-instance lock and makes new launches exit silently.')
    }
}

function Start-IsolatedHost {
    param(
        [Parameter(Mandatory = $true)][string]$Exe,
        [Parameter(Mandatory = $true)][string]$DataRoot,
        [string]$WorkDir,
        [hashtable]$Environment = @{}
    )

    $exePath = (Resolve-Path $Exe).Path
    Assert-NoStaleHost -Exe $exePath
    if ([string]::IsNullOrWhiteSpace($WorkDir)) { $WorkDir = Split-Path -Parent $exePath }

    New-Item -ItemType Directory -Force -Path $DataRoot | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $DataRoot 'stdout') | Out-Null

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.WorkingDirectory = $WorkDir
    $psi.UseShellExecute = $false
    # Redirected to files: keeps our own stdio pipes out of the child's handle table.
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $psi.EnvironmentVariables['EXUSIAI_DATA_ROOT'] = $DataRoot
    foreach ($key in $Environment.Keys) { $psi.EnvironmentVariables[$key] = [string]$Environment[$key] }

    $stamp = Get-RunStamp
    $outPath = Join-Path $DataRoot ('stdout\host-' + $stamp + '.out.txt')
    $errPath = Join-Path $DataRoot ('stdout\host-' + $stamp + '.err.txt')

    $process = [System.Diagnostics.Process]::Start($psi)
    # Drain async so a chatty child can never block on a full pipe. Keep the tasks on the
    # descriptor: an early crash is invisible otherwise, because the streams are unusable
    # once the process exits and nothing was ever written to disk.
    $outTask = $null
    $errTask = $null
    try {
        $outTask = $process.StandardOutput.ReadToEndAsync()
        $errTask = $process.StandardError.ReadToEndAsync()
    } catch { }

    $descriptor = [pscustomobject]@{
        Process  = $process
        Pid      = $process.Id
        StartTicks = Get-TestProcess -Process $process
        Path     = $exePath
        DataRoot = $DataRoot
        OutPath  = $outPath
        ErrPath  = $errPath
        OutTask  = $outTask
        ErrTask  = $errTask
    }
    return $descriptor
}

function Save-HostStreams {
    param($Descriptor)
    if ($null -eq $Descriptor) { return }
    # Best effort: write whatever the child produced so an early crash leaves evidence.
    try {
        if ($null -ne $Descriptor.OutTask -and $Descriptor.OutTask.IsCompleted) {
            Set-Content -Path $Descriptor.OutPath -Value $Descriptor.OutTask.Result -Encoding UTF8
        }
    } catch { }
    try {
        if ($null -ne $Descriptor.ErrTask -and $Descriptor.ErrTask.IsCompleted) {
            Set-Content -Path $Descriptor.ErrPath -Value $Descriptor.ErrTask.Result -Encoding UTF8
        }
    } catch { }
}

function Stop-IsolatedHost {
    param($Descriptor, [int]$GraceMs = 15000)

    if ($null -eq $Descriptor) { return $true }
    $process = $Descriptor.Process
    try {
        if ($process.HasExited) { Save-HostStreams -Descriptor $Descriptor; $process.Dispose(); return $true }
    } catch { }

    # Verify identity before touching anything: never kill a recycled pid.
    $current = Get-Process -Id $Descriptor.Pid -ErrorAction SilentlyContinue
    if ($null -eq $current) { try { $process.Dispose() } catch { } ; return $true }
    try {
        if ((Get-TestProcess -Process $current) -ne $Descriptor.StartTicks) {
            Write-Verbose ('pid recycled, not stopping ' + $Descriptor.Pid)
            try { $process.Dispose() } catch { }
            return $true
        }
    } catch { }

    try {
        if ($current.MainWindowHandle -ne [IntPtr]::Zero) { $null = $current.CloseMainWindow() }
        if (-not $process.WaitForExit($GraceMs)) {
            $process.Kill()
            $null = $process.WaitForExit(5000)
            try { $process.Dispose() } catch { }
            return $false
        }
    } catch {
        try { $process.Kill() } catch { }
    }
    try { $process.Dispose() } catch { }
    return $true
}

# ---------------------------------------------------------------- window helpers

if (-not ('ExusiWindowProbe' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public class ExusiWindowProbe {
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    public static IntPtr Find(uint target, string contains) {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr l) {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p == target && IsWindowVisible(h)) {
                var sb = new StringBuilder(512);
                GetWindowTextW(h, sb, 512);
                var title = sb.ToString();
                if (title.Length > 0 && (contains == null || title.Contains(contains))) { found = h; return false; }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public static int CountVisible(uint target) {
        int count = 0;
        EnumWindows(delegate(IntPtr h, IntPtr l) {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p == target && IsWindowVisible(h)) {
                var sb = new StringBuilder(512);
                GetWindowTextW(h, sb, 512);
                if (sb.Length > 0) { count++; }
            }
            return true;
        }, IntPtr.Zero);
        return count;
    }

    public static string Title(IntPtr h) {
        var sb = new StringBuilder(512);
        GetWindowTextW(h, sb, 512);
        return sb.ToString();
    }

    [DllImport("user32.dll")] public static extern uint GetGuiResources(IntPtr hProcess, uint flags);
    [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);

    // GetGuiResources needs a process handle with PROCESS_QUERY_INFORMATION (0x0400).
    public static uint GdiObjects(int pid) { return GuiCount(pid, 0); }
    public static uint UserObjects(int pid) { return GuiCount(pid, 1); }
    static uint GuiCount(int pid, uint flags) {
        IntPtr h = OpenProcess(0x0400, false, (uint)pid);
        if (h == IntPtr.Zero) { return 0; }
        try { return GetGuiResources(h, flags); } finally { CloseHandle(h); }
    }
}
'@
}

function Wait-MainWindow {
    param(
        [Parameter(Mandatory = $true)]$Descriptor,
        [string]$TitleContains = 'ExusiAI',
        [int]$TimeoutMs = 45000
    )
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        $handle = [ExusiWindowProbe]::Find([uint32]$Descriptor.Pid, $TitleContains)
        if ($handle -ne [IntPtr]::Zero) { return @{ Handle = $handle; ElapsedMs = $sw.ElapsedMilliseconds } }
        try { if ($Descriptor.Process.HasExited) { break } } catch { break }
        Start-Sleep -Milliseconds 40
    }
    return @{ Handle = [IntPtr]::Zero; ElapsedMs = -1 }
}

function Wait-ProcessExit {
    param($Descriptor, [int]$TimeoutMs = 20000)
    try {
        if ($Descriptor.Process.WaitForExit($TimeoutMs)) { return $true }
    } catch { return $true }
    return $false
}

# ---------------------------------------------------------------- evidence helpers

function Get-CrashLogPath {
    param([string]$DataRoot)
    return (Join-Path $DataRoot 'logs\startup-crash.log')
}

function Get-FileBytesSafe {
    param([string]$Path)
    if (Test-Path $Path) { return (Get-Item $Path).Length }
    return 0
}

function Get-HostLogs {
    param([string]$DataRoot)
    $dir = Join-Path $DataRoot 'logs'
    if (-not (Test-Path $dir)) { return @() }
    return @(Get-ChildItem $dir -Filter 'exusiai-*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime)
}

function Read-HostLogText {
    param([string]$DataRoot, [datetime]$Since = [datetime]::MinValue)
    $builder = New-Object System.Text.StringBuilder
    foreach ($file in (Get-HostLogs -DataRoot $DataRoot)) {
        if ($file.LastWriteTime -lt $Since) { continue }
        [void]$builder.Append([IO.File]::ReadAllText($file.FullName, [Text.Encoding]::UTF8))
    }
    return $builder.ToString()
}

function Get-Metrics {
    param([Parameter(Mandatory = $true)][int]$ProcessId)
    $p = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if ($null -eq $p) { return $null }
    $p.Refresh()
    return [pscustomobject]@{
        Pid        = $ProcessId
        WorkingSet = [math]::Round($p.WorkingSet64 / 1MB, 1)
        Private    = [math]::Round($p.PrivateMemorySize64 / 1MB, 1)
        ManagedHeap = [math]::Round([GC]::GetTotalMemory($false) / 1MB, 1)
        Handles    = $p.HandleCount
        Threads    = $p.Threads.Count
        Gdi        = [ExusiWindowProbe]::GdiObjects($ProcessId)
        User       = [ExusiWindowProbe]::UserObjects($ProcessId)
    }
}

function Format-Metrics {
    param($Metrics)
    if ($null -eq $Metrics) { return 'WS=NA PRIV=NA H=NA T=NA' }
    return ('WS=' + $Metrics.WorkingSet + ' PRIV=' + $Metrics.Private + ' H=' + $Metrics.Handles + ' T=' + $Metrics.Threads)
}

# ---------------------------------------------------------------- assertions

function Add-TestResult {
    param(
        [Parameter(Mandatory = $true)][string]$Id,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][bool]$Passed,
        [string]$Measured = '',
        [string]$Status = ''
    )
    $state = if ($Passed) { 'PASS' } elseif ($Status) { $Status } else { 'FAIL' }
    $row = [pscustomobject]@{ Id = $Id; Name = $Name; State = $state; Measured = $Measured }
    [void]$script:Results.Add($row)
    # Write-Host, not Write-Output: callers routinely do "$null = Add-TestResult ..." and
    # that would silently swallow the line we need in the transcript.
    Write-Host ($Id + '|' + $state + '|' + $Name + '|' + $Measured)
    return $row
}

function Add-NotTested {
    param([string]$Id, [string]$Name, [string]$Reason)
    [void](Add-TestResult -Id $Id -Name $Name -Passed $false -Measured $Reason -Status 'NOT_TESTED')
}

function Complete-TestSuite {
    param([string]$OutFile = '')

    $pass = @($script:Results | Where-Object { $_.State -eq 'PASS' }).Count
    $fail = @($script:Results | Where-Object { $_.State -eq 'FAIL' }).Count
    $notTested = @($script:Results | Where-Object { $_.State -eq 'NOT_TESTED' }).Count
    $blocked = @($script:Results | Where-Object { $_.State -eq 'BLOCKED' }).Count

    Write-Host ('SUMMARY pass=' + $pass + ' fail=' + $fail + ' not_tested=' + $notTested + ' blocked=' + $blocked)
    if ($OutFile) {
        $lines = @($script:Results | ForEach-Object { $_.Id + '|' + $_.State + '|' + $_.Name + '|' + $_.Measured })
        $lines += ('SUMMARY pass=' + $pass + ' fail=' + $fail + ' not_tested=' + $notTested + ' blocked=' + $blocked)
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        [IO.File]::WriteAllLines($OutFile, $lines, $utf8)
    }

    # A failed assertion must produce a non-zero exit code; "all suppressed" is not success.
    if ($fail -gt 0) { exit 1 }
    exit 0
}
