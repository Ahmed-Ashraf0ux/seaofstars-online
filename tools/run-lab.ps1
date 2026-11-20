# One command for a full N-player lab run, entirely headless.
#
#   powershell -ExecutionPolicy Bypass -File tools\run-lab.ps1 -Players 3 mock
#   powershell -ExecutionPolicy Bypass -File tools\run-lab.ps1 -Players 2 real
#   powershell -ExecutionPolicy Bypass -File tools\run-lab.ps1 -Players 2 real -PublicLobby
#
# Real mode defaults to a friends-only lobby (SOSO_LOBBY_PUBLIC unset, the shipping path);
# -PublicLobby is the explicit control arm and only affects the host.
#
# What it does, in order:
#   1. kills leftover game copies, clears the mock mailbox (mock mode);
#   2. mock: prepares N-1 local game copies (hardlinked from the host install when missing);
#      real: starts the VM(s), Steam, and optionally pushes plugin + saves;
#   3. starts the host minimized and reads the fresh lobby id from its plugin log;
#   4. starts the guests (VM scheduled task with an interactive token / Start-Process minimized);
#   5. waits for "coop: peer connected" and "coop: remote player bound to" on every side;
#   6. waits for the scripted bot to finish, then for one status interval;
#   7. copies every plugin log into local\run-<timestamp>\;
#   8. tears down (tasks, games, optional VM stop) and runs tools\qa-three-client.py.
#
# No window is ever shown, raised, restored or focused.
param(
    [ValidateRange(2, 3)][int]$Players = 3,
    [ValidateSet('mock', 'real')][string]$Mode = 'mock',
    [string]$HostDir = 'D:\sos-game',
    [string[]]$GuestDirs = @(),
    [string[]]$VmNames = @('SOS-CoOp-Peer'),
    [string]$VmUser = 'coop',
    [string]$VmPassword = 'CoopLab!2026',
    [string]$VmGameDir = 'C:\SOSGame',
    [int]$LobbySeconds = 120,
    [int]$ReadySeconds = 240,
    [int]$BindSeconds = 120,
    [int]$BotSeconds = 120,
    [int]$SettleSeconds = 12,
    [switch]$NoBot,
    [switch]$Deploy,
    [switch]$PublicLobby,
    [switch]$StopVm,
    [switch]$NoRestoreSaves,
    [switch]$RequireStory,
    [string]$Scenario = '',
    [string]$EvidenceRoot = (Join-Path (Split-Path $PSScriptRoot -Parent) 'local')
)

. (Join-Path $PSScriptRoot 'game-lease.ps1')
$leaseBuild = ''
try { $leaseBuild = (& git -C (Split-Path $PSScriptRoot -Parent) rev-parse --short HEAD 2>$null) } catch { }
$lease = Enter-GameLease -Holder 'run-lab.ps1' -Build $leaseBuild
if (-not $lease) { exit 2 }

$ErrorActionPreference = 'Continue'
$repo = Split-Path $PSScriptRoot -Parent
$vmTool = Join-Path $PSScriptRoot 'vm'
# Lobby type: friends-only is the shipping default, which means SOSO_LOBBY_PUBLIC stays unset.
# The public lobby is an explicit control arm only (and only the host reads the variable).
if ($PublicLobby) { $env:SOSO_LOBBY_PUBLIC = '1' } else { Remove-Item Env:SOSO_LOBBY_PUBLIC -ErrorAction SilentlyContinue }
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$runDir = Join-Path $EvidenceRoot "run-$stamp"
New-Item -ItemType Directory -Force -Path $runDir | Out-Null
$runLog = Join-Path $runDir 'run.log'
$saveDir = Join-Path $env:USERPROFILE 'AppData\LocalLow\Sabotage Studio\Sea of Stars'
$saveBackup = Join-Path $runDir 'save-backup'

try {
    Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class SosoLabWindow {
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
}
"@
} catch { }
function Minimize-Startup([System.Diagnostics.Process]$proc) {
    # SW_MINIMIZE only: a loading Unity build can re-show its window. Never restore or focus.
    $until = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $until -and -not $proc.HasExited) {
        try {
            $proc.Refresh()
            if ($proc.MainWindowHandle -ne [IntPtr]::Zero) {
                [SosoLabWindow]::ShowWindow($proc.MainWindowHandle, 6) | Out-Null
            }
        } catch { }
        Start-Sleep -Milliseconds 500
    }
}

function Say([string]$m) {
    $line = "$(Get-Date -Format HH:mm:ss) $m"
    Write-Host $line
    try { Add-Content -Path $runLog -Value $line } catch { }
}

function Invoke-Relay([string]$script, [string[]]$relayArgs) {
    $ps = (Get-Command powershell.exe -ErrorAction SilentlyContinue).Source
    & $ps -NoProfile -ExecutionPolicy Bypass -File (Join-Path $vmTool $script) @relayArgs 2>&1
}

function Read-LiveText([string]$path) {
    if (-not (Test-Path $path)) { return '' }
    try {
        $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        try { return (New-Object System.IO.StreamReader($fs)).ReadToEnd() } finally { $fs.Dispose() }
    } catch { return '' }
}

function Copy-LiveFile([string]$src, [string]$dest) {
    $text = Read-LiveText $src
    if (-not $text) { return $false }
    try { [System.IO.File]::WriteAllText($dest, $text) } catch { }
    return $true
}

function Get-LocalStats([string]$logPath) {
    $text = Read-LiveText $logPath
    $stats = [ordered]@{ peers = 0; connected = 0; bindings = 0; bot = $false; ingame = $false; size = $text.Length; error = '' }
    $m = [regex]::Matches($text, 'session: peers=(\d+) connected=(\d+)')
    if ($m.Count -gt 0) {
        $stats.peers = [int]$m[$m.Count - 1].Groups[1].Value
        $stats.connected = [int]$m[$m.Count - 1].Groups[2].Value
    }
    $stats.bindings = ([regex]::Matches($text, 'coop: remote player bound to')).Count
    $stats.bot = [bool]([regex]::Match($text, 'bot: stopped')).Success
    $stats.ingame = [bool]([regex]::Match($text, 'sync: t=')).Success
    return $stats
}

function Get-VmStats([string]$vmName) {
    $guestLog = Join-Path $VmGameDir 'BepInEx\config\seaofstars-online\plugin.log'
    $json = Invoke-Relay 'get-guest-status.ps1' @('-Name', $vmName, '-User', $VmUser, '-Password', $VmPassword, '-LogPath', $guestLog)
    $line = ($json | Where-Object { $_ -match '^\s*\{' } | Select-Object -Last 1)
    if (-not $line) { return [ordered]@{ peers = 0; connected = 0; bindings = 0; bot = $false; ingame = $false; size = 0; error = 'no status' } }
    try { return ($line | ConvertFrom-Json) } catch { return [ordered]@{ peers = 0; connected = 0; bindings = 0; bot = $false; ingame = $false; size = 0; error = 'bad status json' } }
}

function Get-SideStats($side) {
    if ($side.Kind -eq 'local') { return Get-LocalStats $side.LogPath }
    return Get-VmStats $side.Vm
}

function Format-Stats($s) {
    return "peers=$($s.peers)/$script:Expected connected=$($s.connected)/$script:Expected bound=$($s.bindings)/$script:Expected bot=$($s.bot) game=$($s.ingame)"
}

# Creates a lab game copy without duplicating the multi-GB install: files above 4 MB are hardlinked
# on the same volume, small files are copied. BepInEx\plugins and BepInEx\config are always real
# copies so two copies cannot share a plugin log or a plugin DLL.
function New-LabGameCopy([string]$src, [string]$dst) {
    if (-not (Test-Path (Join-Path $src 'SeaOfStars.exe'))) { throw "host game not found: $src" }
    if (Test-Path (Join-Path $dst 'SeaOfStars.exe')) { return }
    Say "creating lab install $dst from $src (hardlinks for large files)"
    $srcRoot = (Resolve-Path $src).Path.TrimEnd('\')
    Get-ChildItem $src -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object {
        $rel = $_.FullName.Substring($srcRoot.Length + 1)
        $target = Join-Path $dst $rel
        if ($_.PSIsContainer) {
            if (-not (Test-Path $target)) { New-Item -ItemType Directory -Force -Path $target | Out-Null }
            return
        }
        if (Test-Path $target) { return }
        $private = $rel -match '^BepInEx\\(plugins|config)\\'
        try {
            if (-not $private -and $_.Length -ge 4MB) {
                New-Item -ItemType HardLink -Path $target -Target $_.FullName -Force | Out-Null
            } else {
                Copy-Item $_.FullName $target -Force
            }
        } catch {
            try { Copy-Item $_.FullName $target -Force } catch { Say "copy failed: $rel ($($_.Exception.Message))" }
        }
    }
}

function Sync-PluginTo([string]$from, [string]$to) {
    $src = Join-Path $from 'BepInEx\plugins\SeaOfStarsOnline'
    if (-not (Test-Path $src)) { throw "plugin not installed in $from" }
    $dst = Join-Path $to 'BepInEx\plugins\SeaOfStarsOnline'
    New-Item -ItemType Directory -Force -Path $dst | Out-Null
    Copy-Item (Join-Path $src '*') $dst -Recurse -Force
}

function Start-LocalCopy([string]$dir, [int]$slot, [int]$index, [string]$lobby, [bool]$scriptMove) {
    $exe = Join-Path $dir 'SeaOfStars.exe'
    if (-not (Test-Path $exe)) { throw "no SeaOfStars.exe in $dir" }
    $vars = [ordered]@{
        SOSO_TRANSPORT = 'mock'
        SOSO_SLOT = "$slot"
        SOSO_JOIN = $lobby
        SOSO_TEST_WINDOW = '1'
        SOSO_LOAD_SLOT = '0'
        SOSO_NO_OVERLAY = '1'
        SOSO_PLAYER_INDEX = "$index"
    }
    if ($scriptMove) { $vars.SOSO_SCRIPT_MOVE = '1' }
    foreach ($k in @('SOSO_HOST', 'SOSO_SCRIPT_MOVE', 'SOSO_JOIN', 'SOSO_SLOT', 'SOSO_PLAYER_INDEX', 'SOSO_TRANSPORT')) {
        Remove-Item -Path ("env:" + $k) -ErrorAction SilentlyContinue
    }
    foreach ($k in $vars.Keys) { Set-Item -Path ("env:" + $k) -Value $vars[$k] }
    $p = Start-Process -FilePath $exe -WorkingDirectory $dir `
        -ArgumentList '-screen-fullscreen', '0', '-screen-width', '1024', '-screen-height', '576' `
        -WindowStyle Minimized -PassThru
    foreach ($k in $vars.Keys) { Remove-Item -Path ("env:" + $k) -ErrorAction SilentlyContinue }
    Minimize-Startup $p
    Say "started local guest $dir pid=$($p.Id) slot=$slot index=$index"
    return $p
}

# ---------------------------------------------------------------------------------------------
$script:Expected = $Players - 1
$failures = New-Object System.Collections.Generic.List[string]
$scriptMove = -not $NoBot
$sides = New-Object System.Collections.Generic.List[object]
$localGuests = New-Object System.Collections.Generic.List[object]

Say "lab run $stamp mode=$Mode players=$Players (expected peers per side: $script:Expected)"

# 0. save backup
try {
    if (Test-Path $saveDir) {
        New-Item -ItemType Directory -Force -Path $saveBackup | Out-Null
        Copy-Item (Join-Path $saveDir '*') $saveBackup -Recurse -Force
        Say "owner saves backed up to $saveBackup"
    }
} catch { Say "save backup failed: $($_.Exception.Message)" }

$teardownNeeded = $false
$hostLogCopy = Join-Path $runDir 'host.log'
$guestLogCopies = New-Object System.Collections.Generic.List[string]
$finalStats = @{}

try {
    if ($Mode -eq 'real') {
        $identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
        if (-not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'real mode needs an elevated PowerShell (Hyper-V and PowerShell Direct)'
        }
    }

    # 1. leftovers
    Say 'killing leftover game copies'
    Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
    if ($Mode -eq 'mock') {
        $mailbox = Join-Path $env:TEMP 'seaofstars-online'
        if (Test-Path $mailbox) { Remove-Item $mailbox -Recurse -Force -ErrorAction SilentlyContinue }
        Say 'mock mailbox cleared'
    }
    Start-Sleep -Seconds 2
    $teardownNeeded = $true

    # 2. guests: where do they live?
    $guests = @()
    if ($Mode -eq 'mock') {
        for ($i = 0; $i -lt $script:Expected; $i++) {
            $dir = if ($GuestDirs.Count -gt $i) { $GuestDirs[$i] } else { "$HostDir$($i + 2)" }
            New-LabGameCopy $HostDir $dir
            $guests += [pscustomobject]@{ Kind = 'local'; Dir = $dir; Vm = ''; Index = $i + 1; Slot = $i + 2 }
        }
        foreach ($g in $guests) { Sync-PluginTo $HostDir $g.Dir }
    } else {
        if ($VmNames.Count -lt $script:Expected) {
            throw "real mode needs $script:Expected VM(s) for $Players players; pass -VmNames. Got: $($VmNames -join ', ')"
        }
        if (-not (Get-Process steam -ErrorAction SilentlyContinue)) {
            throw 'Steam is not running on this PC; start and log in to Steam before a real run'
        }
        for ($i = 0; $i -lt $script:Expected; $i++) {
            $guests += [pscustomobject]@{ Kind = 'vm'; Dir = ''; Vm = $VmNames[$i]; Index = $i + 1; Slot = 0 }
        }
    }
    Say ("guests: " + (($guests | ForEach-Object { if ($_.Kind -eq 'vm') { "vm:$($_.Vm)" } else { "local:$($_.Dir)" } }) -join ', '))

    # sides: host + every guest
    $hostSide = [pscustomobject]@{ Name = 'host'; Kind = 'local'; Dir = $HostDir; Vm = ''; Index = 0; LogPath = (Join-Path $HostDir 'BepInEx\config\seaofstars-online\plugin.log') }
    $sides.Add($hostSide)
    for ($i = 0; $i -lt $guests.Count; $i++) {
        $g = $guests[$i]
        $logPath = if ($g.Kind -eq 'local') { Join-Path $g.Dir 'BepInEx\config\seaofstars-online\plugin.log' } else { '' }
        $sides.Add([pscustomobject]@{ Name = "guest-$($i + 1)"; Kind = $g.Kind; Dir = $g.Dir; Vm = $g.Vm; Index = $g.Index; LogPath = $logPath })
    }

    if ($Mode -eq 'real') {
        foreach ($g in $guests) {
            Say "preparing VM $($g.Vm)"
            $r = Invoke-Relay 'start-steam.ps1' @('-Name', $g.Vm, '-User', $VmUser, '-Password', $VmPassword, '-StartVm',
                '-Log', (Join-Path $runDir "vm-start-$($g.Vm).log"))
            $r | ForEach-Object { Say "  $_" }
            if ($Deploy) {
                $r = Invoke-Relay 'push-plugin.ps1' @('-Name', $g.Vm, '-User', $VmUser, '-Password', $VmPassword,
                    '-RepoRoot', $repo, '-GuestGameDir', $VmGameDir, '-Log', (Join-Path $runDir "vm-push-plugin-$($g.Vm).log"))
                $r | ForEach-Object { Say "  $_" }
                $r = Invoke-Relay 'push-saves.ps1' @('-Name', $g.Vm, '-User', $VmUser, '-Password', $VmPassword,
                    '-Source', $saveDir, '-Log', (Join-Path $runDir "vm-saves-$($g.Vm).log"))
                $r | ForEach-Object { Say "  $_" }
            }
        }
    }

    # 3. host
    Say 'starting host (minimized)'
    $hostArgs = @('-GameDir', $HostDir, '-Transport', $Mode, '-WaitSeconds', "$LobbySeconds", '-PlayerIndex', '0', '-NoKill')
    if ($Mode -eq 'mock') { $hostArgs += @('-Lobby', 'MOCK1') }
    if ($scriptMove) { $hostArgs += '-ScriptMove' }
    if ($PublicLobby) { $hostArgs += '-PublicLobby' }
    $hostOut = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'steam-host.ps1') @hostArgs 2>&1
    $hostOut | ForEach-Object { Say "host: $_" }
    $lobby = $null
    foreach ($line in $hostOut) {
        $m = [regex]::Match([string]$line, 'LOBBY_ID=(\S+)')
        if ($m.Success) { $lobby = $m.Groups[1].Value }
    }
    if (-not $lobby) {
        $failures.Add('no lobby id from the host plugin log')
        throw 'host did not report a lobby id'
    }
    Set-Content -Path (Join-Path $runDir 'lobby.txt') -Value "lobby=$lobby mode=$Mode players=$Players"
    Say "lobby=$lobby"

    # 4. guests
    for ($i = 0; $i -lt $guests.Count; $i++) {
        $g = $guests[$i]
        if ($g.Kind -eq 'local') {
            $p = Start-LocalCopy $g.Dir $g.Slot $g.Index $lobby $scriptMove
            $localGuests.Add($p)
        } else {
            $launchArgs = @('-Lobby', $lobby, '-PlayerIndex', "$($g.Index)", '-Name', $g.Vm, '-User', $VmUser,
                '-Password', $VmPassword, '-GameDir', $VmGameDir, '-Log', (Join-Path $runDir "vm-launch-$($g.Vm).log"))
            if ($scriptMove) { $launchArgs += '-ScriptMove' }
            $r = Invoke-Relay 'launch-game-guest.ps1' $launchArgs
            $r | ForEach-Object { Say "  $_" }
        }
    }

    # 5a. wait until every side sees all peers
    Say "waiting for $script:Expected peer(s) on every side (timeout ${ReadySeconds}s)"
    $deadline = (Get-Date).AddSeconds($ReadySeconds)
    $connectedOk = $false
    $lastPrint = [datetime]::MinValue
    while ((Get-Date) -lt $deadline) {
        $snap = @{}
        $all = $true
        foreach ($side in $sides) {
            $snap[$side.Name] = Get-SideStats $side
            $s = $snap[$side.Name]
            if ($s.peers -lt $script:Expected -or $s.connected -lt $script:Expected) { $all = $false }
        }
        if ((Get-Date) - $lastPrint -gt [timespan]::FromSeconds(15)) {
            $lastPrint = Get-Date
            foreach ($side in $sides) {
                $s = $snap[$side.Name]
                Say ("  $($side.Name): " + (Format-Stats $s) + ($(if ($s.error) { " error=$($s.error)" } else { '' })))
            }
        }
        if ($all) { $connectedOk = $true; break }
        Start-Sleep -Seconds 3
    }
    if ($connectedOk) { Say 'all sides connected' } else {
        $failures.Add("not all sides saw $script:Expected peer(s) within ${ReadySeconds}s")
        Say 'TIMEOUT: not all sides connected; continuing with whatever bound'
    }

    # 5b. wait until every side bound every remote character
    if ($connectedOk) {
        Say "waiting for $script:Expected remote binding(s) on every side (timeout ${BindSeconds}s)"
        $deadline = (Get-Date).AddSeconds($BindSeconds)
        $bound = $false
        while ((Get-Date) -lt $deadline) {
            $all = $true
            foreach ($side in $sides) {
                if ((Get-SideStats $side).bindings -lt $script:Expected) { $all = $false }
            }
            if ($all) { $bound = $true; break }
            Start-Sleep -Seconds 3
        }
        if ($bound) { Say 'all remote characters bound' } else {
            $failures.Add("not every side bound $script:Expected remote character(s) within ${BindSeconds}s")
        }
    }

    # 6. bot
    if ($scriptMove -and $connectedOk) {
        Say "waiting for the scripted bot to finish on every side (timeout ${BotSeconds}s)"
        $deadline = (Get-Date).AddSeconds($BotSeconds)
        while ((Get-Date) -lt $deadline) {
            $all = $true
            foreach ($side in $sides) {
                if (-not (Get-SideStats $side).bot) { $all = $false }
            }
            if ($all) { break }
            Start-Sleep -Seconds 3
        }
        Say "bot settle ${SettleSeconds}s so the final status line is written"
        Start-Sleep -Seconds $SettleSeconds
    }

    foreach ($side in $sides) { $finalStats[$side.Name] = Get-SideStats $side }
} catch {
    $failures.Add("run error: $($_.Exception.Message)")
    Say ("RUN ERROR: " + $_.Exception.Message)
} finally {
    # 7. collect logs before anything is killed
    Say 'collecting logs'
    if ($sides.Count -eq 0) { Say 'no sides were started; nothing to collect' }
    $ok = if ($sides.Count -gt 0) { Copy-LiveFile $sides[0].LogPath $hostLogCopy } else { $false }
    if (-not $ok -and $sides.Count -gt 0) { Say "host log missing or empty: $($sides[0].LogPath)" }
    for ($i = 1; $i -lt $sides.Count; $i++) {
        $side = $sides[$i]
        $dest = Join-Path $runDir "guest-$i.log"
        if ($side.Kind -eq 'local') {
            if (Copy-LiveFile $side.LogPath $dest) { $guestLogCopies.Add($dest) }
            else { Say "guest-$i log missing or empty: $($side.LogPath)" }
        } else {
            $guestLog = Join-Path $VmGameDir 'BepInEx\config\seaofstars-online\plugin.log'
            $r = Invoke-Relay 'pull-guest-log.ps1' @('-Name', $side.Vm, '-User', $VmUser, '-Password', $VmPassword,
                '-Src', $guestLog, '-Dest', $dest, '-Log', (Join-Path $runDir "vm-pull-$($side.Vm).log"))
            $r | ForEach-Object { Say "  $_" }
            if (Test-Path $dest) { $guestLogCopies.Add($dest) }
        }
    }

    # 8. teardown
    if ($teardownNeeded) {
        Say 'tearing down'
        foreach ($side in $sides) {
            if ($side.Kind -eq 'vm') {
                try {
                    $teardownArgs = @('-Name', $side.Vm, '-User', $VmUser, '-Password', $VmPassword,
                        '-Log', (Join-Path $runDir "teardown-$($side.Vm).log"))
                    if (-not $StopVm) { $teardownArgs += '-KeepVm' }
                    $r = Invoke-Relay 'stop-all.ps1' ($teardownArgs + @('-KeepSaves'))
                    $r | ForEach-Object { Say "  $_" }
                } catch { Say "teardown $($side.Vm) failed: $($_.Exception.Message)" }
            }
        }
        if ($Mode -eq 'mock' -or $Mode -eq 'real') {
            Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
        }
        Start-Sleep -Seconds 2
        if (-not $NoRestoreSaves -and (Test-Path $saveBackup)) {
            try {
                New-Item -ItemType Directory -Force -Path $saveDir | Out-Null
                Copy-Item (Join-Path $saveBackup '*') $saveDir -Recurse -Force
                Say 'owner saves restored'
            } catch { Say "save restore failed: $($_.Exception.Message)" }
        }
    }
}

# 9. QA summary
Say 'running QA'
$qaOut = @()
$qaScript = Join-Path $PSScriptRoot 'qa-three-client.py'
$python = (Get-Command python -ErrorAction SilentlyContinue).Source
if (-not $python) { $python = (Get-Command py -ErrorAction SilentlyContinue).Source }

if (-not (Test-Path $qaScript)) {
    Say 'qa-three-client.py not found (S6 not landed yet); skipping QA'
    $failures.Add('qa-three-client.py missing')
} elseif (-not $python) {
    Say 'python not found; skipping QA'
    $failures.Add('python missing')
} elseif (-not (Test-Path $hostLogCopy)) {
    Say 'host log unavailable; skipping QA'
    $failures.Add('host log unavailable')
} else {
    # qa-three-client.py takes logs positionally in player-index order; --scenario selects the
    # expectations. Use trio-walk by default for a 3-player run unless another scenario is given.
    $qaArgs = @('-I', $qaScript)
    $scenarioPath = $Scenario
    if (-not $scenarioPath -and $Players -eq 3) {
        $candidate = Join-Path $PSScriptRoot 'bot-scenarios\trio-walk.json'
        if (Test-Path $candidate) { $scenarioPath = $candidate }
    }
    if ($scenarioPath) {
        if (-not (Test-Path $scenarioPath)) { Say "scenario not found: $scenarioPath" }
        else { $qaArgs += @('--scenario', $scenarioPath) }
    }
    $qaArgs += $hostLogCopy
    foreach ($g in $guestLogCopies) { $qaArgs += $g }
    $qaOut = & $python @qaArgs 2>&1
    $qaOut | ForEach-Object { Say "qa: $_" }
    try { Set-Content -Path (Join-Path $runDir 'qa.txt') -Value $qaOut } catch { }
    $resultLine = ($qaOut | Where-Object { [string]$_ -match '^RESULT:' } | Select-Object -Last 1)
    if (-not $resultLine -or [string]$resultLine -notmatch 'PASS') {
        $failures.Add("QA: $(if ($resultLine) { $resultLine } else { 'no RESULT line' })")
    }
}

# 9b. Story verdict: every run produces one; only -RequireStory makes a missing story frame fatal.
$storyResultLine = ''
$storyScript = Join-Path $PSScriptRoot 'qa-story.py'
if ((Test-Path $storyScript) -and $python -and (Test-Path $hostLogCopy) -and $guestLogCopies.Count -ge 1) {
    $storyArgs = @('-I', $storyScript, '--host', $hostLogCopy, '--guest', $guestLogCopies[0])
    if ($RequireStory) { $storyArgs += @('--require-snapshot', '--require-loot') }
    $storyOut = & $python @storyArgs 2>&1
    $storyOut | ForEach-Object { Say "story: $_" }
    try { Set-Content -Path (Join-Path $runDir 'story.story.out') -Value $storyOut } catch { }
    try { Set-Content -Path (Join-Path $EvidenceRoot ("story-$stamp.story.out")) -Value $storyOut } catch { }
    $storyResultLine = ($storyOut | Where-Object { [string]$_ -match '^RESULT:' } | Select-Object -Last 1)
    if ($RequireStory -and (-not $storyResultLine -or [string]$storyResultLine -notmatch 'PASS')) {
        $failures.Add("STORY: $(if ($storyResultLine) { $storyResultLine } else { 'no RESULT line' })")
    }
}

$summary = New-Object System.Collections.Generic.List[string]
$summary.Add('==== LAB RUN SUMMARY ====')
$summary.Add("mode=$Mode players=$Players lobby=$(if (Test-Path (Join-Path $runDir 'lobby.txt')) { (Get-Content (Join-Path $runDir 'lobby.txt') -Raw).Trim() } else { 'none' })")
$summary.Add("evidence=$runDir")
foreach ($side in $sides) {
    $s = $finalStats[$side.Name]
    if ($s) { $summary.Add("$($side.Name): " + (Format-Stats $s)) }
}
$summary.Add("QA: $(($qaOut | Where-Object { [string]$_ -match '^RESULT:' } | Select-Object -Last 1))")
if ($storyResultLine) { $summary.Add("STORY: $storyResultLine") }
if ($failures.Count -eq 0) { $summary.Add('RESULT: PASS') } else {
    $summary.Add('RESULT: FAIL')
    foreach ($f in $failures) { $summary.Add("  - $f") }
}
$summary | ForEach-Object { Write-Host $_; Add-Content -Path $runLog -Value $_ }

Exit-GameLease $lease
if ($failures.Count -eq 0) { exit 0 }
exit 1
