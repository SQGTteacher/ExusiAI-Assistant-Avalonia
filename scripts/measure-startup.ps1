$repoBase = Split-Path -Parent $PSScriptRoot
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [string]$Out = (Join-Path $repoBase 'artifacts\startup-measure.txt'),
    [int]$Rounds = 10,
    [string]$Label = 'new'
)

# Startup measurement: launches an independent process, waits for the main window,
# collects the [startup] trace line written by that launch only, then closes normally.
# Must never touch other ExusiAI instances: everything is tracked by PID.

$ErrorActionPreference = 'Stop'
Set-Content -Path $Out -Value ('LABEL=' + $Label + ' EXE=' + $Exe) -Encoding UTF8
Add-Content -Path $Out -Value ('BEGIN ' + (Get-Date -Format 'HH:mm:ss')) -Encoding UTF8

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public class WinProbe {
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder sb, int max);
    public static IntPtr FindMain(uint target) {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr l) {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p == target && IsWindowVisible(h)) {
                var sb = new StringBuilder(512);
                GetWindowTextW(h, sb, 512);
                if (sb.ToString().Contains("ExusiAI")) { found = h; return false; }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
'@

$logDir = Join-Path $env:LOCALAPPDATA 'ExusiAI\logs'
$totals = New-Object System.Collections.ArrayList

for ($round = 1; $round -le $Rounds; $round++) {
    $before = @(Get-ChildItem $logDir -Filter 'exusiai-*.log' -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })

    # Use CreateProcess directly (UseShellExecute=false): ShellExecute goes through the
    # Windows Attachment Manager, which pops an "unknown publisher" warning for every
    # freshly built unsigned exe and blocks automated launches.
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $Exe
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = Split-Path -Parent $Exe
    $proc = [System.Diagnostics.Process]::Start($psi)
    $procId = $proc.Id
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $hwnd = [IntPtr]::Zero
    while ($sw.ElapsedMilliseconds -lt 45000) {
        $hwnd = [WinProbe]::FindMain([uint32]$procId)
        if ($hwnd -ne [IntPtr]::Zero) { break }
        if ($proc.HasExited) { break }
        Start-Sleep -Milliseconds 40
    }
    $windowMs = if ($hwnd -ne [IntPtr]::Zero) { $sw.ElapsedMilliseconds } else { -1 }

    $trace = ''
    $deadline = (Get-Date).AddSeconds(35)
    while ((Get-Date) -lt $deadline) {
        $fresh = @(Get-ChildItem $logDir -Filter 'exusiai-*.log' -ErrorAction SilentlyContinue |
            Where-Object { $before -notcontains $_.FullName } |
            Sort-Object LastWriteTime -Descending)
        foreach ($file in $fresh) {
            $text = [IO.File]::ReadAllText($file.FullName, [Text.Encoding]::UTF8)
            $match = [regex]::Match($text, '\[startup\][^\r\n]+')
            if ($match.Success) { $trace = $match.Value; break }
        }
        if ($trace) { break }
        Start-Sleep -Milliseconds 250
    }

    $totalMs = -1
    $totalMatch = [regex]::Match($trace, 'total=(\d+)ms')
    if ($totalMatch.Success) { $totalMs = [int]$totalMatch.Groups[1].Value; $null = $totals.Add($totalMs) }

    Add-Content -Path $Out -Value ('ROUND=' + $round + ' PID=' + $procId + ' WINDOW_MS=' + $windowMs + ' TOTAL_MS=' + $totalMs + ' TRACE=' + $trace) -Encoding UTF8

    $closed = $false
    if (-not $proc.HasExited) {
        $null = $proc.CloseMainWindow()
        if ($proc.WaitForExit(15000)) { $closed = $true } else { try { $proc.Kill() } catch { } ; Add-Content -Path $Out -Value ('KILLED_PID=' + $procId) -Encoding UTF8 }
    } else { $closed = $true }

    Add-Content -Path $Out -Value ('  closed=' + $closed) -Encoding UTF8
    Start-Sleep -Milliseconds 700
}

if ($totals.Count -gt 0) {
    $sorted = $totals | Sort-Object
    $median = $sorted[[int][Math]::Floor($sorted.Count / 2)]
    $p90 = $sorted[[int][Math]::Ceiling($sorted.Count * 0.9) - 1]
    Add-Content -Path $Out -Value ('STATS_MS n=' + $sorted.Count + ' min=' + $sorted[0] + ' median=' + $median + ' p90=' + $p90 + ' max=' + $sorted[$sorted.Count - 1]) -Encoding UTF8
} else {
    Add-Content -Path $Out -Value 'STATS_MS none' -Encoding UTF8
}
Add-Content -Path $Out -Value 'DONE' -Encoding UTF8
