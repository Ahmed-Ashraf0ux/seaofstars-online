# Gate C: real-Steam movement, one direction per run. Elevated (Hyper-V + PowerShell Direct).
#   powershell -File tools\gate-c.ps1 -Mover guest
#   powershell -File tools\gate-c.ps1 -Mover host
# Artefacts: local\qa\C2-<mover>-<stamp>.{qa.out,host.log,guest.log,run.log,lobby.txt} (C-* with -PublicLobby)
param(
    [ValidateSet('guest','host')][string]$Mover = 'guest',
    [string]$Vm = 'SOS-CoOp-Peer',
    [string]$VmUser = 'coop',
    [string]$VmPassword = 'CoopLab!2026',
    [string]$VmGameDir = 'C:\SOSGame',
    [string]$HostDir = 'D:\sos-game',
    [string]$Repo = 'D:\seaofstars-online',
    [string]$SteamDir = 'C:\Program Files (x86)\Steam',
    [string]$VmSteamDir = 'C:\Program Files (x86)\Steam',
    [int]$SettleSeconds = 110,
    [switch]$DebugEncounter,
    [switch]$PublicLobby,
    [switch]$SaveTransfer,
    [switch]$VmRunning,
    [switch]$StopVmAfterGateC,
    [switch]$DryRunStopVm
)

. (Join-Path $PSScriptRoot 'game-lease.ps1')
$leaseBuild = ''
try { $leaseBuild = (& git -C (Split-Path $PSScriptRoot -Parent) rev-parse --short HEAD 2>$null) } catch { }
$lease = Enter-GameLease -Holder 'gate-c.ps1' -Build $leaseBuild
if (-not $lease) { exit 2 }

$ErrorActionPreference = 'Continue'
Import-Module Hyper-V
# single instance: two concurrent Gate C runs fight over the VM, the lobby and the host game
$lock = Join-Path 'D:\seaofstars-online\local' 'gate-c.lock'
if (Test-Path $lock) {
    $age = (Get-Date) - (Get-Item $lock).LastWriteTime
    if ($age.TotalMinutes -lt 15) { Write-Host "gate-c already running (lock age $([int]$age.TotalMinutes)m)"; exit 2 }
}
Set-Content -Path $lock -Value (Get-Date -Format o)
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$layer = if ($PublicLobby) { 'C' } else { 'C2' }

# --- screenshots for every visible run -------------------------------------------------------
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public struct CapRect { public int L, T, R, B; }
public static class CapWin { [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out CapRect r); }
"@
$evidence = Join-Path 'D:\seaofstars-online\local' 'evidence\visible'
New-Item -ItemType Directory -Force $evidence | Out-Null
function Capture-Phase([string]$phase) {
    $p = Get-Process SeaOfStars -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    if (-not $p) { Say "capture ${phase}: no host window"; return }
    try {
        $r = New-Object CapRect
        [void][CapWin]::GetWindowRect($p.MainWindowHandle, [ref]$r)
        $w = [Math]::Max(1, $r.R - $r.L); $h = [Math]::Max(1, $r.B - $r.T)
        $bmp = New-Object System.Drawing.Bitmap $w, $h
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($r.L, $r.T, 0, 0, $bmp.Size)
        $path = Join-Path $evidence "$label-$stamp-$phase-host.png"
        $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        $g.Dispose(); $bmp.Dispose()
        Say "capture: $path"
    } catch { Say "capture $phase failed: $($_.Exception.Message)" }

    try {
        $guestB64 = Guest {
            Add-Type -AssemblyName System.Drawing
            Add-Type -AssemblyName System.Windows.Forms
            $b = [System.Windows.Forms.SystemInformation]::VirtualScreen
            $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
            $g = [System.Drawing.Graphics]::FromImage($bmp)
            $g.CopyFromScreen($b.Left, $b.Top, 0, 0, $bmp.Size)
            $ms = New-Object System.IO.MemoryStream
            $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
            [Convert]::ToBase64String($ms.ToArray())
        }
        if ($guestB64) {
            $path = Join-Path $evidence "$label-$stamp-$phase-guest.png"
            [IO.File]::WriteAllBytes($path, [Convert]::FromBase64String($guestB64))
            Say "capture: $path"
        } else { Say "capture ${phase}: guest returned no image" }
    } catch { Say "guest capture $phase failed: $($_.Exception.Message)" }
}

$label = "$layer-$Mover"
$requestedType = if ($PublicLobby) { 'public' } else { 'friends-only' }
$qaDir = Join-Path $Repo 'local\qa'
New-Item -ItemType Directory -Force -Path $qaDir | Out-Null
$runLog = Join-Path $qaDir "$label-$stamp.run.log"
function Say([string]$m) { $l = "$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $runLog -Value $l; Write-Host $l }
Set-Content -Path $runLog -Value "gate C mover=$Mover $(Get-Date -Format o)"

# Stop the lab VM on request and clear the flag so mock gates are not refused. Factored out so
# -DryRunStopVm can exercise the exact branch without launching a game: the guest load hang makes
# a game-backed proof unavailable, and this branch is lab tooling, not a mod claim.
function Stop-LabVm {
    if (-not $StopVmAfterGateC) { return }
    try { Stop-VM -Name $Vm -Force -ErrorAction Stop; Say 'vm stopped' } catch { Say "vm stop failed: $($_.Exception.Message)" }
    Remove-Item 'D:\seaofstars-online\local\vm-running.flag' -Force -ErrorAction SilentlyContinue
}
if ($DryRunStopVm) {
    $flag = 'D:\seaofstars-online\local\vm-running.flag'
    Set-Content -Path $flag -Value (Get-Date -Format o)
    Say 'dry-run: synthetic vm-running.flag written'
    Stop-LabVm
    Say "dry-run: vm-running.flag present=$([bool](Test-Path $flag))"
    Exit-GameLease $lease
    Remove-Item $lock -Force -ErrorAction SilentlyContinue
    exit 0
}

# --- lobby evidence helpers -------------------------------------------------------------------
# The mod logs a *result* only when it is not success: 'lobby created <id>' / 'joined lobby ...'
# imply EResult 1, and the numeric forms appear only on failure. The polling fallback in
# SteamTransport also logs 'Create call ... failed' / 'Join call ... failed' *after* a successful
# callback path, so a success line always wins over a call-failed line (see docs\lobby-friends.md).
function Last-Match([string]$path, [string]$pattern) {
    if (-not (Test-Path $path)) { return $null }
    $hit = Select-String -Path $path -Pattern $pattern -ErrorAction SilentlyContinue | Select-Object -Last 1
    if (-not $hit) { return $null }
    return $hit.Matches[0]
}

function Get-EResultName([int]$n) {
    switch ($n) {
        1 { return 'k_EResultOK' }
        2 { return 'k_EResultFail' }
        3 { return 'k_EResultNoConnection' }
        15 { return 'k_EResultAccessDenied' }
        16 { return 'k_EResultTimeout' }
        20 { return 'k_EResultServiceUnavailable' }
        25 { return 'k_EResultLimitExceeded' }
        default { return "EResult $n" }
    }
}

function Get-EnterResponseName([int]$n) {
    switch ($n) {
        1 { return 'k_EChatRoomEnterResponseSuccess' }
        2 { return 'k_EChatRoomEnterResponseDoesntExist' }
        3 { return 'k_EChatRoomEnterResponseNotAllowed' }
        4 { return 'k_EChatRoomEnterResponseFull' }
        5 { return 'k_EChatRoomEnterResponseError' }
        6 { return 'k_EChatRoomEnterResponseBanned' }
        7 { return 'k_EChatRoomEnterResponseLimited' }
        8 { return 'k_EChatRoomEnterResponseClanDisabled' }
        9 { return 'k_EChatRoomEnterResponseCommunityBan' }
        10 { return 'k_EChatRoomEnterResponseMemberBlockedYou' }
        11 { return 'k_EChatRoomEnterResponseYouBlockedMember' }
        15 { return 'k_EChatRoomEnterResponseRatelimitExceeded' }
        default { return "response $n" }
    }
}

function Get-CreateFacts([string]$log) {
    $facts = @()
    $typeM = Last-Match $log 'steam: creating lobby type=(\S+)'
    $okM = Last-Match $log 'steam: lobby created (\d+)'
    $failM = Last-Match $log 'steam: lobby create returned result (\d+)'
    $callM = Last-Match $log 'steam: Create call \d+ failed'
    $personaM = Last-Match $log 'steam: persona state=(\d+)'
    if ($typeM) { $facts += "lobby.created.type=$($typeM.Groups[1].Value) (source: plugin 'steam: creating lobby type=')" }
    else { $facts += "lobby.created.type=not-logged (no 'steam: creating lobby type=' line)" }
    if ($okM) { $facts += "lobby.created.EResult=1 (k_EResultOK; success line 'steam: lobby created $($okM.Groups[1].Value)'; the mod logs only non-1 results)" }
    elseif ($failM) { $n = [int]$failM.Groups[1].Value; $facts += "lobby.created.EResult=$n ($(Get-EResultName $n))" }
    elseif ($callM) { $facts += 'lobby.created.EResult=call failed (no EResult reported)' }
    else { $facts += 'lobby.created.EResult=unknown (no LobbyCreated evidence)' }
    if ($personaM) { $facts += "presence.host.mod=state=$($personaM.Groups[1].Value) (source: plugin GetPersonaState at Host(); 7=invisible)" }
    else { $facts += 'presence.host.mod=not-logged (the mod logs persona only in Host())' }
    return $facts
}

# Presence at launch for either side, from Steam's own files (read-only, no game process). The
# plugin calls GetPersonaState() only in Host(), so a joining guest has no persona line; its value
# therefore comes from the client's persisted selection, not from the Steam API. The account id is
# the running client's ActiveUser when readable, else the MostRecent/AutoLogin entry.
$presenceScript = {
    param([string]$SteamDir)
    try {
        $login = Join-Path $SteamDir 'config\loginusers.vdf'
        if (-not (Test-Path $login)) { return "unavailable (no loginusers.vdf under $SteamDir)" }
        $text = Get-Content $login -Raw
        $users = [regex]::Matches($text, '"(\d{17})"\s*\{(?<body>[^}]*)\}')
        $sid = $null; $account = 'unknown'; $persona = 'unknown'; $offline = 'unknown'
        if ($users.Count -gt 0) {
            $pick = $null
            foreach ($u in $users) { if ($u.Groups['body'].Value -match '"MostRecent"\s+"1"') { $pick = $u; break } }
            if (-not $pick) { foreach ($u in $users) { if ($u.Groups['body'].Value -match '"AutoLogin"\s+"1"') { $pick = $u; break } } }
            if (-not $pick) { $pick = $users[0] }
            $sid = $pick.Groups[1].Value
            $body = $pick.Groups['body'].Value
            if ($body -match '"AccountName"\s+"([^"]*)"') { $account = $Matches[1] }
            if ($body -match '"PersonaName"\s+"([^"]*)"') { $persona = $Matches[1] }
            if ($body -match '"WantsOfflineMode"\s+"(\d)"') { $offline = $Matches[1] }
        }
        $base = [long]76561197960265728
        $accountId = if ($sid) { [long]$sid - $base } else { $null }
        $active = $null
        try { $active = (Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam\ActiveProcess' -ErrorAction Stop).ActiveUser } catch { }
        if ($active -and [long]$active -gt 0) { $accountId = [long]$active }
        $state = 'unknown'; $source = 'steam-config:no localconfig'
        if ($accountId) {
            $cfg = Join-Path $SteamDir ("userdata\" + $accountId + '\config\localconfig.vdf')
            if (Test-Path $cfg) {
                $cfgText = Get-Content $cfg -Raw
                if ($cfgText -match 'FriendStoreLocalPrefs_\d+"[^\r\n]*?ePersonaState\\":(\d+)') {
                    $state = $Matches[1]; $source = 'steam-config:FriendStoreLocalPrefs'
                } elseif ($cfgText -match 'PersonaStateDesired"?\s+"?(\d+)') {
                    $state = $Matches[1]; $source = 'steam-config:PersonaStateDesired'
                } else { $source = 'steam-config:no ePersonaState' }
            }
        }
        $sid64 = if ($accountId) { $accountId + $base } else { 'unknown' }
        $activeText = if ($active) { $active } else { 'n/a' }
        return "account=$account persona='$persona' steamid64=$sid64 state=$state (source=$source; 7=invisible) wantsOffline=$offline activeUser=$activeText"
    } catch {
        return ("unavailable (" + $_.Exception.Message + ")")
    }
}

$cred = New-Object System.Management.Automation.PSCredential($VmUser, (ConvertTo-SecureString $VmPassword -AsPlainText -Force))
function Guest([scriptblock]$block, [object[]]$a = @()) {
    Invoke-Command -VMName $Vm -Credential $cred -ScriptBlock $block -ArgumentList $a -ErrorAction Stop
}
function PushFile([string]$local, [string]$remote) {
    $bytes = [System.IO.File]::ReadAllBytes($local)
    $chunk = 256KB
    $total = [int][math]::Ceiling($bytes.Length / $chunk)
    Guest { param($p) New-Item -ItemType Directory -Force -Path (Split-Path $p) | Out-Null; if (Test-Path $p) { Remove-Item $p -Force } } @($remote) | Out-Null
    for ($i = 0; $i -lt $total; $i++) {
        $off = $i * $chunk; $len = [math]::Min($chunk, $bytes.Length - $off)
        $b64 = [Convert]::ToBase64String($bytes, $off, $len)
        Guest { param($p, $d) $raw = [Convert]::FromBase64String($d); $fs = [System.IO.File]::Open($p, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write); try { $fs.Write($raw, 0, $raw.Length) } finally { $fs.Dispose() } } @($remote, $b64) | Out-Null
    }
    $size = Guest { param($p) (Get-Item $p).Length } @($remote)
    Say "pushed $remote size=$size local=$($bytes.Length) match=$($size -eq $bytes.Length)"
}

# 1. VM up (the flag makes mock gates refuse while the guest Steam client is alive)
Set-Content -Path (Join-Path 'D:\seaofstars-online\local' 'vm-running.flag') -Value (Get-Date -Format o)
if (-not $VmRunning) {
    if ((Get-VM -Name $Vm).State -ne 'Running') { Start-VM -Name $Vm | Out-Null }
} else {
    Say 'VM assumed running (-VmRunning): skipping Get-VM/Start-VM (needs elevation)'
}
$deadline = (Get-Date).AddMinutes(6)
while ((Get-Date) -lt $deadline) {
    try { $h = Guest { $env:COMPUTERNAME }; Say "guest up: $h"; break } catch { Start-Sleep -Seconds 10 }
}
if (-not $h) { Say 'guest unreachable'; exit 1 }

# 2. current plugin into the guest (protocol v2), then prove it took from the log later
try { Guest { Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force } | Out-Null; Say 'guest game stopped for deploy' } catch { }
Start-Sleep -Seconds 2
# Clear the guest log at deploy, mirroring the host log: the save-transfer loop reads this file
# live, and an uncleared one let a previous session's 'save: applied' match (run 2026-11-21 115610).
try {
    $cleared = Guest { param($p) if (Test-Path $p) { Remove-Item $p -Force -ErrorAction SilentlyContinue; if (Test-Path $p) { 'still present' } else { 'cleared' } } else { 'absent' } } @("$VmGameDir\BepInEx\config\seaofstars-online\plugin.log")
    Say "guest log at deploy: $cleared (detector cannot match a previous session)"
} catch { Say "guest log clear failed: $($_.Exception.Message)" }
PushFile (Join-Path $HostDir 'BepInEx\plugins\SeaOfStarsOnline\SeaOfStarsOnline.dll') "$VmGameDir\BepInEx\plugins\SeaOfStarsOnline\SeaOfStarsOnline.dll"
PushFile (Join-Path $HostDir 'BepInEx\plugins\SeaOfStarsOnline\native\steam_api64.dll') "$VmGameDir\BepInEx\plugins\SeaOfStarsOnline\native\steam_api64.dll"

# 3. Steam in the guest
$steam = Guest { (Get-Process -Name steam -ErrorAction SilentlyContinue) -ne $null }
if (-not $steam) {
    Say 'starting Steam in the guest'
    Guest { & schtasks /Delete /TN SOSSteam /F 2>&1 | Out-Null; & schtasks /Create /TN SOSSteam /TR "C:\Program Files (x86)\Steam\steam.exe" /SC ONCE /ST 23:59 /RU "$env:COMPUTERNAME\coop" /IT /F 2>&1 | Out-Null; & schtasks /Run /TN SOSSteam 2>&1 | Out-Null; Start-Sleep -Seconds 25; (Get-Process -Name steam -ErrorAction SilentlyContinue) -ne $null } | ForEach-Object { Say "steam running: $_" }
}
$login = Guest { $v = 'C:\Program Files (x86)\Steam\config\loginusers.vdf'; if (Test-Path $v) { ((Get-Content $v | Select-String 'AccountName' | Select-Object -First 1).Line.Trim()) } else { 'none' } }
Say "guest steam loginusers first block: $login"

# 3b. presence at launch, both accounts. Read-only Steam files; nothing is launched.
$hostSteam = (Get-Process -Name steam -ErrorAction SilentlyContinue) -ne $null
Say "host steam running: $hostSteam"
$hostPresence = & $presenceScript $SteamDir
Say "presence host at launch: $hostPresence"
try { $guestPresence = Guest $presenceScript @($VmSteamDir) } catch { $guestPresence = "unavailable (" + $_.Exception.Message + ")" }
Say "presence guest at launch: $guestPresence"

# 4. host game, minimized
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
$hostLog = Join-Path $HostDir 'BepInEx\config\seaofstars-online\plugin.log'
if (Test-Path $hostLog) { Remove-Item $hostLog -Force }
$env:SOSO_TEST_WINDOW='1'; $env:SOSO_LOAD_SLOT='0'; $env:SOSO_HOST='1'; $env:SOSO_NO_OVERLAY='1'
if ($PublicLobby) { $env:SOSO_LOBBY_PUBLIC='1' } else { Remove-Item Env:SOSO_LOBBY_PUBLIC -ErrorAction SilentlyContinue }
$hostLobbyPublic = if (Test-Path Env:SOSO_LOBBY_PUBLIC) { $env:SOSO_LOBBY_PUBLIC } else { 'unset' }
Say "env host SOSO_LOBBY_PUBLIC=$hostLobbyPublic requested_type=$requestedType"
if ($Mover -eq 'host') { $env:SOSO_SCRIPT_MOVE='1' } else { Remove-Item Env:SOSO_SCRIPT_MOVE -ErrorAction SilentlyContinue }
if ($DebugEncounter) { $env:SOSO_DEBUG_ENCOUNTER='1'; Say 'debug encounter forced on the host' } else { Remove-Item Env:SOSO_DEBUG_ENCOUNTER -ErrorAction SilentlyContinue }
$p = Start-Process -FilePath (Join-Path $HostDir 'SeaOfStars.exe') -WorkingDirectory $HostDir -ArgumentList '-screen-fullscreen','0','-screen-width','1024','-screen-height','576' -WindowStyle Normal -PassThru
$lobby = $null
$deadline = (Get-Date).AddSeconds(120)
while ((Get-Date) -lt $deadline -and -not $lobby) {
    Start-Sleep -Seconds 2
    if (Test-Path $hostLog) {
        $m = Select-String -Path $hostLog -Pattern 'steam: lobby created (\d+)' | Select-Object -Last 1
        if ($m) { $lobby = $m.Matches[0].Groups[1].Value }
    }
}
if (-not $lobby) {
    # Keep the creation evidence even when there is no id: this is exactly the run you diagnose.
    $early = @()
    $early += "gate C lobby evidence $stamp mover=$Mover"
    $early += "requested_type=$requestedType (source: -PublicLobby switch $(if ($PublicLobby) { 'present' } else { 'absent' }))"
    $early += "env.SOSO_LOBBY_PUBLIC.host=$hostLobbyPublic"
    $early += "presence.host.at_launch=$hostPresence"
    $early += "presence.guest.at_launch=$guestPresence"
    $early += "steam.running.host=$hostSteam steam.running.guest=$steam"
    $early += (Get-CreateFacts $hostLog)
    $early += 'join.result=not attempted (the host never produced a lobby id)'
    Set-Content -Path (Join-Path $qaDir "$label-$stamp.lobby.txt") -Value $early -Encoding UTF8
    foreach ($line in $early) { Say "evidence: $line" }
    Say 'no lobby id'
    Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
    exit 1
}
$typeM = Last-Match $hostLog 'steam: creating lobby type=(\S+)'
$loggedType = if ($typeM) { $typeM.Groups[1].Value } else { 'not-logged' }
Say "lobby=$lobby requested_type=$requestedType logged_type=$loggedType"
if ($typeM -and $loggedType -ne $requestedType) { Say "WARNING: the mod requested '$loggedType' but the gate asked for '$requestedType'" }

# 4b. Save transfer: guest stays at the title screen and requests the host's save; the VM has its own
# LocalLow, so "the guest wrote nothing" is measurable. Manifests are taken around the run.
$saveManifestBefore = $null
$saveManifestAfter = $null
$vmSaves = 'C:\Users\coop\AppData\LocalLow\Sabotage Studio\Sea of Stars'
if ($SaveTransfer) {
    $manifestScript = {
        param($dir)
        if (-not (Test-Path $dir)) { return '' }
        Get-ChildItem $dir -Filter *.sos | Sort-Object Name | ForEach-Object {
            '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm MD5).Hash.ToLower(), $_.Name
        }
    }
    $saveManifestBefore = (Guest $manifestScript @($vmSaves)) -join "`n"
    Say "guest saves before: $((($saveManifestBefore -split "`n") | Where-Object { $_ }).Count) files"
}

# 4c. same save on both machines: the guest must load the host's slot 0, or the two end up in
# different levels (found 2026-11-21: the VM loaded its own ArchivistRoom save while the host was in
# Mooncradle). Push the host's slot 0 and index into the VM before launching the guest.
if (-not $SaveTransfer) {
    $hostSaves = Join-Path $env:USERPROFILE 'AppData\LocalLow\Sabotage Studio\Sea of Stars'
    $vmSavesDir = 'C:\Users\coop\AppData\LocalLow\Sabotage Studio\Sea of Stars'
    foreach ($f in @('SOS_SaveSlot0.sos', 'SOS_SaveDataIndex.sos')) {
        $src = Join-Path $hostSaves $f
        if (Test-Path $src) {
            try { PushFile $src (Join-Path $vmSavesDir $f); Say "pushed $f to the guest" }
            catch { Say "push $f failed: $($_.Exception.Message)" }
        }
    }
}

# 5. guest game, minimized
$moverFlag = if ($Mover -eq 'guest') { 1 } else { 0 }
$bat = @"
@echo off
set SOSO_JOIN=$lobby
set SOSO_LOBBY_PUBLIC=
set SOSO_LOAD_SLOT=$(if ($SaveTransfer) { '' } else { '0' })
set SOSO_TEST_WINDOW=1
set SOSO_PLAYER_INDEX=1
set SOSO_SCRIPT_MOVE=$moverFlag
start "" "$VmGameDir\SeaOfStars.exe" -screen-fullscreen 0 -screen-width 1024 -screen-height 576
"@
Guest { param($b) Set-Content -Path 'C:\SOSGame\gate-c.cmd' -Value $b -Encoding ASCII } @($bat) | Out-Null
Guest { & schtasks /Delete /TN SOSGateC /F 2>&1 | Out-Null; & schtasks /Create /TN SOSGateC /TR "C:\SOSGame\gate-c.cmd" /SC ONCE /ST 23:59 /RU "$env:COMPUTERNAME\coop" /IT /F 2>&1 | Out-Null; & schtasks /Run /TN SOSGateC 2>&1 | Out-Null; 'guest game started' } | ForEach-Object { Say $_ }

# 5a. Save transfer: guest at TitleScreen asks the host for its save. Wait for send+applied, then
# capture the VM save manifest after the run and judge with qa-save.py.
if ($SaveTransfer) {
    $guestPlugin = "$VmGameDir\BepInEx\config\seaofstars-online\plugin.log"
    $deadline = (Get-Date).AddSeconds(300)
    $sent = $false
    $applied = $false
    $prevGLen = 0
    while ((Get-Date) -lt $deadline -and -not ($sent -and $applied)) {
        Start-Sleep -Seconds 10
        $hTail = if (Test-Path $hostLog) { (Get-Content $hostLog -Tail 200) -join "`n" } else { '' }
        $gInfo = $null
        try { $gInfo = Guest { param($p) if (Test-Path $p) { [pscustomobject]@{ Len = (Get-Item $p).Length; Tail = ((Get-Content $p -Tail 200) -join "`n") } } else { [pscustomobject]@{ Len = [long]0; Tail = '' } } } @($guestPlugin) } catch { $gInfo = $null }
        $gTail = if ($gInfo) { [string]$gInfo.Tail } else { '' }
        $gLen = if ($gInfo) { [long]$gInfo.Len } else { 0 }
        $gDelta = $gLen - $prevGLen
        $prevGLen = $gLen
        # What SaveTransfer.Tick gates the request on: SaveWire.IsTitleScene(_sceneName), i.e.
        # scene -eq 'TitleScreen'. Print it each tick so a run that never requests says why, and
        # print the log growth so a silent guest (process alive, plugin not ticking) is visible.
        $sceneMatches = [regex]::Matches($gTail, "scene='([^']+)'")
        $guestScene = if ($sceneMatches.Count -gt 0) { $sceneMatches[$sceneMatches.Count - 1].Groups[1].Value } else { 'unknown' }
        $titlePred = ($guestScene -eq 'TitleScreen')
        # Latch: the tail is a sliding window, so a true must not be overwritten by a later false.
        if ($hTail -match 'save: send') { $sent = $true }
        if ($gTail -match 'save: applied') { $applied = $true }
        Say "save-transfer: sent=$sent applied=$applied guestScene='$guestScene' titleScreen=$titlePred guestLogDelta=$gDelta"
        if ($applied) {
            # The final story state is compared after convergence, not at the instant of apply:
            # wait for the host's next story snapshot (it carries the blackboard the save shipped).
            $beforeCount = ([regex]::Matches($hTail, 'story: snapshot send')).Count
            $settleDeadline = (Get-Date).AddSeconds(20)
            while ((Get-Date) -lt $settleDeadline) {
                Start-Sleep -Seconds 2
                $hNow = if (Test-Path $hostLog) { (Get-Content $hostLog -Tail 200) -join "`n" } else { '' }
                $nowCount = ([regex]::Matches($hNow, 'story: snapshot send')).Count
                if ($nowCount -gt $beforeCount) { Say 'story settle: host snapshot advanced'; break }
            }
        }
    }

    $manifestScript = {
        param($dir)
        if (-not (Test-Path $dir)) { return '' }
        Get-ChildItem $dir -Filter *.sos | Sort-Object Name | ForEach-Object {
            '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm MD5).Hash.ToLower(), $_.Name
        }
    }
    $saveManifestAfter = (Guest $manifestScript @($vmSaves)) -join "`n"

    $dir = Join-Path $qaDir "gate-save-$stamp"
    New-Item -ItemType Directory -Force $dir | Out-Null
    Copy-Item $hostLog (Join-Path $dir 'host.log') -Force -ErrorAction SilentlyContinue
    try {
        $b64 = Guest { param($p) if (Test-Path $p) { [Convert]::ToBase64String([IO.File]::ReadAllBytes($p)) } else { '' } } @($guestPlugin)
        if ($b64) { [IO.File]::WriteAllBytes((Join-Path $dir 'guest.log'), [Convert]::FromBase64String($b64)) }
    } catch { Say "guest log pull failed: $($_.Exception.Message)" }

    $beforePath = Join-Path $dir 'saves-before.md5'
    $afterPath = Join-Path $dir 'saves-after.md5'
    Set-Content -Path $beforePath -Value $saveManifestBefore -Encoding ASCII
    Set-Content -Path $afterPath -Value $saveManifestAfter -Encoding ASCII

    $python = (Get-Command python -ErrorAction SilentlyContinue).Source
    $args = @('-I', (Join-Path $Repo 'tools\qa-save.py'),
        '--host', (Join-Path $dir 'host.log'),
        '--guest', (Join-Path $dir 'guest.log'),
        '--guest-saves-before', $beforePath,
        '--guest-saves-after', $afterPath,
        '--require-applied')
    $out = & $python @args 2>&1
    $out | ForEach-Object { Say "qa-save: $_" }
    Set-Content -Path (Join-Path $dir 'qa.out') -Value $out -Encoding UTF8
    Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
    # This branch exits before the shared step-8 teardown, so stop the guest and release the lab
    # here explicitly; otherwise the guest game, gate-c.lock and the lease outlive the gate.
    try {
        Guest { & schtasks /End /TN SOSGateC 2>&1 | Out-Null; Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force } | Out-Null
        Say 'guest game stopped'
    } catch { Say "guest stop failed: $($_.Exception.Message)" }
    Stop-LabVm
    Exit-GameLease $lease
    Remove-Item $lock -Force -ErrorAction SilentlyContinue
    exit ($LASTEXITCODE)
}

# 5b. wait for real gameplay on both sides instead of a fixed sleep: the VM renders through a
# software adapter, so its load can take minutes and a fixed sleep would test the loader, not sync.
$guestPluginLog = "$VmGameDir\BepInEx\config\seaofstars-online\plugin.log"
$deadline = (Get-Date).AddSeconds(420)
$guestReady = $false; $hostReady = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 15
    $tail = ''
    try { $tail = Guest { param($p) if (Test-Path $p) { (Get-Content $p -Tail 40) -join "`n" } else { '' } } @($guestPluginLog) } catch { $tail = '' }
    $guestReady = $tail -match 'sync: t='
    $hTail = if (Test-Path $hostLog) { (Get-Content $hostLog -Tail 20) -join "`n" } else { '' }
    $hostReady = $hTail -match 'remoteSlot=(?!none)'
    Say ("wait: guestGameplay=$guestReady hostBound=$hostReady")
    if ($guestReady -and $hostReady) { break }
}
if (-not $guestReady) {
    Say 'guest never reached gameplay; pulling its log now, before teardown'
    try {
        $earlyPath = Join-Path $VmGameDir 'BepInEx\config\seaofstars-online\plugin.log'
        $early = (Guest { param($p) if (Test-Path $p) { (Get-Content $p -Tail 30) -join "`n" } else { 'no guest plugin log' } } @($earlyPath))
        $earlyFiles = Join-Path 'D:\seaofstars-online\local\qa' "$label-$stamp.guest-early.log"
        Set-Content -Path $earlyFiles -Value $early -Encoding utf8
        Say "guest log (last 30 lines) saved to $earlyFiles"
        ($early -split "`n") | ForEach-Object { Say "guest: $_" }
    } catch { Say "early guest pull failed: $($_.Exception.Message)" }
}
Say "settling ${SettleSeconds}s for the walk window"
Capture-Phase 'ingame'
$half = [int]($SettleSeconds / 2)
Start-Sleep -Seconds $half
Capture-Phase 'walk-mid'
Start-Sleep -Seconds ($SettleSeconds - $half)
Capture-Phase 'walk-end'

# 6. collect logs
$guestLogPath = Join-Path $qaDir "$label-$stamp.guest.log"
$b64 = Guest { param($p) if (Test-Path $p) { [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($p)) } else { '' } } @("$VmGameDir\BepInEx\config\seaofstars-online\plugin.log")
if ($b64) { [System.IO.File]::WriteAllBytes($guestLogPath, [Convert]::FromBase64String($b64)); Say "guest log: $guestLogPath" } else { Say 'guest log missing' }
Copy-Item $hostLog (Join-Path $qaDir "$label-$stamp.host.log") -Force -ErrorAction SilentlyContinue

# 6b. per-run lobby evidence (no behaviour change): what was requested, what Steam reported, and
# what the peer actually did. Written before the QA assertion so a failing run still explains itself.
$joinAttempt = Last-Match $guestLogPath "auto: joining '([^']+)' from SOSO_JOIN"
$joined = Last-Match $guestLogPath 'steam: joined lobby (\d+), owner (\d+)'
$joinFailed = Last-Match $guestLogPath 'steam: lobby join failed \(response (\d+)\)'
$joinCallFailed = Last-Match $guestLogPath 'steam: Join call \d+ failed'
$joinStatus = Last-Match $guestLogPath 'join failed: (.+)$'
$tagMismatch = Last-Match $guestLogPath 'that lobby is not a Sea of Stars Online game'
$guestLocal = Last-Match $guestLogPath 'transport: steam id (\d+)'
$hostLocal = Last-Match $hostLog 'transport: steam id (\d+)'
$hostMembers = Last-Match $hostLog 'session: connected=\w+ peer=\d+ members=(\d+)'
$guestPersona = Last-Match $guestLogPath 'steam: persona state=(\d+)'
$acceptedCount = 0
if (Test-Path $hostLog) { $acceptedCount = @(Select-String -Path $hostLog -Pattern 'steam: session accepted with|steam: session request accepted from').Count }

if ($joined) {
    $enterResult = "1 (k_EChatRoomEnterResponseSuccess; success line 'steam: joined lobby $($joined.Groups[1].Value)'; the mod logs only non-1 responses)"
} elseif ($joinFailed) {
    $n = [int]$joinFailed.Groups[1].Value
    $enterResult = "$n ($(Get-EnterResponseName $n))"
} elseif ($tagMismatch) {
    $enterResult = 'entered a lobby but the soso tag did not match; the mod left it'
} elseif ($joinCallFailed) {
    $enterResult = 'Join call failed and no LobbyEnter success line (the polling fallback also logs this after success, so require the joined-lobby line)'
} elseif ($joinStatus) {
    $enterResult = 'join never started: ' + $joinStatus.Groups[1].Value.Trim()
} else {
    $enterResult = 'unknown (no LobbyEnter evidence in the guest log)'
}

$evidence = @()
$evidence += "gate C lobby evidence $stamp mover=$Mover"
$evidence += "requested_type=$requestedType (source: -PublicLobby switch $(if ($PublicLobby) { 'present' } else { 'absent' }))"
$evidence += "env.SOSO_LOBBY_PUBLIC.host=$hostLobbyPublic"
$evidence += 'env.SOSO_LOBBY_PUBLIC.guest=unset (cleared in gate-c.cmd; Join() never reads it)'
$evidence += "presence.host.at_launch=$hostPresence"
$evidence += "presence.guest.at_launch=$guestPresence"
$evidence += "steam.running.host=$hostSteam steam.running.guest=$steam"
$evidence += "account.host.plugin=$(if ($hostLocal) { $hostLocal.Groups[1].Value } else { 'not-logged' })"
$evidence += "account.guest.plugin=$(if ($guestLocal) { $guestLocal.Groups[1].Value } else { 'not-logged' })"
if ($guestPersona) { $evidence += "presence.guest.mod=state=$($guestPersona.Groups[1].Value) (source: plugin GetPersonaState)" }
else { $evidence += 'presence.guest.mod=not-logged (the mod logs persona only in Host(); the guest ran Join())' }
$evidence += (Get-CreateFacts $hostLog)
if ($typeM -and $loggedType -ne $requestedType) { $evidence += "WARNING: the mod requested '$loggedType' but the gate asked for '$requestedType'" }
$evidence += "lobby.id=$lobby"
$evidence += "join.attempt=$(if ($joinAttempt) { 'lobby-id SOSO_JOIN=' + $joinAttempt.Groups[1].Value } else { 'no auto: joining line in the guest log' })"
$evidence += "join.EResponse=$enterResult"
$evidence += 'invite.path=not exercised (SOSO_NO_OVERLAY=1 suppresses the overlay invite dialog; the mod never joins from GameLobbyJoinRequested_t)'
$evidence += 'enumerate=not attempted: the mod binds no RequestLobbyList, and Steam returns only public/invisible lobbies in a list, never friends-only'
$evidence += "peer.seen_by_host=$(if ($hostMembers) { 'members=' + $hostMembers.Groups[1].Value } else { 'members=unknown' }) accepted_sessions=$acceptedCount"
if ($joined -and $joined.Groups[1].Value -ne $lobby) {
    $evidence += "WARNING: the guest joined $($joined.Groups[1].Value) but this run created $lobby"
}
$lobbyEvidencePath = Join-Path $qaDir "$label-$stamp.lobby.txt"
Set-Content -Path $lobbyEvidencePath -Value $evidence -Encoding UTF8
foreach ($line in $evidence) { Say "evidence: $line" }

# 7. assert
$qaOut = Join-Path $qaDir "$label-$stamp.qa.out"
$assertion = if ($DebugEncounter) { Join-Path $Repo 'tools\qa-battle.py' } else { Join-Path $Repo 'tools\qa-realsteam.py' }
if ($DebugEncounter) {
    & python -I $assertion --host (Join-Path $qaDir "$label-$stamp.host.log") --guest $guestLogPath 2>&1 | Tee-Object -FilePath $qaOut | Select-Object -Last 16
} else {
    & python -I $assertion --host (Join-Path $qaDir "$label-$stamp.host.log") --guest $guestLogPath --mover $Mover --expect-lobby $(if ($PublicLobby) { 'public' } else { 'friends-only' }) 2>&1 | Tee-Object -FilePath $qaOut | Select-Object -Last 16
}

# 8. teardown
Guest { & schtasks /End /TN SOSGateC 2>&1 | Out-Null; Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force } | Out-Null
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
Exit-GameLease $lease

# Harmony guard: zero patches means the run proves nothing.
$harmonyBad = @(Select-String -Path $logs -Pattern 'PATCHALL FAILED|INPUT PATCHES MISSING' -ErrorAction SilentlyContinue)
if ($harmonyBad.Count -gt 0) {
    'HARMONY: PATCHALL FAILED - refusing to report a RESULT'
    $harmonyBad | ForEach-Object { $_.Line } | Select-Object -First 3
    Exit-GameLease $lease
    exit 3
}
Remove-Item $lock -Force -ErrorAction SilentlyContinue
Say "done; artefacts $label-$stamp.*"
