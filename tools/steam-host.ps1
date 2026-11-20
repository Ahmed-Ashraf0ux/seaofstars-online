# Starts one game copy minimized (host by default) and prints the lobby id it created.
# Used directly for manual runs and by tools\run-lab.ps1 for the full lab.
#
#   powershell -ExecutionPolicy Bypass -File tools\steam-host.ps1                 # real Steam, friends-only
#   powershell -ExecutionPolicy Bypass -File tools\steam-host.ps1 -PublicLobby    # public control arm
#   powershell -ExecutionPolicy Bypass -File tools\steam-host.ps1 -Transport mock # mock, lobby MOCK1
#   powershell -ExecutionPolicy Bypass -File tools\steam-host.ps1 -Stop           # kill game copies
#
# The shipping default is a friends-only lobby: SOSO_LOBBY_PUBLIC is left unset unless -PublicLobby
# is passed. Output is one line: LOBBY_ID=<id>. The id always comes from the plugin log of the copy
# just started (stale endpoint.txt / previous log are deleted first); it is never read from an old
# run. No window is ever raised: the copy starts with -WindowStyle Minimized and SOSO_TEST_WINDOW=1.
param(
    [string]$GameDir = 'D:\sos-game',
    [ValidateSet('real', 'mock', 'steam')][string]$Transport = 'real',
    [string]$Lobby = 'MOCK1',
    [int]$Slot = 1,
    [int]$PlayerIndex = 0,
    [int]$WaitSeconds = 120,
    [switch]$ScriptMove,
    [switch]$PublicLobby,
    [switch]$Stop,
    [switch]$NoKill
)
$ErrorActionPreference = 'Stop'
if ($Transport -eq 'steam') { $Transport = 'real' }

$log = Join-Path $GameDir 'BepInEx\config\seaofstars-online\plugin.log'
$endpoint = Join-Path $GameDir 'BepInEx\config\seaofstars-online\endpoint.txt'

if ($Stop) {
    Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
    'stopped'
    return
}

$exe = Join-Path $GameDir 'SeaOfStars.exe'
if (-not (Test-Path $exe)) { throw "SeaOfStars.exe not found in $GameDir" }

if (-not $NoKill) {
    Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 2
}

# The plugin truncates plugin.log on start; delete both files here too so a previous run's lobby
# id can never be mistaken for this one.
if (Test-Path $log) { Remove-Item $log -Force -ErrorAction SilentlyContinue }
if (Test-Path $endpoint) { Remove-Item $endpoint -Force -ErrorAction SilentlyContinue }

$envVars = [ordered]@{
    SOSO_HOST         = '1'
    SOSO_TEST_WINDOW  = '1'
    SOSO_LOAD_SLOT    = '0'
    SOSO_NO_OVERLAY   = '1'
    SOSO_PLAYER_INDEX = "$PlayerIndex"
}
if ($ScriptMove) { $envVars.SOSO_SCRIPT_MOVE = '1' }
if ($Transport -eq 'real') {
    # Unset is the shipping path (friends-only). Only the explicit control arm sets public.
    if ($PublicLobby) { $envVars.SOSO_LOBBY_PUBLIC = '1' }
    else { Remove-Item Env:SOSO_LOBBY_PUBLIC -ErrorAction SilentlyContinue }
    Remove-Item Env:SOSO_TRANSPORT -ErrorAction SilentlyContinue
    Remove-Item Env:SOSO_SLOT -ErrorAction SilentlyContinue
} else {
    $envVars.SOSO_TRANSPORT = 'mock'
    $envVars.SOSO_SLOT = "$Slot"
}

Remove-Item Env:SOSO_JOIN -ErrorAction SilentlyContinue
foreach ($key in $envVars.Keys) { Set-Item -Path ("env:" + $key) -Value $envVars[$key] }
$p = Start-Process -FilePath $exe -WorkingDirectory $GameDir `
    -ArgumentList '-screen-fullscreen', '0', '-screen-width', '1024', '-screen-height', '576' `
    -WindowStyle Minimized -PassThru
foreach ($key in $envVars.Keys) { Remove-Item -Path ("env:" + $key) -ErrorAction SilentlyContinue }

Write-Host "host pid=$($p.Id) mode=$Transport minimized"

# Unity can re-show the window while loading. Minimize only (SW_MINIMIZE): no restore, no focus.
try {
    Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class LabWindow {
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
}
"@
} catch { }
$minUntil = (Get-Date).AddSeconds(15)
function Keep-Minimized {
    if ((Get-Date) -ge $minUntil) { return }
    try {
        $p.Refresh()
        if (-not $p.HasExited -and $p.MainWindowHandle -ne [IntPtr]::Zero) {
            [LabWindow]::ShowWindow($p.MainWindowHandle, 6) | Out-Null
        }
    } catch { }
}

if ($Transport -eq 'mock') {
    # MockTransport creates MOCK<slot> synchronously on the first host call; the guests' Join
    # waits for that file, so there is nothing to poll for. Still catch an immediate crash.
    for ($i = 0; $i -lt 5; $i++) { Keep-Minimized; Start-Sleep -Seconds 1 }
    if ($p.HasExited) { throw "host exited early (code $($p.ExitCode)); check $log" }
    "LOBBY_ID=$Lobby"
    return
}

$deadline = (Get-Date).AddSeconds($WaitSeconds)
$lobby = $null
while ((Get-Date) -lt $deadline) {
    Keep-Minimized
    Start-Sleep -Seconds 2
    if ($p.HasExited) { throw "host exited early (code $($p.ExitCode)); check $log" }
    if (-not (Test-Path $log)) { continue }
    $text = ''
    try {
        $fs = [System.IO.File]::Open($log, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        try { $text = (New-Object System.IO.StreamReader($fs)).ReadToEnd() } finally { $fs.Dispose() }
    } catch { continue }
    $m = [regex]::Match($text, 'steam: lobby created (\d+)')
    if ($m.Success) {
        # Prefer the last creation: a retry may have produced a second lobby.
        $all = [regex]::Matches($text, 'steam: lobby created (\d+)')
        $lobby = $all[$all.Count - 1].Groups[1].Value
        break
    }
    $status = [regex]::Match($text, 'transport: (.+)')
    if ($status.Success) { Write-Host ("status: " + $status.Groups[1].Value) }
}
if (-not $lobby) { throw "no lobby id appeared within ${WaitSeconds}s; check $(Join-Path $GameDir 'BepInEx\config\seaofstars-online\plugin.log')" }

"LOBBY_ID=$lobby"
