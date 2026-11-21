# Two or three live Sea of Stars copies on one Windows session, mock transport, no Steam needed.
# - A = D:\sos-game   (host,  mock slot 1, player index 0, lobby MOCK1)
# - B = D:\sos-game2  (guest, mock slot 2, player index 1, SOSO_JOIN=MOCK1)
# - C = D:\sos-game3  (guest, mock slot 3, player index 2, SOSO_JOIN=MOCK1)
#
# Every copy starts with -WindowStyle Minimized and is re-minimized while Unity boots. This script
# never calls SetForegroundWindow/BringWindowToTop and never sends keystrokes: the only input is the
# mod's Rewired-level bot (SOSO_SCRIPT_MOVE), and the save is entered through SOSO_LOAD_SLOT=0.
# The save slots are throwaway test saves (owner, 2026-11-21): served as-is, nothing is restored.
param(
    [ValidateRange(2, 3)][int]$Clients = 2,
    [string]$GameA = 'D:\sos-game',
    [string]$GameB = 'D:\sos-game2',
    [string]$GameC = 'D:\sos-game3',
    [int]$LoadWait = 24000,
    [int]$SyncSeconds = 40,
    [string]$Evidence = 'D:\seaofstars-online\local',
    [switch]$ProbeCoop,
    [int]$Loss = 0,
    [int]$DelayMs = 0,
    [switch]$ScriptMove,
    # Gate D: one copy walks to the nearest encounter with BattleEntry (SOSO_BATTLE_ROUTE) and both
    # copies dump the scene's EncounterTriggers (SOSO_DUMP_TRIGGERS). Only the host moves, so the
    # encounter is the host's own game start, which is what EncounterSync broadcasts.
    [switch]$BattleEntry,
    # After the run, execute the log QA (qa-three-client.py with -Scenario, or qa-two-client.py for
    # a plain pair run) and exit with its code.
    [switch]$Qa,
    [string]$Scenario = ''
)

. (Join-Path $PSScriptRoot 'game-lease.ps1')
$leaseBuild = ''
try { $leaseBuild = (& git -C (Split-Path $PSScriptRoot -Parent) rev-parse --short HEAD 2>$null) } catch { }
$lease = Enter-GameLease -Holder 'two-client.ps1' -Build $leaseBuild
if (-not $lease) { exit 2 }

$ErrorActionPreference = 'Stop'
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class W {
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@

$labels = @('host', 'guest1', 'guest2')
$dirs = @($GameA, $GameB, $GameC)[0..($Clients - 1)]

$saveDir = Join-Path $env:USERPROFILE 'AppData\LocalLow\Sabotage Studio\Sea of Stars'
New-Item -ItemType Directory -Force -Path $Evidence | Out-Null

Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
for ($i = 1; $i -lt $Clients; $i++) {
    New-Item -ItemType Directory -Force -Path (Join-Path $dirs[$i] 'BepInEx\plugins\SeaOfStarsOnline') | Out-Null
    Copy-Item (Join-Path $GameA 'BepInEx\plugins\SeaOfStarsOnline\*') (Join-Path $dirs[$i] 'BepInEx\plugins\SeaOfStarsOnline') -Recurse -Force
}
Start-Sleep -Seconds 3
$mock = Join-Path $env:TEMP 'seaofstars-online'
if (Test-Path $mock) { Remove-Item $mock -Recurse -Force }
New-Item -ItemType Directory -Force -Path $mock | Out-Null

function Start-Copy([string]$dir, [hashtable]$envVars) {
    # Start-Process (shell execute) detaches the child's stdio: with ProcessStartInfo the game
    # copies inherit this script's stdout pipe and hold it open, so a piped caller never sees EOF.
    foreach ($k in $envVars.Keys) { Set-Item -Path ("env:" + $k) -Value ([string]$envVars[$k]) }
    try {
        $p = Start-Process -FilePath (Join-Path $dir 'SeaOfStars.exe') -WorkingDirectory $dir `
            -ArgumentList '-screen-fullscreen','0','-screen-width','1280','-screen-height','720' `
            -WindowStyle Minimized -PassThru
    } finally {
        foreach ($k in $envVars.Keys) { Remove-Item -Path ("env:" + $k) -ErrorAction SilentlyContinue }
    }
    Write-Host "started $($p.Id) from $dir"
    return $p
}

$script:shotRefused = 0
function Shot([IntPtr]$h, [string]$out) {
    # PrintWindow renders a minimized window into a bitmap without showing, moving or focusing it.
    # But a minimized window has only its caption: GetWindowRect returns ~160x28 and the PNG is a
    # title bar, not the game. Never write that as evidence; say so loudly instead.
    Add-Type -AssemblyName System.Drawing
    if ($h -eq [IntPtr]::Zero) { Write-Host "shot: no window handle for $out"; $script:shotRefused++; return }
    $r = New-Object W+RECT
    [W]::GetWindowRect($h, [ref]$r) | Out-Null
    $w = $r.Right - $r.Left; $hh = $r.Bottom - $r.Top
    if ($w -lt 320 -or $hh -lt 240) {
        Write-Host "shot: REFUSED ${w}x${hh} for $out (window minimized or wrong handle); no evidence written"
        $script:shotRefused++
        return
    }
    $bmp = New-Object System.Drawing.Bitmap $w, $hh
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    try { [W]::PrintWindow($h, $hdc, 2) | Out-Null } finally { $g.ReleaseHdc($hdc); $g.Dispose() }
    $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Host "shot: wrote $out (${w}x${hh})"
}

function Minimize-Window([IntPtr]$h) {
    if ($h -eq [IntPtr]::Zero) { return }
    [W]::ShowWindow($h, 6) | Out-Null   # SW_MINIMIZE; never SW_RESTORE/SW_SHOW
}

function InGame([string]$log) {
    if (-not (Test-Path $log)) { return $false }
    return [bool](Select-String -Path $log -Pattern 'sync: scene=' -Quiet)
}

# One process per client. Guests join the host's MOCK1 lobby; player index matches the log order
# used by qa-three-client.py (host=0, then guests).
$probe = @{ SOSO_TEST_WINDOW = '1'; SOSO_LOAD_SLOT = '0' }
if ($ProbeCoop) { $probe['SOSO_PROBE_COOP'] = '1' }
if ($Loss -gt 0) { $probe['SOSO_MOCK_LOSS'] = [string]$Loss }
if ($DelayMs -gt 0) { $probe['SOSO_MOCK_DELAY'] = [string]$DelayMs }
$probe['SOSO_SCRIPT_MOVE'] = if ($ScriptMove) { '1' } else { '0' }

$procs = @()
$logs = @()
for ($i = 0; $i -lt $Clients; $i++) {
    $envs = @{ SOSO_TRANSPORT = 'mock'; SOSO_SLOT = [string]($i + 1); SOSO_PLAYER_INDEX = [string]$i }
    foreach ($k in $probe.Keys) { $envs[$k] = $probe[$k] }
    # Pair gate keeps the original behaviour (only the guest walks). Trio runs walk every client so
    # each body's remote copy can be compared against its owner.
    if ($i -eq 0 -and $Clients -eq 2) { $envs['SOSO_SCRIPT_MOVE'] = '0' }
    if ($i -eq 0) { $envs['SOSO_HOST'] = '1' } else { $envs['SOSO_JOIN'] = 'MOCK1' }
    if ($BattleEntry) {
        $envs['SOSO_SCRIPT_MOVE'] = '0'
        $envs['SOSO_DUMP_TRIGGERS'] = '1'
        if ($i -eq 0) { $envs['SOSO_BATTLE_ROUTE'] = '1' }
    }
    $procs += Start-Copy $dirs[$i] $envs
    $logs += Join-Path $dirs[$i] 'BepInEx\config\seaofstars-online\plugin.log'
    Start-Sleep -Seconds $(if ($i -eq 0) { 6 } else { 2 })
}

# Unity re-shows its window while loading; keep every copy minimized until it has settled.
$settle = (Get-Date).AddSeconds(20)
while ((Get-Date) -lt $settle) {
    for ($i = 0; $i -lt $Clients; $i++) {
        if (-not $procs[$i].HasExited) {
            $procs[$i].Refresh()
            Minimize-Window $procs[$i].MainWindowHandle
        }
    }
    Start-Sleep -Seconds 1
}

for ($i = 0; $i -lt $Clients; $i++) {
    $procs[$i].Refresh()
    "$($labels[$i]) pid=$($procs[$i].Id) window=$($procs[$i].MainWindowHandle)"
    if ($procs[$i].HasExited) { "$($labels[$i]) exited early: $($procs[$i].ExitCode)" }
}

# SOSO_LOAD_SLOT makes the plugin press Continue itself, so no focus or keystrokes are needed.
$deadline = (Get-Date).AddSeconds([Math]::Max(60, [int]($LoadWait / 1000) + 30))
while ((Get-Date) -lt $deadline) {
    $states = @()
    for ($i = 0; $i -lt $Clients; $i++) { $states += (InGame $logs[$i]) }
    "wait: " + (($labels | ForEach-Object -Begin { $i = 0 } -Process { "$_ in-game=$($states[$i])"; $i++ }) -join ' ')
    if (-not ($states -contains $false)) { break }
    Start-Sleep -Milliseconds 8000
}
Start-Sleep -Milliseconds 3000

if ($BattleEntry) {
    # The host walks east to the nearest trigger, waits, then presses Interact; a battle start is
    # the marker. Damage clicks run after it, so wait for the driver to finish its input sequence.
    $deadline = (Get-Date).AddSeconds(180)
    $found = $false
    $done = $false
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $logs[0]) {
            if (Select-String -Path $logs[0] -Pattern 'route: battle started' -Quiet) { $found = $true; break }
            if (Select-String -Path $logs[0] -Pattern 'route: route done' -Quiet) { $done = $true; break }
        }
        if ($procs[0].HasExited) { break }
        Start-Sleep -Seconds 2
    }
    "battle entry marker=$found routeDone=$done"
    if ($found) {
        $deadline = (Get-Date).AddSeconds(75)
        while ((Get-Date) -lt $deadline) {
            if (Select-String -Path $logs[0] -Pattern 'route: battle input done|route: battle ended' -Quiet) { break }
            if ($procs[0].HasExited) { break }
            Start-Sleep -Seconds 2
        }
    }
    Start-Sleep -Seconds 3
} elseif ($ScriptMove) {
    # Every client runs the Rewired-level walk. Wait until each log has its stop marker, then let
    # one more status interval record the position it stopped at.
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline) {
        $stopped = $true
        for ($i = 0; $i -lt $Clients; $i++) {
            if (-not (Test-Path $logs[$i])) { $stopped = $false; continue }
            if (-not (Select-String -Path $logs[$i] -Pattern 'bot: stopped' -Quiet)) { $stopped = $false }
        }
        if ($stopped) { break }
        Start-Sleep -Seconds 1
    }
    "bot walks finished=$stopped; waiting for the next status line"
    Start-Sleep -Seconds 12
} else {
    Start-Sleep -Seconds $SyncSeconds
}

for ($i = 0; $i -lt $Clients; $i++) {
    Shot $procs[$i].MainWindowHandle (Join-Path $Evidence ("n-client-$($labels[$i]).png"))
}

# The plugin logs are the evidence. Always copy them beside the run and fail loudly if one is
# missing or empty, instead of leaving only screenshots that may be title bars.
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$emptyLogs = 0
for ($i = 0; $i -lt $Clients; $i++) {
    $label = $labels[$i]
    $dest = Join-Path $Evidence ("{0}.plugin.log" -f $label)
    if (Test-Path $logs[$i]) {
        Copy-Item $logs[$i] $dest -Force
        $size = (Get-Item $dest).Length
        "log: $label -> $dest ($size bytes)"
        if ($size -lt 200) { "ERROR: $label plugin log is only $size bytes; the copy may not have started"; $emptyLogs++ }
    } else {
        "ERROR: $label plugin log missing at $($logs[$i])"; $emptyLogs++
    }
}
"shot refused: $($script:shotRefused) (a refused capture is not evidence)"
if ($emptyLogs -gt 0) {
    "EVIDENCE: $emptyLogs copy log(s) missing or empty; this run is not judgeable"
    foreach ($p in $procs) { try { if (-not $p.HasExited) { $p.Kill() } } catch { } }
    exit 4
}

for ($i = 0; $i -lt $Clients; $i++) {
    "--- $($labels[$i]) log (tail)"
    if (Test-Path $logs[$i]) { Get-Content $logs[$i] -Tail 25 }
}

$qaExit = 0
if ($Qa) {
    $python = 'python'
    if ($BattleEntry) {
        & $python (Join-Path $PSScriptRoot 'qa-battle.py') --host $logs[0] --guest $logs[1] --require-probe
    } elseif ($Clients -eq 2 -and -not $Scenario) {
        & $python (Join-Path $PSScriptRoot 'qa-two-client.py') --host $logs[0] --client $logs[1]
    } else {
        if (-not $Scenario) { $Scenario = Join-Path $PSScriptRoot 'bot-scenarios\trio-walk.json' }
        $qaArgs = @((Join-Path $PSScriptRoot 'qa-three-client.py'), '--scenario', $Scenario)
        for ($i = 0; $i -lt $Clients; $i++) {
            $qaArgs += @('--log', ("{0}={1}" -f $labels[$i], $logs[$i]))
        }
        & $python @qaArgs
    }
    $qaExit = $LASTEXITCODE
}

"--- stopping all copies"
foreach ($p in $procs) { if (-not $p.HasExited) { $p.Kill() } }
Start-Sleep -Seconds 3


# Harmony guard: zero patches means the run proves nothing.
$harmonyBad = @(Select-String -Path $logs -Pattern 'PATCHALL FAILED|INPUT PATCHES MISSING' -ErrorAction SilentlyContinue)
if ($harmonyBad.Count -gt 0) {
    'HARMONY: PATCHALL FAILED - refusing to report a RESULT'
    $harmonyBad | ForEach-Object { $_.Line } | Select-Object -First 3
    Exit-GameLease $lease
    exit 3
}
Exit-GameLease $lease
exit $qaExit
