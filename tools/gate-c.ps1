# Gate C: real-Steam movement, one direction per run. Elevated (Hyper-V + PowerShell Direct).
#   powershell -File tools\gate-c.ps1 -Mover guest
#   powershell -File tools\gate-c.ps1 -Mover host
# Artefacts: local\qa\C-<mover>-<stamp>.{qa.out,host.log,guest.log,run.log}
param(
    [ValidateSet('guest','host')][string]$Mover = 'guest',
    [string]$Vm = 'SOS-CoOp-Peer',
    [string]$VmUser = 'coop',
    [string]$VmPassword = 'CoopLab!2026',
    [string]$VmGameDir = 'C:\SOSGame',
    [string]$HostDir = 'D:\sos-game',
    [string]$Repo = 'D:\seaofstars-online',
    [int]$SettleSeconds = 110,
    [switch]$DebugEncounter,
    [switch]$PublicLobby
)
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
$label = "$layer-$Mover"
$qaDir = Join-Path $Repo 'local\qa'
New-Item -ItemType Directory -Force -Path $qaDir | Out-Null
$runLog = Join-Path $qaDir "$label-$stamp.run.log"
function Say([string]$m) { $l = "$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $runLog -Value $l; Write-Host $l }
Set-Content -Path $runLog -Value "gate C mover=$Mover $(Get-Date -Format o)"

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
if ((Get-VM -Name $Vm).State -ne 'Running') { Start-VM -Name $Vm | Out-Null }
$deadline = (Get-Date).AddMinutes(6)
while ((Get-Date) -lt $deadline) {
    try { $h = Guest { $env:COMPUTERNAME }; Say "guest up: $h"; break } catch { Start-Sleep -Seconds 10 }
}
if (-not $h) { Say 'guest unreachable'; exit 1 }

# 2. current plugin into the guest (protocol v2), then prove it took from the log later
PushFile (Join-Path $HostDir 'BepInEx\plugins\SeaOfStarsOnline\SeaOfStarsOnline.dll') "$VmGameDir\BepInEx\plugins\SeaOfStarsOnline\SeaOfStarsOnline.dll"
PushFile (Join-Path $HostDir 'BepInEx\plugins\SeaOfStarsOnline\native\steam_api64.dll') "$VmGameDir\BepInEx\plugins\SeaOfStarsOnline\native\steam_api64.dll"

# 3. Steam in the guest
$steam = Guest { (Get-Process -Name steam -ErrorAction SilentlyContinue) -ne $null }
if (-not $steam) {
    Say 'starting Steam in the guest'
    Guest { & schtasks /Delete /TN SOSSteam /F 2>&1 | Out-Null; & schtasks /Create /TN SOSSteam /TR "C:\Program Files (x86)\Steam\steam.exe" /SC ONCE /ST 23:59 /RU "$env:COMPUTERNAME\coop" /IT /F 2>&1 | Out-Null; & schtasks /Run /TN SOSSteam 2>&1 | Out-Null; Start-Sleep -Seconds 25; (Get-Process -Name steam -ErrorAction SilentlyContinue) -ne $null } | ForEach-Object { Say "steam running: $_" }
}
$login = Guest { $v = 'C:\Program Files (x86)\Steam\config\loginusers.vdf'; if (Test-Path $v) { ((Get-Content $v | Select-String 'AccountName' | Select-Object -First 1).Line.Trim()) } else { 'none' } }
Say "guest steam login: $login"

# 4. host game, minimized
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
$hostLog = Join-Path $HostDir 'BepInEx\config\seaofstars-online\plugin.log'
if (Test-Path $hostLog) { Remove-Item $hostLog -Force }
$env:SOSO_TEST_WINDOW='1'; $env:SOSO_LOAD_SLOT='0'; $env:SOSO_HOST='1'; $env:SOSO_NO_OVERLAY='1'
if ($PublicLobby) { $env:SOSO_LOBBY_PUBLIC='1' } else { Remove-Item Env:SOSO_LOBBY_PUBLIC -ErrorAction SilentlyContinue }
if ($Mover -eq 'host') { $env:SOSO_SCRIPT_MOVE='1' } else { Remove-Item Env:SOSO_SCRIPT_MOVE -ErrorAction SilentlyContinue }
if ($DebugEncounter) { $env:SOSO_DEBUG_ENCOUNTER='1'; Say 'debug encounter forced on the host' } else { Remove-Item Env:SOSO_DEBUG_ENCOUNTER -ErrorAction SilentlyContinue }
$p = Start-Process -FilePath (Join-Path $HostDir 'SeaOfStars.exe') -WorkingDirectory $HostDir -ArgumentList '-screen-fullscreen','0','-screen-width','1024','-screen-height','576' -WindowStyle Minimized -PassThru
$lobby = $null
$deadline = (Get-Date).AddSeconds(120)
while ((Get-Date) -lt $deadline -and -not $lobby) {
    Start-Sleep -Seconds 2
    if (Test-Path $hostLog) {
        $m = Select-String -Path $hostLog -Pattern 'steam: lobby created (\d+)' | Select-Object -Last 1
        if ($m) { $lobby = $m.Matches[0].Groups[1].Value }
    }
}
if (-not $lobby) { Say 'no lobby id'; Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force; exit 1 }
Say ("lobby=$lobby type=" + $(if ($PublicLobby) { 'public' } else { 'friends-only' }))

# 5. guest game, minimized
$moverFlag = if ($Mover -eq 'guest') { 1 } else { 0 }
$bat = @"
@echo off
set SOSO_JOIN=$lobby
set SOSO_LOAD_SLOT=0
set SOSO_TEST_WINDOW=1
set SOSO_PLAYER_INDEX=1
set SOSO_SCRIPT_MOVE=$moverFlag
start "" "$VmGameDir\SeaOfStars.exe" -screen-fullscreen 0 -screen-width 1024 -screen-height 576
"@
Guest { param($b) Set-Content -Path 'C:\SOSGame\gate-c.cmd' -Value $b -Encoding ASCII } @($bat) | Out-Null
Guest { & schtasks /Delete /TN SOSGateC /F 2>&1 | Out-Null; & schtasks /Create /TN SOSGateC /TR "C:\SOSGame\gate-c.cmd" /SC ONCE /ST 23:59 /RU "$env:COMPUTERNAME\coop" /IT /F 2>&1 | Out-Null; & schtasks /Run /TN SOSGateC 2>&1 | Out-Null; 'guest game started' } | ForEach-Object { Say $_ }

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
if (-not $guestReady) { Say 'guest never reached gameplay; continuing to collect what exists' }
Say "settling ${SettleSeconds}s for the walk window"
Start-Sleep -Seconds $SettleSeconds

# 6. collect logs
$guestLogPath = Join-Path $qaDir "$label-$stamp.guest.log"
$b64 = Guest { param($p) if (Test-Path $p) { [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($p)) } else { '' } } @("$VmGameDir\BepInEx\config\seaofstars-online\plugin.log")
if ($b64) { [System.IO.File]::WriteAllBytes($guestLogPath, [Convert]::FromBase64String($b64)); Say "guest log: $guestLogPath" } else { Say 'guest log missing' }
Copy-Item $hostLog (Join-Path $qaDir "$label-$stamp.host.log") -Force -ErrorAction SilentlyContinue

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
Remove-Item $lock -Force -ErrorAction SilentlyContinue
Say "done; artefacts $label-$stamp.*"
