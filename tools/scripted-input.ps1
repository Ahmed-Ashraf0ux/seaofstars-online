# Runs one local Sea of Stars copy with a scenario-driven Rewired input program.
#
# The scenario is the only input: this script never calls SetForegroundWindow, BringWindowToTop,
# SendInput or keybd_event, and the window is started minimized. SOSO_LOAD_SLOT makes the plugin
# press Continue itself; SOSO_SCRIPT_FILE makes it drive the local player's Rewired reads.
#
#   powershell -ExecutionPolicy Bypass -File tools/scripted-input.ps1 `
#       -Scenario tools/bot-scenarios/script-walk-80m.json
#
# The script refuses to start if the same game directory is already running; it never kills other
# copies. It stops only the process it started, unless -KeepRunning is given.
param(
    [Parameter(Mandatory = $true)][string]$Scenario,
    [string]$GameDir = 'D:\sos-game',
    [int]$LoadSlot = 0,
    [double]$StartDelay = -1,
    [int]$Player = -1,
    [string]$Transport = '',
    [int]$Slot = 1,
    [int]$TimeoutSeconds = 300,
    [switch]$LogActions,
    [switch]$KeepRunning
)

$ErrorActionPreference = 'Stop'

$scenarioPath = (Resolve-Path $Scenario).Path
$exe = Join-Path $GameDir 'SeaOfStars.exe'
if (-not (Test-Path $exe)) { throw "game executable not found: $exe" }

$sameCopy = @()
try {
    $sameCopy = @(Get-Process SeaOfStars -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $exe })
} catch {
    # Path can be unreadable for a process owned by another user; fall back to "any copy".
    $sameCopy = @(Get-Process SeaOfStars -ErrorAction SilentlyContinue)
}
if ($sameCopy.Count -gt 0) {
    throw ("$GameDir is already running (pid $($sameCopy[0].Id)); stop that copy first. " +
           "This script never kills other game processes.")
}

$log = Join-Path $GameDir 'BepInEx\config\seaofstars-online\plugin.log'
$envs = @{
    SOSO_TEST_WINDOW = '1'
    SOSO_LOAD_SLOT   = [string]$LoadSlot
    SOSO_SCRIPT_FILE = $scenarioPath
}
if ($PSBoundParameters.ContainsKey('StartDelay') -and $StartDelay -ge 0) {
    $envs['SOSO_SCRIPT_START_DELAY'] = $StartDelay.ToString([System.Globalization.CultureInfo]::InvariantCulture)
}
if ($Player -ge 0) { $envs['SOSO_SCRIPT_PLAYER'] = [string]$Player }
if ($LogActions) { $envs['SOSO_LOG_ACTIONS'] = '1' }
if ($Transport) {
    $envs['SOSO_TRANSPORT'] = $Transport
    $envs['SOSO_SLOT'] = [string]$Slot
    $envs['SOSO_HOST'] = '1'
}

$saved = @{}
foreach ($key in $envs.Keys) {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
    Set-Item -Path ("env:" + $key) -Value ([string]$envs[$key])
}

$proc = $null
try {
    $proc = Start-Process -FilePath $exe -WorkingDirectory $GameDir `
        -ArgumentList '-screen-fullscreen', '0', '-screen-width', '1280', '-screen-height', '720' `
        -WindowStyle Minimized -PassThru
    Write-Host "started pid=$($proc.Id) from $GameDir"
    Write-Host "scenario: $scenarioPath"
    Write-Host "log: $log"
} finally {
    foreach ($key in $envs.Keys) {
        if ($null -eq $saved[$key]) {
            Remove-Item -Path ("env:" + $key) -ErrorAction SilentlyContinue
        } else {
            Set-Item -Path ("env:" + $key) -Value ([string]$saved[$key])
        }
    }
}

$finished = $false
$failed = $false
try {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $proc.Refresh()
        if ($proc.HasExited) {
            Write-Host "game exited early with code $($proc.ExitCode)"
            $failed = $true
            break
        }

        if (Test-Path $log) {
            if (Select-String -Path $log -Pattern 'script: finished' -Quiet) { $finished = $true; break }
            if (Select-String -Path $log -Pattern 'script: .*(rejected|cannot read)' -Quiet) {
                Write-Host "scenario was rejected; see the log"
                $failed = $true
                break
            }
        }

        Start-Sleep -Seconds 2
    }

    if (-not $finished -and -not $failed) { Write-Host "timed out after $TimeoutSeconds s" }

    if (Test-Path $log) {
        Write-Host '--- log (script / bot / actions / sync)'
        Select-String -Path $log -Pattern 'script:|bot:|actions:|sync:' |
            Select-Object -Last 80 |
            ForEach-Object { $_.Line }
    } else {
        Write-Host "no log at $log"
    }
} finally {
    if (-not $KeepRunning -and $null -ne $proc) {
        $proc.Refresh()
        if (-not $proc.HasExited) { $proc.Kill() }
    }
}

if ($finished) { exit 0 } else { exit 1 }
