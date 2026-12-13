<#
Daily-homework GUI acceptance driver (phase 4).

Why a separate driver: the acceptance has to survive across multiple shell
invocations (start host -> click -> type -> inspect disk -> stop), so the process
identity is persisted to a JSON state file instead of a live Process object.

Actions:
  start    launch the host in an isolated data root, persist state, exit 0
  status   report liveness + the homework data root actually used by the plugin
  click    left-click at screen X/Y on the host window
  type     send ASCII text to the focused control via SendKeys
  key      send a key sequence (e.g. "%{F4}" for Alt+F4)
  stop     graceful close; only force-kills this exact pid/start-time if needed

ASCII-only on purpose (PowerShell 5.1 + GBK).
#>
param(
    [ValidateSet('start', 'status', 'click', 'type', 'key', 'stop')]
    [string]$Action = 'status',
    [int]$X = 0,
    [int]$Y = 0,
    [string]$Text = '',
    # Reuse an existing data root so a restart tests persistence instead of a fresh profile.
    [string]$DataRoot = ''
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'test-lib.ps1')

$repoRoot = Get-RepoRoot
$statePath = Join-Path $repoRoot 'artifacts\hw-gui-state.json'
$exe = Join-Path $repoRoot 'src\ExusiAI.Desktop.Avalonia\bin\Debug\net8.0-windows10.0.19041.0\ExusiAI.Desktop.Avalonia.exe'

Add-Type -Namespace ExusiHw -Name Input -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
[DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, System.UIntPtr dwExtraInfo);
[DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT point);
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, System.UIntPtr dwExtraInfo);
public struct POINT { public int X; public int Y; }
'@

# System.Windows.Forms.SendKeys silently does nothing for these packaged GUI targets, so
# text goes in through KEYEVENTF_UNICODE keybd_event pairs (works for any BMP character).
function Send-UnicodeText([string]$text) {
    foreach ($ch in $text.ToCharArray()) {
        $code = [int]$ch
        $low = [byte]($code -band 0xFF)
        [ExusiHw.Input]::keybd_event(0, $low, 0x0004, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 8
        [ExusiHw.Input]::keybd_event(0, $low, 0x0006, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 8
    }
}

function Read-GuiState {
    if (-not (Test-Path $statePath)) { return $null }
    return ([IO.File]::ReadAllText($statePath, [Text.Encoding]::UTF8) | ConvertFrom-Json)
}

function Save-GuiState($state) {
    $json = $state | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText($statePath, $json, (New-Object Text.UTF8Encoding($false)))
}

function Get-LiveHost($state) {
    if ($null -eq $state) { return $null }
    $proc = Get-Process -Id $state.Pid -ErrorAction SilentlyContinue
    if ($null -eq $proc) { return $null }
    # Verify identity: never operate on a recycled pid.
    if ($proc.StartTime.Ticks -ne [long]$state.StartTicks) { return $null }
    return $proc
}

switch ($Action) {
    'start' {
        $existing = Read-GuiState
        if ($null -ne (Get-LiveHost $existing)) {
            Write-Host ('ALREADY_RUNNING pid=' + $existing.Pid)
            exit 0
        }

        if ([string]::IsNullOrWhiteSpace($DataRoot)) {
            $stamp = Get-RunStamp
            $dataRoot = Join-Path $repoRoot ('artifacts\testdata\hw-gui-' + $stamp)
        } else {
            $dataRoot = $DataRoot
        }
        Initialize-IsolatedRoot -DataRoot $dataRoot

        $guard = $null
        $descriptor = $null
        try {
            $guard = Enter-NamedGuard -Name 'GuiTest' -TimeoutMs 60000
            $descriptor = Start-IsolatedHost -Exe $exe -DataRoot $dataRoot
            $window = Wait-MainWindow -Descriptor $descriptor -TimeoutMs 90000
            if ($null -eq $window -or $window.Handle -eq [IntPtr]::Zero) {
                $tail = Read-HostLogText -DataRoot $dataRoot
                Write-Host ('NO_WINDOW log=' + $tail.Length)
                exit 1
            }

            Start-Sleep -Seconds 8
            Save-GuiState ([pscustomobject]@{
                    Pid        = $descriptor.Pid
                    StartTicks = $descriptor.StartTicks
                    DataRoot   = $dataRoot
                    Handle     = [int64]$window.Handle
                    WindowMs   = $window.ElapsedMs
                    StartedAt  = (Get-Date).ToString('o')
                })

            Write-Host ('STARTED pid=' + $descriptor.Pid + ' handle=' + $window.Handle + ' window_ms=' + $window.ElapsedMs)
            Write-Host ('DATA_ROOT=' + $dataRoot)
        } finally {
            if ($null -ne $guard) { Exit-NamedGuard -Mutex $guard }
        }
        exit 0
    }

    'status' {
        $state = Read-GuiState
        $proc = Get-LiveHost $state
        if ($null -eq $proc) { Write-Host 'HOST=DEAD'; exit 1 }
        Write-Host ('HOST=ALIVE pid=' + $proc.Id + ' ws=' + [math]::Round($proc.WorkingSet64 / 1MB, 1) + ' dataRoot=' + $state.DataRoot)
        $log = Read-HostLogText -DataRoot $state.DataRoot
        $m = [regex]::Match($log, 'Homework board started\. Root=([^,\r\n]+)')
        if ($m.Success) { Write-Host ('HW_ROOT=' + $m.Groups[1].Value.Trim()) } else { Write-Host 'HW_ROOT=(none)' }
        Write-Host ('PLUGIN_RUNNING=' + ([regex]::Matches($log, ' is Running')).Count)
        Write-Host ('LOG_ERRORS=' + ([regex]::Matches($log, '\[?fail|Exception')).Count)
        exit 0
    }

    'click' {
        $state = Read-GuiState
        $proc = Get-LiveHost $state
        if ($null -eq $proc) { Write-Host 'HOST=DEAD'; exit 1 }
        $foreground = [ExusiHw.Input]::SetForegroundWindow([IntPtr][int64]$state.Handle)
        Start-Sleep -Milliseconds 350
        # A background process usually cannot steal the foreground, so the first click only
        # activates the window and the second one actually lands on the control.
        $aware = [ExusiHw.Input]::SetProcessDPIAware()
        for ($i = 0; $i -lt 2; $i++) {
            $null = [ExusiHw.Input]::SetCursorPos($X, $Y)
            $pt = New-Object ExusiHw.Input+POINT
            $null = [ExusiHw.Input]::GetCursorPos([ref]$pt)
            if ($i -eq 0) { Write-Host ('CURSOR_REQUESTED=' + $X + ',' + $Y + ' ACTUAL=' + $pt.X + ',' + $pt.Y + ' dpiAwareSet=' + $aware) }
            Start-Sleep -Milliseconds 120
            [ExusiHw.Input]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
            Start-Sleep -Milliseconds 60
            [ExusiHw.Input]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
            Start-Sleep -Milliseconds 250
        }
        Write-Host ('CLICKED x=' + $X + ' y=' + $Y + ' foreground=' + $foreground)
        exit 0
    }

    'type' {
        $state = Read-GuiState
        $proc = Get-LiveHost $state
        if ($null -eq $proc) { Write-Host 'HOST=DEAD'; exit 1 }
        $null = [ExusiHw.Input]::SetForegroundWindow([IntPtr][int64]$state.Handle)
        Start-Sleep -Milliseconds 300
        Send-UnicodeText -text $Text
        Write-Host ('TYPED length=' + $Text.Length)
        exit 0
    }

    'key' {
        $state = Read-GuiState
        $proc = Get-LiveHost $state
        if ($null -eq $proc) { Write-Host 'HOST=DEAD'; exit 1 }
        $null = [ExusiHw.Input]::SetForegroundWindow([IntPtr][int64]$state.Handle)
        Start-Sleep -Milliseconds 300
        Add-Type -AssemblyName System.Windows.Forms
        [System.Windows.Forms.SendKeys]::SendWait($Text)
        Write-Host ('SENT_KEYS ' + $Text)
        exit 0
    }

    'stop' {
        $state = Read-GuiState
        $proc = Get-LiveHost $state
        if ($null -eq $proc) { Write-Host 'HOST=ALREADY_GONE'; exit 0 }
        $null = $proc.CloseMainWindow()
        if (-not $proc.WaitForExit(30000)) {
            Write-Host 'FORCE_KILL'
            Stop-Process -Id $proc.Id -Force
        } else {
            Write-Host 'GRACEFUL_EXIT'
        }
        exit 0
    }
}
