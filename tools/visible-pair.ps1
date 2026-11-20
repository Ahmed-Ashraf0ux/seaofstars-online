# Visible two-client pair for a human session: no scripted input, no headless flags, windows side by side.
#   powershell -ExecutionPolicy Bypass -File tools\visible-pair.ps1
# Serves the crafted chest save as slot 0 (both copies share LocalLow), backs up the player's saves first,
# prints the restore path, and leaves both games running. It does NOT take the game lease: the owner is
# driving, so a second launch is their call; the lease stays untouched until told to release.
param(
    [string]$HostDir  = 'D:\sos-game',
    [string]$GuestDir = 'D:\sos-game2',
    [string]$Save     = 'D:\seaofstars-online\local\save-lab\slot0-chest.sos'
)

$ErrorActionPreference = 'Continue'
$saves = Join-Path $env:USERPROFILE 'AppData\LocalLow\Sabotage Studio\Sea of Stars'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backup = Join-Path 'D:\seaofstars-online\local' "save-backup-visible-$stamp"
$hostLog  = Join-Path $HostDir  'BepInEx\config\seaofstars-online\plugin.log'
$guestLog = Join-Path $GuestDir 'BepInEx\config\seaofstars-online\plugin.log'

New-Item -ItemType Directory -Force $backup | Out-Null
Copy-Item (Join-Path $saves '*') $backup -Recurse -Force
Write-Host "saves backed up to $backup"
Get-FileHash (Join-Path $saves '*.sos') | Select-Object @{n='file';e={Split-Path $_.Path -Leaf}}, Hash | Format-Table -AutoSize

if (-not (Test-Path $Save)) { Write-Host "crafted save missing: $Save"; exit 2 }
Copy-Item $Save (Join-Path $saves 'SOS_SaveSlot0.sos') -Force
Write-Host "served $(Split-Path $Save -Leaf) as slot 0"

function Start-Copy($dir, $slot, [hashtable]$extra) {
    $envs = @{ SOSO_TRANSPORT = 'mock'; SOSO_SLOT = "$slot"; SOSO_TEST_WINDOW = '1'; SOSO_LOAD_SLOT = '0' }
    foreach ($k in $extra.Keys) { $envs[$k] = $extra[$k] }
    foreach ($k in $envs.Keys) { Set-Item -Path ("env:" + $k) -Value ([string]$envs[$k]) }
    $p = Start-Process -FilePath (Join-Path $dir 'SeaOfStars.exe') -WorkingDirectory $dir `
        -ArgumentList '-screen-fullscreen', '0', '-screen-width', '1024', '-screen-height', '576' `
        -WindowStyle Normal -PassThru
    foreach ($k in $envs.Keys) { Remove-Item -Path ("env:" + $k) -ErrorAction SilentlyContinue }
    return $p
}

Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class VisWin {
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int hh, bool repaint);
}
"@

Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
Remove-Item $hostLog, $guestLog -Force -ErrorAction SilentlyContinue

$h = Start-Copy $HostDir 1 @{ SOSO_HOST = '1'
    SOSO_UI_PROBE = '1' }   # ui: lines only; no submit, no scripted input
Start-Sleep -Seconds 6
$g = Start-Copy $GuestDir 2 @{ SOSO_JOIN = 'MOCK1' }

# Wait until both are in a level, then place the windows and report identity.
$deadline = (Get-Date).AddSeconds(150)
$hostIn = $false
$guestIn = $false
while ((Get-Date) -lt $deadline -and -not ($hostIn -and $guestIn)) {
    Start-Sleep -Seconds 2
    $hostIn  = (Test-Path $hostLog)  -and (Select-String -Path $hostLog  -Pattern "coop: entered map" -Quiet)
    $guestIn = (Test-Path $guestLog) -and (Select-String -Path $guestLog -Pattern "coop: entered map" -Quiet)

    foreach ($proc in @($h, $g)) {
        if ($proc -and -not $proc.HasExited) { $proc.Refresh() }
    }
    if ($h -and -not $h.HasExited -and $h.MainWindowHandle -ne 0) { [void][VisWin]::MoveWindow($h.MainWindowHandle, 0, 0, 1024, 576, $true) }
    if ($g -and -not $g.HasExited -and $g.MainWindowHandle -ne 0) { [void][VisWin]::MoveWindow($g.MainWindowHandle, 1030, 0, 1024, 576, $true) }
}

foreach ($pair in @(@('host', $h), @('guest', $g))) {
    $name = $pair[0]; $proc = $pair[1]
    if ($proc -and -not $proc.HasExited) {
        $proc.Refresh()
        Write-Host ("{0}: pid={1} title='{2}'" -f $name, $proc.Id, $proc.MainWindowTitle)
    } else {
        Write-Host ("{0}: NOT RUNNING" -f $name)
    }
}
Write-Host ("host in level: {0}  guest in level: {1}" -f $hostIn, $guestIn)
Write-Host "windows placed: host 0,0 1024x576; guest 1030,0 1024x576 (drag if Windows ignored it)"
Write-Host "logs: $hostLog  |  $guestLog"
Write-Host "restore saves afterwards: Copy-Item `"$backup\*`" `"$saves`" -Recurse -Force"
Write-Host "no lease was taken; both copies left running."
