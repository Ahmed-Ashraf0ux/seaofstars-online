param(
    [string]$Evidence = 'D:\seaofstars-online\local\qa\timed-run',
    [int]$Seconds = 175,
    [string]$Scenario = 'D:\seaofstars-online\tools\bot-scenarios\elder-confirm.json',
    [switch]$HookOnly,
    [switch]$Hold,
    [switch]$TimedDrive,
    [switch]$Solo,
    [switch]$Plain,
    [switch]$NoHooks,
    [switch]$Pair,
    [string]$GuestScenario = '',
    [switch]$SaveTransfer,
    [switch]$GuestAttack,
    [switch]$GuestDrive,
    [string]$HookGroup = '',
    [switch]$PhasePath,
    [switch]$TurnAct,
    [switch]$LocalStart,
    [string]$ForcePeerHit = '',
    [switch]$ForcePeerHitRepeat,
    [switch]$ForceModStart,
    [switch]$ForceInvoke,
    [switch]$GuestUiSubmit,
    [switch]$HostUiSubmit,
    [switch]$TurnNudge,
    [switch]$EndOnDead,
    [switch]$StickyConfirm,
    [switch]$NoSelectSubst,
    [switch]$FlowProbe,
    [switch]$ForceEncounter,
    [switch]$HostWalk,
    [switch]$ArmApplied,
    [string]$Teleport = '',
    [string]$ForceLevel = '',
    [int]$HostScriptDelay = 0,
    [switch]$StoryOnly,
    [switch]$Breadth
)
$ErrorActionPreference = 'Stop'

# The game's native error dialog ("SeaOfStars.exe - System Error", "Exception Processing Message
# 0xc0000005") is a modal #32770 window owned by the game PID. The process stays alive behind it,
# so a plain sleep would run out the clock with an empty evidence folder. Detect it, quote it,
# and fail the run.
Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class SosWin {
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr h, EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    public static string DialogsFor(uint target) {
        var found = new StringBuilder();
        EnumWindows((h, p) => {
            var cls = new StringBuilder(64); GetClassName(h, cls, 64);
            if (cls.ToString() != "#32770") return true;
            var title = new StringBuilder(512); GetWindowText(h, title, 512);
            // The hard-error box is hosted by csrss, NOT by the game PID (verified: owner pid 1464
            // = csrss), so match on the title instead of GetWindowThreadProcessId.
            if (title.ToString().IndexOf("SeaOfStars.exe", StringComparison.OrdinalIgnoreCase) < 0) return true;
            uint pid; GetWindowThreadProcessId(h, out pid);
            found.Append("dialog owner_pid=").Append(pid).Append(" visible=").Append(IsWindowVisible(h)).Append(" title='").Append(title).Append("' text=[");
            EnumChildWindows(h, (c, q) => {
                var t = new StringBuilder(1024); GetWindowText(c, t, 1024);
                if (t.Length > 0) found.Append(t.ToString()).Append(" | ");
                return true;
            }, IntPtr.Zero);
            found.Append("]; ");
            return true;
        }, IntPtr.Zero);
        return found.ToString();
    }
}
'@
function Get-GameDialogText([int]$ProcessId) {
    try { return [SosWin]::DialogsFor([uint32]$ProcessId) } catch { return "" }
}

# --- refuse to start on a live game or a held lease (the DLL-lock mistake) -------------------
$games = @(Get-Process SeaOfStars -ErrorAction SilentlyContinue)
if ($games.Count -gt 0) { throw "REFUSED: SeaOfStars already running (pid $($games.Id -join ',')); wait for teardown" }
$leasePath = 'D:\seaofstars-online\local\game.lease'
if (Test-Path $leasePath) {
    $lease = $null
    try { $lease = Get-Content $leasePath -Raw | ConvertFrom-Json } catch { }
    if ($lease -and $lease.pid -and (Get-Process -Id ([int]$lease.pid) -ErrorAction SilentlyContinue)) {
        throw "REFUSED: lease held by $($lease.holder) pid $($lease.pid) build $($lease.build)"
    }
    throw "REFUSED: game.lease present (holder='$($lease.holder)' pid=$($lease.pid)' not running); remove it explicitly if the run is gone"
}

# --- deploy the built DLL and prove the installed bytes are the built bytes ------------------
$built = 'D:\seaofstars-online\plugin\SeaOfStarsOnline.dll'
if (-not (Test-Path $built)) { throw "REFUSED: built DLL missing at $built" }
$builtHash = (Get-FileHash $built -Algorithm SHA256).Hash
foreach ($game in 'D:\sos-game', 'D:\sos-game2') {
    $dst = Join-Path $game 'BepInEx\plugins\SeaOfStarsOnline\SeaOfStarsOnline.dll'
    Copy-Item $built $dst -Force
    $installed = (Get-FileHash $dst -Algorithm SHA256).Hash
    if ($installed -ne $builtHash) {
        throw "REFUSED: deployed DLL hash $installed != built $builtHash at $dst"
    }
}

New-Item -ItemType Directory -Force $Evidence | Out-Null
if (@(Get-ChildItem -Path $Evidence -Force -ErrorAction SilentlyContinue).Count -gt 0) {
    throw "REFUSED: evidence dir '$Evidence' is not empty; each run must write to a fresh unique folder (stale copies are how battle-turn-watch cited another run's log)"
}
# A dialog left over from an earlier crash must be dismissed before a run, or every run would
# report someone else's box.
$preexisting = Get-GameDialogText -ProcessId 0
if ($preexisting) {
    throw "REFUSED: a SeaOfStars error dialog is already on screen ($preexisting); dismiss it before running"
}
$log = 'D:\sos-game\BepInEx\config\seaofstars-online\plugin.log'
Remove-Item $log -Force -ErrorAction SilentlyContinue
$started = Get-Date
$run = @(
    "run-timed-probe $(Get-Date -Format o)",
    "dll=$builtHash",
    "scenario=$Scenario",
    "seconds=$Seconds"
)
if ($GuestScenario) { $run += "guest_scenario=$GuestScenario" }
if ($StickyConfirm) { $run += "sticky_confirm=host+guest" }
if ($HostUiSubmit) { $run += "host_ui_submit=1" }
if ($TurnNudge) { $run += "turn_nudge=1" }
if ($TimedDrive) { $run += "timed_drive=hold" }
if ($EndOnDead) { $run += "end_on_dead=1" }
if ($ForcePeerHit) { $run += "force_peer_hit=$ForcePeerHit repeat=$ForcePeerHitRepeat" }

$common = @{
    SOSO_LOAD_SLOT = '0'; SOSO_TEST_WINDOW = '1'; SOSO_UI_PROBE = '1'; SOSO_SCRIPT_FILE = $Scenario
    SOSO_TRANSPORT = 'mock'
}
if ($HookGroup) {
    # Bisect rung: install only this hook group. By default it also observes without driving the
    # QTE press; -TimedDrive keeps the polling-only safety (no combat hooks) but arms the HOLD
    # press driver, which is what a timed hit needs (every p1 run so far resolved FailDidNoPress
    # and dealt 1 damage, because NODRIVE suppressed the press).
    $common['SOSO_DEBUG_TIMED'] = '1'
    if (-not $TimedDrive) {
        $common['SOSO_DEBUG_TIMED_NODRIVE'] = '1'
    } else {
        $common['SOSO_DEBUG_TIMED_HOLD'] = '1'
        $common['SOSO_DEBUG_TIMED_READS'] = '1'
    }
    $common['SOSO_DEBUG_TIMED_HOOK'] = '1'
    $common['SOSO_HOOK_GROUP'] = $HookGroup
} elseif ($NoHooks) {
    # Control run: no timing hook, no combat hook. Proves whether the crash is ours.
    $common['SOSO_NO_HOOKS'] = '1'
} elseif ($Hold) {
    $common['SOSO_DEBUG_TIMED'] = '1'
    $common['SOSO_DEBUG_TIMED_HOLD'] = '1'
    $common['SOSO_DEBUG_TIMED_READS'] = '1'
    $common['SOSO_DEBUG_TIMED_HOOK'] = '1'
} elseif ($Plain) {
    # Observe the QTE handler (so the pending gate can read it) but never drive a press.
    $common['SOSO_DEBUG_TIMED'] = '1'
    $common['SOSO_DEBUG_TIMED_NODRIVE'] = '1'
} elseif ($HookOnly) {
    $common['SOSO_DEBUG_TIMED_HOOK'] = '1'
} else {
    $common['SOSO_DEBUG_TIMED'] = '1'
}
if ($PhasePath) {
    # State (B) diagnostic: report the handler/turn guard and patch the game's own
    # BeginInputPhase/EndInputPhase at the first tick, before any window can open.
    $common['SOSO_DEBUG_PHASEPATH'] = '1'
}
if ($TurnAct) {
    # State (B) experiment: replay the real turn activation once the fight has started, for a turn
    # the setter established before the fight was up.
    $common['SOSO_DEBUG_TURNACT'] = '1'
}
$hostEnvs = $common.Clone()
if ($StickyConfirm) {
    # Same lab flag as the guest: UI_Confirm down reads stay true for the whole hold, so the
    # battle command selector sees the press on the host's own turns too. Without it the host's
    # tap scenario confirms the first menu by chance and misses the later ones.
    $hostEnvs['SOSO_SCRIPT_STICKY_CONFIRM'] = '1'
}
if ($HostUiSubmit) {
    # Lab: BattleUiDriver submits the selected command through the game's own UI event handlers.
    # Used for the post-turn menu when neither player's Rewired path confirms it.
    $hostEnvs['SOSO_UI_SUBMIT'] = '1'
}
if ($TurnNudge) {
    # Lab: when the fight sits with no current turn actor, log the encounter state stack and try
    # the controller's own turn drivers (DoNextActorTurn, EndCurrentTurn,
    # SkipCurrentPlayerTurn) one per 2 s. Enabled on BOTH peers: the skip that stops a REMOTE
    # character's turn from auto-resolving (and double-hitting) must run on the machine that does
    # not own that character too (kill35: the guest auto-ran the host's ZALE turn and sent a
    # P:ZALE intent for a turn the host had already executed).
    $hostEnvs['SOSO_DEBUG_TURN_NUDGE'] = '1'
}
if ($EndOnDead) {
    # Lab: if every enemy target is at 0 HP while the turn flow is stuck, call the game's own
    # Encounter.SetEncounterDone() so the end broadcast can be observed. RESULT carries the caveat.
    $hostEnvs['SOSO_DEBUG_END_ON_DEAD'] = '1'
}
if ($Breadth) {
    $hostEnvs['SOSO_DEBUG_BREADTH'] = '1'
    $run += 'breadth=1'
}
if ($HostScriptDelay -gt 0) {
    # Align the pair: a later host scenario delays the host's story/fight so the guest's own
    # encounter is up before the host's first hit (otherwise the host's first damage is folded
    # into a snapshot the guest applies before its encounter exists).
    $hostEnvs['SOSO_SCRIPT_START_DELAY'] = [string]$HostScriptDelay
}
if (-not $Solo) {
    # A session: host + slot. -Solo omits the host so the copy runs with no session at all.
    # LIMIT: a no-host copy does not reach the battle (the lab save is served through the host
    # path), so it stalls at the title screen by design - it is only useful for startup work.
    $hostEnvs['SOSO_SLOT'] = '1'; $hostEnvs['SOSO_HOST'] = '1'
}
$guestEnvs = $common.Clone()
$guestEnvs['SOSO_MENU_DUMP'] = '1'
$hostEnvs['SOSO_MENU_DUMP'] = '1'
$guestEnvs['SOSO_SLOT'] = '2'; $guestEnvs['SOSO_PLAYER_INDEX'] = '1'; $guestEnvs['SOSO_JOIN'] = 'MOCK1'
if ($TurnNudge) {
    # Both peers: the remote-skip must stop a character the machine does not own from
    # auto-resolving its turn locally (kill35: the guest auto-ran the host's ZALE turn).
    $guestEnvs['SOSO_DEBUG_TURN_NUDGE'] = '1'
}
if ($NoSelectSubst) {
    # A/B: turn off the select-state actor substitution on both peers, keeping the local-slot
    # re-assign. The selectstate: enter prefix rawBefore line still says whether the game itself
    # supplied the actor.
    $hostEnvs['SOSO_DEBUG_NO_SELECT_SUBST'] = '1'
    $guestEnvs['SOSO_DEBUG_NO_SELECT_SUBST'] = '1'
}
if ($FlowProbe) {
    # Read-only + one product-path drive: log EncounterTurnDoneFlow.EndCurrentTurn/OnTurnEndDone
    # and the turns queue around them; if the game never entered EndCurrentTurn after an attack,
    # call the flow's own EndCurrentTurn once per (round, actor).
    $hostEnvs['SOSO_DEBUG_FLOW_PROBE'] = '1'
    $guestEnvs['SOSO_DEBUG_FLOW_PROBE'] = '1'
}
if ($NoSelectSubst) { $run += 'select_subst=off' }
if ($FlowProbe) { $run += 'flow_probe=1' }
if ($ForceEncounter) {
    # Real-area test: the host starts its own encounter through the game's InitiateEncounter()
    # path on the nearest live Encounter (a roaming enemy on a crafted save), instead of the
    # tutorial trigger. Needs a scenario/route (DebugForceAllowed). -ForceLevel pins the crafted
    # level id so the title backdrop's ENC_00 cannot eat the one-shot.
    $hostEnvs['SOSO_DEBUG_ENCOUNTER'] = '1'
    if ($ForceLevel) {
        $hostEnvs['SOSO_DEBUG_FORCE_LEVEL'] = $ForceLevel
        $run += "force_level=$ForceLevel"
    }
    $run += 'force_encounter=1'
}
if ($HostWalk) {
    # Natural contact: the host walks into the trigger of the nearest real Encounter in the loaded
    # level and the game's own OnTriggerEnter raises the contact.
    $hostEnvs['SOSO_HOST_WALK'] = '1'
    $run += 'host_walk=1'
}
if ($ArmApplied) {
    # Lab: the guest arms its own battle copy from the host's applied start instead of waiting for
    # its own (blocked) contact. Same OnIntroDone/BeginFight the local-start fallback uses.
    $guestEnvs['SOSO_DEBUG_ARM_APPLIED'] = '1'
    $run += 'arm_applied=1'
}
if ($Teleport) {
    # Lab positioning: move each peer's party leader once onto the target trigger (the checkpoint
    # spawn overrides the save position). The contact remains the game's own OnTriggerEnter.
    $hostEnvs['SOSO_DEBUG_TELEPORT'] = $Teleport
    $guestEnvs['SOSO_DEBUG_TELEPORT'] = $Teleport
    $run += "teleport=$Teleport"
}
if ($LocalStart) {
    # Local-start: the guest owns its encounter start (trigger held until activeCoopPlayers>=2)
    # and must never ask the host to start it.
    $guestEnvs['SOSO_LOCAL_START'] = '1'
    $guestEnvs['SOSO_NO_START_REQUEST'] = '1'
    $guestEnvs['SOSO_DEBUG_PHASEPATH'] = '1'
    $guestEnvs['SOSO_DEBUG_TURNACT'] = '1'
}
if ($ForceModStart) {
    # Experiment: force the mod-start local-start path (skip the own-trigger contact/wait/invoke).
    $guestEnvs['SOSO_LOCAL_START_FORCE_MOD'] = '1'
}
if ($ForceInvoke) {
    # Experiment: skip the contact wait and use the withhold + TriggerEncounter combination.
    $guestEnvs['SOSO_LOCAL_START_FORCE_INVOKE'] = '1'
}
if ($ForcePeerHit) {
    # Lab: one labelled forced peer hit from the guest, to prove transport/host apply/HP parity
    # before the real hit. The caveat is appended to the RESULT line by qa-battle.
    $guestEnvs['SOSO_DEBUG_FORCE_PEER_HIT'] = $ForcePeerHit
    if ($ForcePeerHitRepeat) {
        # Lab: repeat the forced peer hit every 2 s until the target's authoritative HP is 0, so
        # the death and the encounter end can be observed through the shipping peer->host HP path
        # when the game's turn flow cannot be advanced. RESULT carries the forced-kill caveat.
        $guestEnvs['SOSO_DEBUG_FORCE_PEER_HIT_REPEAT'] = '1'
    }
}
if ($Pair) {
    # Only the host drives the attack scenario. A guest running the same script walks into the
    # trigger and creates a degenerate enemy-only encounter (battle-pair-20261121-183837).
    $guestEnvs.Remove('SOSO_SCRIPT_FILE')
    if ($GuestScenario) { $guestEnvs['SOSO_SCRIPT_FILE'] = $GuestScenario }
    if ($GuestDrive) {
        # The guest drives the deadline-gated press itself (same driver as the host), releasing
        # while timedAttackResultsPending is set.
        $guestEnvs.Remove('SOSO_DEBUG_TIMED_NODRIVE')
        $guestEnvs['SOSO_DEBUG_TIMED_HOLD'] = '1'
        $guestEnvs['SOSO_DEBUG_TIMED_READS'] = '1'
        $guestEnvs['SOSO_DEBUG_TIMED_HOOK'] = '1'
    }
    if ($GuestAttack) {
        $guestEnvs['SOSO_NO_START_REQUEST'] = '1'
        # The guest taps its own menu (UI_Confirm on Attack, Interact to commit) on its turn.
        # No movement, no timed presses.
        $guestEnvs['SOSO_SCRIPT_FILE'] = $Scenario
    }
    if ($SaveTransfer) {
        # The peer only requests the host's save while it is in the TITLE scene, so the guest must
        # not auto-press Continue (SOSO_LOAD_SLOT). It waits, requests, applies, then loads.
        $guestEnvs.Remove('SOSO_LOAD_SLOT')
    }
    if ($GuestUiSubmit) {
        # Lab: drive the battle command menu through the game's own UI event handlers (BattleUiDriver
        # submits the selected command), because blind scenario taps do not reliably confirm.
        $guestEnvs['SOSO_UI_SUBMIT'] = '1'
    }
    if ($StickyConfirm) {
        # Lab: UI_Confirm down reads stay true for the whole hold, so the battle selector sees the
        # press even if another GetButtonDown consumer takes the edge first.
        $guestEnvs['SOSO_SCRIPT_STICKY_CONFIRM'] = '1'
    }
}

function Launch-Copy([string]$Dir, [hashtable]$EnvMap) {
    foreach ($k in $EnvMap.Keys) { Set-Item -Path ("env:" + $k) -Value ([string]$EnvMap[$k]) }
    try {
        return Start-Process -FilePath (Join-Path $Dir 'SeaOfStars.exe') -WorkingDirectory $Dir `
            -ArgumentList '-screen-fullscreen', '0', '-screen-width', '1024', '-screen-height', '576' `
            -WindowStyle Minimized -PassThru
    } finally {
        foreach ($k in $EnvMap.Keys) { Remove-Item -Path ("env:" + $k) -ErrorAction SilentlyContinue }
    }
}

function Wait-Log([string]$Path, [string]$Pattern, [int]$TimeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $Path) {
            $hit = Select-String -Path $Path -Pattern $Pattern -Quiet
            if ($hit) { return $true }
        }
        Start-Sleep -Milliseconds 750
    }
    return $false
}

# Host boot gate: the host can also sit in InitialScene (kill29: 3+ minutes, no 'travel: landed
# level='), in which case the guest may load but the host never starts its encounter. Wait for the
# host's own level landing before spending the guest's boot window.
function Wait-HostReady([string]$LogPath, [int]$TimeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $LogPath) {
            # A title-level 'travel: landed' is not readiness: the host can sit on TitleScreen
            # (run31: landed 44a4... TitleScreen at 13:40:10, no level afterwards). Require the
            # save's own level (11810c...) or the encounter start.
            $landed = Select-String -Path $LogPath -Pattern 'encounter: start epoch=|travel: landed level=(11810c4630980eb43abf7fecebfd5a6b|4d9b70c53db5b8c49bb5c60c6ef858bd)' -Quiet -ErrorAction SilentlyContinue
            if ($landed -eq $true) { return $true }
        }
        Start-Sleep -Milliseconds 1000
    }
    return $false
}

function Get-LogTail([string]$Path, [int]$Count) {
    if (-not (Test-Path $Path)) { return @("(no log)") }
    return @(Get-Content $Path -Tail $Count)
}

# Name the lab stall instead of only quoting a log tail. The two known causes are:
#   A) save applied but ContinueSaveFile not taken -> the apply-done timeout at TitleScreen
#      (the retry path in SaveTransfer)
#   B) the title screen never advanced -> no save request, or the guest still pressing
#      TitleScreenStart with no level load.
function Test-GuestTitleStuck([string]$LogPath) {
    if (-not (Test-Path $LogPath)) { return $false }
    $titlePress = (Select-String -Path $LogPath -Pattern "battle: press action='TitleScreenStart'" -Quiet -ErrorAction SilentlyContinue) -eq $true
    $scene = ''
    try { $scene = (Select-String -Path $LogPath -Pattern "travel: landed .*scene='([^']*)'" -ErrorAction SilentlyContinue | Select-Object -Last 1).Matches[0].Groups[1].Value } catch { }
    if (-not $scene) { try { $scene = (Select-String -Path $LogPath -Pattern 'sync: .*scene=(\S+)' -ErrorAction SilentlyContinue | Select-Object -Last 1).Matches[0].Groups[1].Value } catch { } }
    return ($titlePress -and ($scene -eq 'TitleScreen' -or $scene -eq ''))
}

function Get-GuestScene([string]$LogPath) {
    if (-not (Test-Path $LogPath)) { return '' }
    $scene = ''
    # The live scene is the sync line (written every second). 'travel: landed' can be stale: it
    # still says TitleScreen while the game has already moved to ElderMistTrials (kill31's false
    # title-scene restart), so prefer the live sync and only fall back to the landing line.
    try { $scene = (Select-String -Path $LogPath -Pattern 'sync: .*scene=(\S+)' -ErrorAction SilentlyContinue | Select-Object -Last 1).Matches[0].Groups[1].Value } catch { }
    if (-not $scene) { try { $scene = (Select-String -Path $LogPath -Pattern "travel: landed .*scene='([^']*)'" -ErrorAction SilentlyContinue | Select-Object -Last 1).Matches[0].Groups[1].Value } catch { } }
    if ($null -eq $scene) { $scene = '' }
    return $scene.Trim().Trim("'")
}

# Last scene transitions from the guest log, for the B2 report (boot-stall vs title-stall).
function Get-GuestBootTimeline([string]$LogPath) {
    if (-not (Test-Path $LogPath)) { return "timeline=[no guest log]" }
    $t = @()
    try {
        $t = @(Select-String -Path $LogPath -Pattern "travel: scene '.*' -> '.*'|travel: landed .*scene='[^']*'|save: scene '.*' -> '.*'|session: connected=" -ErrorAction SilentlyContinue | ForEach-Object { $_.Line.Trim() })
    } catch { }
    if ($t.Count -eq 0) { return "timeline=[no scene lines]" }
    if ($t.Count -gt 8) { $t = $t[($t.Count - 8)..($t.Count - 1)] }
    return "timeline=[" + ($t -join " ; ") + "]"
}

# Wait for the guest to request/apply a save, sampling the scene every 5 s. Returns
# Requested / BootHang (scene never left ''/InitialScene) / TitleStall (TitleScreen+titlePress
# for 60 s) plus the sampled scene lines, so a slow boot and a hung boot look different.
function Wait-GuestReady([string]$LogPath, [int]$TimeoutSeconds) {
    $start = Get-Date
    $deadline = $start.AddSeconds($TimeoutSeconds)
    $firstScene = $null
    $progressed = $false
    $titleSince = $null
    $lastLog = $start
    $scenes = @()
    while ((Get-Date) -lt $deadline) {
        $hit = $false
        if (Test-Path $LogPath) {
            $hit = (Select-String -Path $LogPath -Pattern 'save: request |save: applied ' -Quiet -ErrorAction SilentlyContinue) -eq $true
        }
        if ($hit) { return [pscustomobject]@{ Requested = $true; BootHang = $false; TitleStall = $false; EarlyStall = $false; Scenes = $scenes } }
        $scene = Get-GuestScene $LogPath
        if ($null -eq $firstScene) { $firstScene = $scene }
        if ($scene -notin @('', 'InitialScene')) { $progressed = $true }
        # Boot flake: the guest can sit in InitialScene for minutes (kill28: 150 s, no save
        # request). Do not burn the whole wait window; hand this back at 60 s so the caller can
        # use its bounded pair restart.
        if (-not $progressed -and ((Get-Date) - $start).TotalSeconds -ge 60) {
            return [pscustomobject]@{ Requested = $false; BootHang = $true; TitleStall = $false; EarlyStall = $true; Scenes = $scenes }
        }
        $onTitle = ($scene -eq 'TitleScreen') -and (Test-GuestTitleStuck $LogPath)
        if ($onTitle) { if (-not $titleSince) { $titleSince = Get-Date } } else { $titleSince = $null }
        if ($titleSince -and ((Get-Date) - $titleSince).TotalSeconds -ge 60) {
            return [pscustomobject]@{ Requested = $false; BootHang = $false; TitleStall = $true; EarlyStall = $false; Scenes = $scenes }
        }
        if (((Get-Date) - $lastLog).TotalSeconds -ge 5) {
            $lastLog = Get-Date
            $scenes += ("scene='$scene' progressed=$progressed elapsed=$([int]((Get-Date) - $start).TotalSeconds)s")
            Write-Host ("guest boot " + $scenes[-1])
        }
        Start-Sleep -Milliseconds 1000
    }
    return [pscustomobject]@{ Requested = $false; BootHang = (-not $progressed); TitleStall = $false; EarlyStall = $false; Scenes = $scenes }
}

function Get-GuestStallCause([string]$LogPath) {
    if (-not (Test-Path $LogPath)) { return "CAUSE=none: no guest log written" }
    $bSurvived = Select-String -Path $LogPath -Pattern 'CAUSE=B_SURVIVED' -ErrorAction SilentlyContinue | Select-Object -Last 1
    if ($bSurvived) { return "CAUSE=B_SURVIVED: " + $bSurvived.Line.Trim() }
    $save = Select-String -Path $LogPath -Pattern 'save: applied ' -ErrorAction SilentlyContinue | Select-Object -Last 1
    $request = Select-String -Path $LogPath -Pattern 'save: request ' -ErrorAction SilentlyContinue | Select-Object -Last 1
    $applyDone = Select-String -Path $LogPath -Pattern "save: apply done scene='([^']*)'" -ErrorAction SilentlyContinue | Select-Object -Last 1
    $retry = Select-String -Path $LogPath -Pattern 'save: apply retry (\d+)' -ErrorAction SilentlyContinue | Select-Object -Last 1
    $scene = ''
    try { $scene = (Select-String -Path $LogPath -Pattern "travel: landed .*scene='([^']*)'" -ErrorAction SilentlyContinue | Select-Object -Last 1).Matches[0].Groups[1].Value } catch { }
    if (-not $scene) { try { $scene = (Select-String -Path $LogPath -Pattern 'sync: .*scene=(\S+)' -ErrorAction SilentlyContinue | Select-Object -Last 1).Matches[0].Groups[1].Value } catch { } }
    $titlePress = (Select-String -Path $LogPath -Pattern "battle: press action='TitleScreenStart'" -Quiet -ErrorAction SilentlyContinue) -eq $true
    $local = Select-String -Path $LogPath -Pattern 'encounter: local-start (starting|started|watch)' -ErrorAction SilentlyContinue | Select-Object -Last 1
    if (-not $save) {
        $lastSession = Select-String -Path $LogPath -Pattern 'session: connected=' -ErrorAction SilentlyContinue | Select-Object -Last 1
        if ($lastSession -and $lastSession.Line -match 'connected=False') {
            return "CAUSE=session-not-connected: " + $lastSession.Line.Trim() + " (guest never requested the save)"
        }
        if (-not $request) {
            return "CAUSE=B title-never-advanced: no save request and no save applied (scene='$scene', titlePress=$titlePress)"
        }
        return "CAUSE=B title-never-advanced or save-not-served: request seen but no save applied (scene='$scene', titlePress=$titlePress)"
    }
    if ($applyDone -and $applyDone.Matches[0].Groups[1].Value -eq 'TitleScreen') {
        $n = if ($retry) { $retry.Matches[0].Groups[1].Value } else { '0' }
        return "CAUSE=A continue-not-taken: save applied but ContinueSaveFile left the guest on TitleScreen (applyDoneTimeout, retries=$n, titlePress=$titlePress)"
    }
    if ($scene -eq 'TitleScreen' -or $scene -eq 'Empty') {
        return "CAUSE=B title-never-advanced: save applied, scene='$scene' (applyDone='$($applyDone.Line.Trim())', titlePress=$titlePress)"
    }
    if ($local) {
        return "CAUSE=local-start-not-reached: save applied and scene='$scene' (last='$($local.Line.Trim())')"
    }
    return "CAUSE=unknown: save applied, scene='$scene', no local-start line"
}

function Restart-Pair([string]$Reason) {
    # A lone guest restart desynchronizes the pair: the host's encounter/scenario runs on and is
    # over by the time the restarted guest reaches the map, so the host turn sync carries actor=''
    # and the guest's own encounter arms for its own player (ZALE) instead of VALERE. Relaunch BOTH
    # copies so their fight windows overlap again, as in real12.
    Write-Host "pair restart ($Reason): relaunching host and guest in sync"
    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    Stop-Process -Id $guestProc.Id -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    Remove-Item $log -Force -ErrorAction SilentlyContinue
    Remove-Item $guestEarlyLog -Force -ErrorAction SilentlyContinue
    $script:proc = Launch-Copy 'D:\sos-game' $hostEnvs
    Start-Sleep -Seconds 5
    $script:guestProc = Launch-Copy 'D:\sos-game2' $guestEnvs
}

$guestEarlyLog = 'D:\sos-game2\BepInEx\config\seaofstars-online\plugin.log'
$guestProc = $null
$proc = $null
if ($Pair) {
    # Sequencing: the guest goes first and must take the save BEFORE the host starts its
    # scenario, otherwise the encounter arrives while the peer is still on the title screen
    # (this flake cost two runs). Fail loudly, quoting the guest's tail and scene.
    # Host first: the guest can only request a save from a running host. Starting the guest
    # first deadlocks (guest waits at TitleScreen for a host that is not up).
    $proc = Launch-Copy 'D:\sos-game' $hostEnvs
    Start-Sleep -Seconds 5
    # Clear the guest log BEFORE launching, or Wait-Log below matches the previous run's
    # 'encounter: apply done' while the new process is still starting and the sequencing gate
    # passes instantly (this happened on battle-playergate-20261122-180244).
    Remove-Item $guestEarlyLog -Force -ErrorAction SilentlyContinue
    $guestProc = Launch-Copy 'D:\sos-game2' $guestEnvs
    # Lab recovery: a slow boot keeps its time (150 s) and is sampled every 5 s. Restart ONLY the
    # guest, once, and only when the scene never left ''/InitialScene for the whole window (boot
    # hang) or it sat on TitleScreen+titlePress for 60 s (title stall). The host is untouched. No
    # lease exists yet at this point (written after sequencing), so $guestProc.Id is the guest we
    # launched, never the host.
    $guestRestarts = 0
    # Host boot gate first: if the host is still in InitialScene it never starts the encounter,
    # and the guest's whole boot is wasted (kill29: host no level for 3+ minutes while the guest
    # reached the fight alone). Wait for the host's own level landing, bounded restart.
    $hostReady = Wait-HostReady $log 600
    if (-not $hostReady -and $guestRestarts -lt 1) {
        $guestRestarts++
        Write-Host "pair restart 1/1 (host still in InitialScene: no level landing after 600s)"
        New-Item -ItemType Directory -Force $Evidence | Out-Null
        if (Test-Path $log) { Copy-Item $log (Join-Path $Evidence 'host-before-restart-1.plugin.log') -Force -ErrorAction SilentlyContinue }
        Restart-Pair "host boot stall (no 'travel: landed level=' after 600s)"
        $run += "host_restart=1 (no host level load after 600s; pair relaunched)"
        $hostReady = Wait-HostReady $log 600
    }
    if (-not $hostReady) {
        New-Item -ItemType Directory -Force $Evidence | Out-Null
        if (Test-Path $log) { Copy-Item $log (Join-Path $Evidence 'host.plugin.log') -Force -ErrorAction SilentlyContinue }
        if (Test-Path $guestEarlyLog) { Copy-Item $guestEarlyLog (Join-Path $Evidence 'guest.plugin.log') -Force -ErrorAction SilentlyContinue }
        $run += "FAILED: host never reached a level after 600s; not a co-op run"
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        Stop-Process -Id $guestProc.Id -Force -ErrorAction SilentlyContinue
        throw "SEQUENCING: host never reached a level after 600s"
    }
    $ready = Wait-GuestReady $guestEarlyLog 150
    if (-not $ready.Requested -and ($ready.BootHang -or $ready.TitleStall -or $ready.EarlyStall) -and $guestRestarts -lt 1) {
        $guestRestarts++
        $guestAlive = $false
        try { $guestAlive = -not (Get-Process -Id $guestProc.Id -ErrorAction Stop).HasExited } catch { $guestAlive = $false }
        $bootScene = Get-GuestScene $guestEarlyLog
        $stateLine = if ($guestAlive) { "guest alive but no save request" } else { "guest process gone" }
        $reason = if ($ready.TitleStall) { "title stall" } else { "no scene progress at boot" }
        Write-Host "guest restart 1/1 ($stateLine; $reason; scene='$bootScene')"
        New-Item -ItemType Directory -Force $Evidence | Out-Null
        if (Test-Path $guestEarlyLog) { Copy-Item $guestEarlyLog (Join-Path $Evidence 'guest-before-restart.plugin.log') -Force -ErrorAction SilentlyContinue }
        Restart-Pair "guest boot stall ($reason; scene='$bootScene')"
        $run += "guest_restart=1 ($stateLine; $reason; scene='$bootScene'; pair relaunched)"
        $ready = Wait-GuestReady $guestEarlyLog 150
    }
    if (-not $ready.Requested) {
        $tail10 = (Get-LogTail $guestEarlyLog 10) -join ' | '
        $timeline = Get-GuestBootTimeline $guestEarlyLog
        $sceneLines = ($ready.Scenes -join ' ; ')
        $cause = if ($guestRestarts -gt 0 -and $ready.BootHang) { "CAUSE=B3 - guest boot hang after restart; scene='$(Get-GuestScene $guestEarlyLog)'; boot=[$sceneLines]; $timeline" }
                 elseif ($ready.TitleStall) { "CAUSE=B2 - title screen not advancing; boot=[$sceneLines]; $timeline" }
                 else { Get-GuestStallCause $guestEarlyLog }
        New-Item -ItemType Directory -Force $Evidence | Out-Null
        @("run-timed-probe $(Get-Date -Format o)", "dll=$builtHash", "FAILED: guest never requested the save; $cause", "guest boot: $sceneLines", "guest tail: $tail10") |
            Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
        if (Test-Path $guestEarlyLog) { Copy-Item $guestEarlyLog (Join-Path $Evidence 'guest.plugin.log') -Force }
        if (Test-Path $log) { Copy-Item $log (Join-Path $Evidence 'host.plugin.log') -Force }
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        Stop-Process -Id $guestProc.Id -Force -ErrorAction SilentlyContinue
        throw "SEQUENCING: guest never requested the save. $cause tail: $tail10"
    }
    # 120 s: the guest has booted to TitleScreen as late as ~70 s under load. This is a sequencing
    # timeout, not a gate; the pid/hash/fight gates below still fail the run loudly.
    if (-not (Wait-Log $guestEarlyLog 'save: applied ' 120)) {
        $tail = (Get-LogTail $guestEarlyLog 10) -join ' | '
        $cause = Get-GuestStallCause $guestEarlyLog
        New-Item -ItemType Directory -Force $Evidence | Out-Null
        @("run-timed-probe $(Get-Date -Format o)", "dll=$builtHash", "FAILED: guest never applied a save within 120 s; $cause", "guest tail: $tail") |
            Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
        # Keep the evidence that names the stall (the old failure paths lost it).
        if (Test-Path $guestEarlyLog) { Copy-Item $guestEarlyLog (Join-Path $Evidence 'guest.plugin.log') -Force }
        if (Test-Path $log) { Copy-Item $log (Join-Path $Evidence 'host.plugin.log') -Force }
        # The host was launched before the guest; stop it too, or it lingers and refuses the next run.
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        Stop-Process -Id $guestProc.Id -Force -ErrorAction SilentlyContinue
        throw "SEQUENCING: guest never applied the save. $cause tail: $tail"
    }
    $run += "guest_save_applied=yes"
} else {
    $proc = Launch-Copy 'D:\sos-game' $hostEnvs
}
$run += "pid=$($proc.Id)"
if ($guestProc) {
    $run += "guest_pid=$($guestProc.Id)"
    # The driver must not press until the guest actually has its encounter. In local-start mode the
    # guest starts it itself (no 'apply done'); wait for the local-start line instead.
    # Local-start emits two forms: the ApplyStart path logs 'encounter: local-start started …',
    # while an already-running (players=2) encounter logs 'local-start watch … started=True epoch=N'.
    # Accept either; a real12 run with a completed real hit was a false negative on the first form.
    $applyPattern = if ($StoryOnly) { 'save: load confirmed|story: snapshot apply' } elseif ($LocalStart) { 'encounter: local-start started|encounter: local-start watch .*started=True epoch=[1-9][0-9]*' } else { 'encounter: apply done' }
    $applyWait = if ($LocalStart) { 180 } else { 150 }
    $reached = Wait-Log $guestEarlyLog $applyPattern $applyWait
    # A local-start line on TitleScreen is a false positive: the save's level never loaded (the
    # game stayed on the title level), so the fight runs without a scene. Relaunch the pair and
    # wait for a local-start on the real level instead of accepting the title-screen marker.
    if ($reached -and $LocalStart -and $guestRestarts -lt 2) {
        $sceneNow = Get-GuestScene $guestEarlyLog
        if ($sceneNow -eq 'TitleScreen') {
            $guestRestarts++
            Write-Host "guest restart $guestRestarts/2 (local-start on TitleScreen: save level not loaded; pair relaunched)"
            New-Item -ItemType Directory -Force $Evidence | Out-Null
            if (Test-Path $guestEarlyLog) { Copy-Item $guestEarlyLog (Join-Path $Evidence "guest-before-restart-$guestRestarts.plugin.log") -Force -ErrorAction SilentlyContinue }
            Restart-Pair "local-start on TitleScreen (wrong level)"
            $run += "guest_pid=$($guestProc.Id)"
            $run += "host_pid=$($proc.Id)"
            $run += "guest_restart=$guestRestarts (local-start on TitleScreen; pair relaunched)"
            $reached = Wait-Log $guestEarlyLog $applyPattern $applyWait
        }
    }
    if (-not $reached -and $LocalStart -and $guestRestarts -lt 2) {
        # Post-save title stall: the guest applied the save and then sat on TitleScreen with the
        # start press delivered (ContinueSaveFile not taken) - the same class the pre-save gate
        # restarts, but after the save. Restart the guest once more (bounded: 2 total per run).
        $scene = Get-GuestScene $guestEarlyLog
        $titlePress = (Select-String -Path $guestEarlyLog -Pattern "battle: press action='TitleScreenStart'" -Quiet -ErrorAction SilentlyContinue) -eq $true
        $applied = (Select-String -Path $guestEarlyLog -Pattern 'save: applied ' -Quiet -ErrorAction SilentlyContinue) -eq $true
        if ($applied -and $scene -eq 'TitleScreen' -and $titlePress) {
            $guestRestarts++
            Write-Host "guest restart $guestRestarts/2 (post-save title stall; scene='TitleScreen' titlePress=True)"
            New-Item -ItemType Directory -Force $Evidence | Out-Null
            if (Test-Path $guestEarlyLog) { Copy-Item $guestEarlyLog (Join-Path $Evidence "guest-before-restart-$guestRestarts.plugin.log") -Force -ErrorAction SilentlyContinue }
            Restart-Pair "post-save title stall"
            $run += "guest_pid=$($guestProc.Id)"
            $run += "host_pid=$($proc.Id)"
            $run += "guest_restart=$guestRestarts (post-save title stall; scene='TitleScreen' titlePress=True; pair relaunched)"
            $reached = Wait-Log $guestEarlyLog $applyPattern $applyWait
        } else {
            $reached = Wait-Log $guestEarlyLog $applyPattern $applyWait
        }
    } elseif (-not $reached) {
        $reached = Wait-Log $guestEarlyLog $applyPattern $applyWait
    }
    if (-not $reached) {
        $tail = (Get-LogTail $guestEarlyLog 5) -join ' | '
        $cause = Get-GuestStallCause $guestEarlyLog
        $run += "FAILED: guest never reached '$applyPattern' within the wait window of the host starting; $cause; tail: $tail"
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
        if (Test-Path $guestEarlyLog) { Copy-Item $guestEarlyLog (Join-Path $Evidence 'guest.plugin.log') -Force }
        if (Test-Path $log) { Copy-Item $log (Join-Path $Evidence 'host.plugin.log') -Force }
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        Stop-Process -Id $guestProc.Id -Force -ErrorAction SilentlyContinue
        throw "SEQUENCING: guest never reached '$applyPattern'. $cause tail: $tail"
    }
    if ($LocalStart) {
        $marker = 'none'
        if ((Select-String -Path $guestEarlyLog -Pattern 'encounter: local-start started' -Quiet -ErrorAction SilentlyContinue) -eq $true) { $marker = 'started' }
        elseif ((Select-String -Path $guestEarlyLog -Pattern 'encounter: local-start watch .*started=True epoch=[1-9][0-9]*' -Quiet -ErrorAction SilentlyContinue) -eq $true) { $marker = 'watch-started' }
        Write-Host "guest local-start marker: $marker"
        $run += "guest_local_start_marker=$marker"
        $run += "guest_local_start=done"
    } else { $run += "guest_apply=done" }
}
# Own the processes positively: record them in the lease, and only ever kill these PIDs (never by
# image name, which would take out a copy someone else started).
(@{ holder = 'run-timed-probe'; pid = $proc.Id; guest = $(if ($guestProc) { $guestProc.Id } else { 0 }); started = (Get-Date -Format o); build = $builtHash } |
    ConvertTo-Json -Compress) | Set-Content $leasePath -Encoding utf8
$dialogText = $null
$guestLog = 'D:\sos-game2\BepInEx\config\seaofstars-online\plugin.log'
try {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 750
        if ($proc.HasExited) { break }
        if ($guestProc -and $guestProc.HasExited) { break }
        $t = Get-GameDialogText -ProcessId $proc.Id
        if ($t) { $dialogText = "host: $t"; break }
        if ($guestProc) {
            $g = Get-GameDialogText -ProcessId $guestProc.Id
            if ($g) { $dialogText = "guest: $g"; break }
        }
    }
} finally {
    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    if ($guestProc) { Stop-Process -Id $guestProc.Id -Force -ErrorAction SilentlyContinue }
    Remove-Item $leasePath -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
}

if ($dialogText) {
    $run += "FAILED: crash dialog on pid $($proc.Id): $dialogText"
    $run += "ended=$(Get-Date -Format o)"
    $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    if (Test-Path $log) { Copy-Item $log (Join-Path $Evidence 'host.plugin.log') -Force }
    if ($guestProc -and (Test-Path $guestLog)) { Copy-Item $guestLog (Join-Path $Evidence 'guest.plugin.log') -Force }
    throw "CRASH: the game opened an error dialog ($dialogText) - run stopped, not evidence"
}

$installedHash = (Get-FileHash 'D:\sos-game\BepInEx\plugins\SeaOfStarsOnline\SeaOfStarsOnline.dll' -Algorithm SHA256).Hash
if ($installedHash -ne $builtHash) { throw "EVIDENCE: installed DLL changed during the run ($installedHash != $builtHash)" }
$run += "installed_after=$installedHash"
$run += "ended=$(Get-Date -Format o)"
$run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
$logBytes = if (Test-Path $log) { (Get-Item $log).Length } else { 0 }
if ($logBytes -lt 200) {
    $run += "FAILED: plugin log missing or only $logBytes bytes"
    $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    throw "EVIDENCE: plugin log missing or under 200 bytes ($logBytes); the copy did not start"
}
Copy-Item $log (Join-Path $Evidence 'host.plugin.log') -Force
# Provenance: the log's own start pid must equal the launched run pid, or the folder is citing
# someone else's log (battle-damage-turn/battle-turn-watch were copies of battle-damagecalls).
$first = Get-Content (Join-Path $Evidence 'host.plugin.log') -TotalCount 1 -ErrorAction SilentlyContinue
$logPid = if ($first -match 'start pid=(\d+)') { [int]$Matches[1] } else { $null }
if ($logPid -ne $proc.Id) {
    $run += "FAILED: log start pid=$logPid != run pid=$($proc.Id); folder is uninterpretable, not evidence"
    $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    throw "EVIDENCE: log start pid=$logPid != run pid=$($proc.Id); this folder cannot be cited"
}
$run += "log_pid=$logPid (matches run pid)"
# Harmony patch gate: an unpatched run is not evidence. 'harmony: applied N patches' is the
# PatchAll result; the known baseline is 68 patched game methods (natural12-14, kill24). Any
# 'PATCHALL FAILED' means no patches applied at all, so every co-op number from that run is void.
$patchFail = Select-String -Path (Join-Path $Evidence 'host.plugin.log') -Pattern 'harmony: PATCHALL FAILED' |
    Select-Object -First 1
$applied = Select-String -Path (Join-Path $Evidence 'host.plugin.log') -Pattern 'harmony: applied (\d+) patches' |
    Select-Object -Last 1
$patchCount = if ($applied) { [int]$applied.Matches[0].Groups[1].Value } else { 0 }
$run += "harmony_patches=$patchCount"
$run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
if ($patchFail -or $patchCount -lt 68) {
    $run += "FAILED: harmony PatchAll failed or applied $patchCount < 68 patches; the run has no co-op patches and cannot be cited"
    $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    if ($guestProc) { Stop-Process -Id $guestProc.Id -Force -ErrorAction SilentlyContinue }
    throw "EVIDENCE: harmony patches missing (count=$patchCount, patchallFailed=$([bool]$patchFail)); run cannot be cited"
}
# Hook gate: a run whose combat hooks never attached (methods=0) cannot speak about damage or the
# turn handoff, so it fails instead of producing a citable-looking artifact.
$hookLine = Select-String -Path (Join-Path $Evidence 'host.plugin.log') -Pattern 'combat: hook installed methods=(\d+)' |
    Select-Object -Last 1
$hookCount = if ($hookLine -and $hookLine.Matches[0].Groups[1].Value) { [int]$hookLine.Matches[0].Groups[1].Value } else { 0 }
$run += if ($NoHooks) { "combat_hooks=disabled (control run)" } else { "combat_hooks=$hookCount" }
$run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
$pollingOnly = $HookGroup -in @('none','off','p1')
if (-not $NoHooks -and -not $pollingOnly -and $hookCount -le 0) {
    $run += "FAILED: combat hooks attached $hookCount methods; close/turn payloads are not evidence"
    $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    throw "EVIDENCE: combat hooks attached $hookCount methods; this run cannot be cited for damage or turn"
}
if ($guestProc) {
    if (-not (Test-Path $guestLog)) { throw "EVIDENCE: guest log missing at $guestLog" }
    Copy-Item $guestLog (Join-Path $Evidence 'guest.plugin.log') -Force
    $gfirst = Get-Content (Join-Path $Evidence 'guest.plugin.log') -TotalCount 1 -ErrorAction SilentlyContinue
    $gpid = if ($gfirst -match 'start pid=(\d+)') { [int]$Matches[1] } else { $null }
    if ($gpid -ne $guestProc.Id) {
        $run += "FAILED: guest log start pid=$gpid != guest run pid=$($guestProc.Id)"
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
        throw "EVIDENCE: guest log pid mismatch; the guest folder cannot be cited"
    }
    $run += "guest_log_pid=$gpid (matches guest run pid)"
    $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    $hostLog = Join-Path $Evidence 'host.plugin.log'
    $guestLogCopy = Join-Path $Evidence 'guest.plugin.log'
    # Player-set gate. An encounter applied while the player set is still one-player never starts
    # the fight: FightStarted stays False, ActivatePlayerTurn NREs with queue=n=0, the timed handler
    # stays inputEnabled=False and BeginInputPhase never runs. That flake ate two runs. The apply
    # path now waits until the encounter reports players>=2 or the co-op slot set has 2 joined
    # players (the encounter snapshots those at activation). Away from the gate the run must show
    # players>=2 AND fightStarted=True, otherwise it is a harness failure, not a co-op result.
    $badApply = Select-String -Path $guestLogCopy -Pattern 'apply done .*players=1\b.*activeCoopPlayers=1\b' | Select-Object -Last 1
    $goodApply = Select-String -Path $guestLogCopy -Pattern 'apply done .*(players=([2-9]|[1-9][0-9])|activeCoopPlayers=([2-9]|[1-9][0-9]))' | Select-Object -Last 1
    $fightUp = Select-String -Path $guestLogCopy -Pattern 'fightStarted=True' | Select-Object -Last 1
    $gateLine = Select-String -Path $guestLogCopy -Pattern 'encounter: apply gate .*players=(-?\d+) activeCoopPlayers=(-?\d+) fightStarted=(\w+)' | Select-Object -Last 1
    $fightLine = Select-String -Path $guestLogCopy -Pattern 'encounter: fight state .*fightStarted=(\w+)' | Select-Object -Last 1
    $localStartLine = Select-String -Path $guestLogCopy -Pattern 'encounter: local-start (starting|started|watch)' | Select-Object -Last 1
    $localTriggerLine = Select-String -Path $guestLogCopy -Pattern 'encounter: local-start (started|TriggerEncounter|already running|path=own-trigger|path=mod-start)' | Select-Object -Last 1
    if ($gateLine) { $run += "guest_apply_gate=[" + $gateLine.Line.Trim() + "]" }
    if ($fightLine) { $run += "guest_fight_last=[" + $fightLine.Line.Trim() + "]" }
    if ($localStartLine) { $run += "guest_local_start=[" + $localStartLine.Line.Trim() + "]" }
    if ($localTriggerLine) { $run += "guest_local_trigger=[" + $localTriggerLine.Line.Trim() + "]" }
    $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    if ($LocalStart) {
        # Design gate (task order): FightStarted=True; handler inputEnabled=True AND
        # phaseStartCount>=1; a window opens; the guest lands a hit. Duplicates rule the design out.
        # A forced-peer-hit run only needs the fight to start (the hit is labelled/forced); the
        # window/handler half belongs to the real-hit run.
        $aFight = Select-String -Path $guestLogCopy -Pattern 'fightStarted=True' -Quiet
        $aEnabled = Select-String -Path $guestLogCopy -Pattern 'enabled=True' -Quiet
        $aStarts = Select-String -Path $guestLogCopy -Pattern '(starts|phaseStarts)=([1-9]\d*)' -Quiet
        $aWindow = Select-String -Path $guestLogCopy -Pattern 'timing: window open' -Quiet
        $aHit = Select-String -Path $guestLogCopy -Pattern 'combat: guest hit' -Quiet
        $aDup = Select-String -Path $guestLogCopy -Pattern 'local-start DUPLICATE' -Quiet
        $aNatural = Select-String -Path $guestLogCopy -Pattern 'armed-by=natural' -Quiet
        $aOwn = Select-String -Path $guestLogCopy -Pattern 'local-start path=(own-trigger|mod-start)' -Quiet
        $aWalk = Select-String -Path $guestLogCopy -Pattern 'local-start path=own-trigger \(contact\)' -Quiet
        $aWalkFail = Select-String -Path $guestLogCopy -Pattern 'local-start walk FAILED' | Select-Object -Last 1
        $aDelayJoin = Select-String -Path $guestLogCopy -Pattern "joinHeldWas=True|coop: join released \(contact" -Quiet
        $preinitLine = Select-String -Path $guestLogCopy -Pattern "local-start path=own-trigger startPlayers=1 .*players=1 currentPlayer='ZALE'" | Select-Object -Last 1
        $aForced = Select-String -Path $guestLogCopy -Pattern 'armed-by=forced' -Quiet
        $requireWindow = -not $ForcePeerHit
        $run += "assert local_start=$([bool]$localTriggerLine) fightStarted=$aFight handlerEnabled=$aEnabled phaseStarts=$aStarts window=$aWindow guestHit=$aHit duplicate=$aDup naturalArm=$aNatural ownTriggerPath=$aOwn walkContact=$aWalk delayJoin=$aDelayJoin forcedArm=$aForced requireWindow=$requireWindow"
        if ($preinitLine) { $run += "guest_preinit=[" + $preinitLine.Line.Trim() + "]" }
        if ($aWalkFail) { $run += "guest_walk_failed=[" + $aWalkFail.Line.Trim() + "]" }
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
        $fail = @()
        if (-not $localTriggerLine) { $fail += 'local-start never ran' }
        if ($aDup) { $fail += 'DUPLICATE encounter/actors (design ruled out)' }
        if (-not $aFight) { $fail += 'FightStarted' }
        if ($requireWindow -and -not ($aEnabled -and $aStarts)) { $fail += 'inputEnabled/phaseStartCount' }
        if ($requireWindow -and -not $aWindow) { $fail += 'window' }
        if (-not $aHit) { $fail += 'guest hit' }
        if ($requireWindow -and -not $aNatural) { $fail += 'armed-by!=natural (forced or none; does not count)' }
        if ($requireWindow -and $aForced) { $fail += 'forced activation used (degraded)' }
        if ($requireWindow -and -not $aOwn) { $fail += 'path!=own-trigger (mod-start)' }
        if ($requireWindow -and -not $ForceModStart -and -not ($aWalk -or $aDelayJoin)) { $fail += 'neither walk contact nor delay-join used' }
        if ($aWalkFail) { $fail += 'walk FAILED (positions in guest.log)' }
        if ($fail.Count -gt 0) {
            $run += "FAILED local-start assertions: " + ($fail -join ', ')
            $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
            throw ("PRECONDITION: local-start assertions failed: " + ($fail -join ', '))
        }
        $run += "local_start_assertions=PASS"
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    } else {
        if ($badApply) {
            $run += "FAILED: guest encounter ended on a one-player apply (players=1 activeCoopPlayers=1): $($badApply.Line)"
            $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
            throw "PRECONDITION: guest encounter one-player apply; fightStarted cannot flip. Harness failure, not a co-op result"
        }
        if (-not $goodApply) {
            $run += "FAILED: no guest apply done with a 2+ player set"
            $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
            throw "PRECONDITION: guest never applied the encounter with a 2+ player set; fight cannot start"
        }
        if (-not $fightUp) {
            $run += "FAILED: FightStarted never became True on the guest after apply"
            $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
            throw "PRECONDITION: guest fightStarted never flipped after apply; not a co-op result"
        }
    }
    # ---- peer -> host damage chain -----------------------------------------------------------
    # Assertions, in order: guest logs the hit and its send; host logs receipt, the apply path and
    # the broadcast; both sides' enemy HP are equal after the exchange; the turn is still the host's.
    if ($LocalStart -or $ForcePeerHit) {
        $guestSend = Select-String -Path $guestLogCopy -Pattern 'combat: guest hit sent' | Select-Object -Last 1
        $hostRecv = Select-String -Path $hostLog -Pattern 'combat: peer hit received' | Select-Object -Last 1
        $hostApply = Select-String -Path $hostLog -Pattern 'combat: host-applied peer hit' | Select-Object -Last 1
        $hostBcast = Select-String -Path $hostLog -Pattern 'combat: (hp broadcast .*\(peer hit|host-applied peer hit .*broadcast=)' | Select-Object -Last 1
        $targetKey = ''
        if ($guestSend) { try { $targetKey = [regex]::Match($guestSend.Line, "actor='([^']+)'").Groups[1].Value } catch { } }
        # HP parity on the peer hit's own authoritative seq: the host's host-applied line carries
        # the hp it set and the seq it broadcast; the guest's hp line for that seq must match.
        $peerSeq = ''; $hostHp = $null; $guestHp = $null
        if ($hostApply) {
            $mm = [regex]::Match($hostApply.Line, 'hp=(\d+)/(\d+).*?seq=(\d+)')
            if ($mm.Success) { $hostHp = $mm.Groups[1].Value + '/' + $mm.Groups[2].Value; $peerSeq = $mm.Groups[3].Value }
        }
        if ($targetKey -and $peerSeq) {
            $gm = Select-String -Path $guestLogCopy -Pattern ("combat: hp actor='" + [regex]::Escape($targetKey) + "' hp=(\d+)/(\d+).*seq=" + $peerSeq + "\b") | Select-Object -Last 1
            if ($gm) { $guestHp = $gm.Matches[0].Groups[1].Value + '/' + $gm.Matches[0].Groups[2].Value }
        }
        # Turn is still the host's after the exchange: a host turn sample or turn-send at/after the
        # guest's send. Same wall clock in both logs, so HH:MM:SS.mmm compares lexicographically.
        $sendTime = if ($guestSend) { $guestSend.Line.Substring(0, 12) } else { '' }
        $hostTurn = $null
        if ($sendTime) {
            $hostTurn = Select-String -Path $hostLog -Pattern "(battle: state turn='Playable|turn: send epoch=\d+ actor='[^']+')" |
                Where-Object { $_.Line.Length -ge 12 -and $_.Line.Substring(0, 12) -ge $sendTime } |
                Select-Object -Last 1
            if (-not $hostTurn -and $ForcePeerHitRepeat) {
                # A forced-kill run ends the fight on the last hit; the host's encounter end is the
                # turn outcome, not a missing turn.
                $hostEnd = Select-String -Path $hostLog -Pattern 'encounter: end epoch=\d+' | Select-Object -Last 1
                if ($hostEnd -and $hostEnd.Line.Length -ge 12 -and $hostEnd.Line.Substring(0, 12) -ge $sendTime) {
                    $hostTurn = $hostEnd
                    $run += "peerhit_turn=host-end"
                }
            }
        }
        $run += "peerhit guestSend=$([bool]$guestSend) hostRecv=$([bool]$hostRecv) hostApply=$([bool]$hostApply) hostBcast=$([bool]$hostBcast) target='$targetKey' peerSeq='$peerSeq' hostHp='$hostHp' guestHp='$guestHp' hostTurn=$([bool]$hostTurn) forced='$ForcePeerHit'"
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
        $pfail = @()
        if (-not $guestSend) { $pfail += 'guest send' }
        if (-not $hostRecv) { $pfail += 'host receipt' }
        if (-not $hostApply) { $pfail += 'host apply path' }
        if (-not $hostBcast) { $pfail += 'host broadcast' }
        if (-not $targetKey -or -not $hostHp -or -not $guestHp) { $pfail += 'hp parity (missing hp line)' }
        elseif ($hostHp -ne $guestHp) { $pfail += "hp parity host=$hostHp guest=$guestHp" }
        if (-not $hostTurn) { $pfail += 'turn not host-owned after exchange' }
        if ($pfail.Count -gt 0) {
            $run += "FAILED peer-hit assertions: " + ($pfail -join ', ')
            $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
            throw ("PRECONDITION: peer-hit assertions failed: " + ($pfail -join ', '))
        }
        $caveat = if ($ForcePeerHit) { " [forced peer hit $ForcePeerHit; shipping peer->host path]" } else { "" }
        $run += "peer_hit_assertions=PASS$caveat"
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    }
    # Co-location: where were the two bodies just BEFORE the host was pulled into the arena?
    # The host teleports ~1 s before the encounter start, so sample 3 s earlier.
    function Get-PosAt([string]$LogPath, [TimeSpan]$When) {
        $best = $null
        foreach ($ln in Select-String -Path $LogPath -Pattern '^(\d\d:\d\d:\d\d\.\d+) sync: .*pos=\(([-0-9.]+),([-0-9.]+),([-0-9.]+)\)') {
            $ts = [TimeSpan]::Parse($ln.Matches[0].Groups[1].Value)
            if ($ts -gt $When) { break }
            $best = @([double]$ln.Matches[0].Groups[2].Value, [double]$ln.Matches[0].Groups[3].Value, [double]$ln.Matches[0].Groups[4].Value)
        }
        return $best
    }
    $startLine = Select-String -Path $hostLog -Pattern '^(\d\d:\d\d:\d\d\.\d+) encounter: start epoch=' | Select-Object -First 1
    if ($startLine) {
        $t0 = [TimeSpan]::Parse($startLine.Matches[0].Groups[1].Value).Add([TimeSpan]::FromSeconds(-3))
        $hp = Get-PosAt $hostLog $t0
        $gp = Get-PosAt $guestLogCopy $t0
        if ($hp -and $gp) {
            $d = [Math]::Sqrt([Math]::Pow($hp[0] - $gp[0], 2) + [Math]::Pow($hp[1] - $gp[1], 2) + [Math]::Pow($hp[2] - $gp[2], 2))
            $run += ("colocation host=({0}) guest=({1}) dist={2}m at trigger-3s" -f ($hp -join ','), ($gp -join ','), [Math]::Round($d, 2))
        } else {
            $run += "colocation: positions not found near the trigger"
        }
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    }
    if ($SaveTransfer) {
        # Hard preconditions for a save-transfer pair: the guest asked for the host's save and
        # applied it, it is in the same scene as the host, and it actually has a local party.
        $guestRequested = (Select-String -Path $guestLogCopy -Pattern 'save: request ' -Quiet) -eq $true
        $guestApplied = (Select-String -Path $guestLogCopy -Pattern 'save: apply done|save: applied ' -Quiet) -eq $true
        $hs = Select-String -Path $hostLog -Pattern 'sync: .*scene=(\S+)' | Select-Object -Last 1
        $gs = Select-String -Path $guestLogCopy -Pattern 'sync: .*scene=(\S+)' | Select-Object -Last 1
        $hostScene = if ($hs) { $hs.Matches[0].Groups[1].Value.Trim("'") } else { '' }
        $guestScene = if ($gs) { $gs.Matches[0].Groups[1].Value.Trim("'") } else { '' }
        # The save's own party line is authoritative (the encounter-start line can be logged
        # before CurrentPartyCharacters populates, which made party=[] on good transfers).
        $partyLine = Select-String -Path $guestLogCopy -Pattern "save: applied .*party='([^']*)'" | Select-Object -Last 1
        $party = if ($partyLine) { $partyLine.Matches[0].Groups[1].Value } else { '' }
        if (-not ($party -match '[A-Z]')) {
            $ctxLine = Select-String -Path $guestLogCopy -Pattern "apply (attempt|context) .*localParty=\[([^\]]*)\]" | Select-Object -Last 1
            if ($ctxLine) { $party = $ctxLine.Matches[0].Groups[2].Value }
        }
        $sameScene = ($hostScene -ne '' -and $guestScene -eq $hostScene)
        if (-not $sameScene -and $hostScene -ne '') {
            $landed = Select-String -Path $guestLogCopy -Pattern ("travel: landed .*scene='" + [regex]::Escape($hostScene) + "'") -Quiet
            $sameScene = $landed -eq $true
        }
        $hasParty = ($party -match '[A-Z]')
        $run += "savetransfer guestRequested=$guestRequested guestApplied=$guestApplied hostScene=$hostScene guestScene=$guestScene guestParty=[$party]"
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
        if (-not ($guestRequested -and $guestApplied -and $sameScene -and $hasParty)) {            $run += "FAILED: save-transfer preconditions - requested=$guestRequested applied=$guestApplied sameScene=$sameScene partyNonEmpty=$hasParty; not a co-op result"
            $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
            throw "PRECONDITION: save-transfer pair not citable (requested=$guestRequested applied=$guestApplied sameScene=$sameScene party=[$party])"
        }
    }
    # Preconditions for a citable PAIR: the host started the encounter itself, the guest adopted it,
    # and the participant list carries the players (not just the enemy). A run that fails these is
    # a harness fault, so it fails here instead of being reported as a co-op finding.
    if ($StoryOnly) {
        $run += "story_only=1"
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    } else {
    $hostStart = Select-String -Path $hostLog -Pattern "encounter: start epoch=\d+ name='([^']*)' (?:controller='[^']*' )?participants=\[([^\]]*)\]" | Select-Object -First 1
    $hostHosted = $null -ne $hostStart
    # The guest counts as adopted when its apply completed, in either the adopt-a-running branch or
    # the normal InitiateEncounter branch (apply done ... running=True).
    # Local-start runs never log 'apply done' (the guest owns its encounter): the host start is
    # recorded and the local encounter is then started/applied locally. Accept both forms.
    $guestAdopted = (Select-String -Path $guestLogCopy -Pattern 'encounter: start from host' -Quiet) -and
                    (((Select-String -Path $guestLogCopy -Pattern 'encounter: apply done' -Quiet) -eq $true) -or
                     ((Select-String -Path $guestLogCopy -Pattern 'local start applied epoch=|local-start: host start epoch=' -Quiet) -eq $true))
    $parts = if ($hostStart) { $hostStart.Matches[0].Groups[2].Value } else { '' }
    $hasPlayers = $parts -match 'P:'
    $run += "pre_host_started=$hostHosted pre_guest_adopted=$([bool]$guestAdopted) participants=[$parts]"
    # Red gate: if the host held a turn for more than 3 s, the guest must have held the same turn.
    $hostTurns = @(Select-String -Path $hostLog -Pattern "battle: state turn='([^']+)'" | ForEach-Object { $_.Matches[0].Groups[1].Value })
    $guestTurns = @(Select-String -Path $guestLogCopy -Pattern "battle: state turn='([^']+)'" | ForEach-Object { $_.Matches[0].Groups[1].Value })
    $gateOk = $true
    if ($hostTurns.Count -ge 6) {
        $want = $hostTurns[$hostTurns.Count - 1]
        if ($want -and ($guestTurns -notcontains $want)) { $gateOk = $false }
        $run += "turnegate hostLast='$want' hostSamples=$($hostTurns.Count) guestSamples=$($guestTurns.Count) guestHasIt=$($guestTurns -contains $want)"
    } else {
        $run += "turnegate skipped (host held a turn in only $($hostTurns.Count) samples)"
    }
    $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    if (-not ($hostHosted -and $guestAdopted -and $hasPlayers)) {
        $run += "FAILED: pair preconditions - hostStarted=$hostHosted guestAdopted=$guestAdopted playerParticipants=$hasPlayers participants=[$parts]; harness fault, not a co-op result"
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
        throw "PRECONDITION: pair run is not citable (hostStarted=$hostHosted guestAdopted=$guestAdopted players=$hasPlayers participants=[$parts])"
    }
    # Score the pair with the existing gate scorer when it is present.
    $qa = 'D:\seaofstars-online\tools\qa-battle.py'
    if (Test-Path $qa) {
        $qaArgs = @('--host', (Join-Path $Evidence 'host.plugin.log'), '--guest', (Join-Path $Evidence 'guest.plugin.log'))
        if ($ForcePeerHit) { $qaArgs += @('--forced-peer-hit', $ForcePeerHit) }
        $out = & python -I $qa @qaArgs 2>&1
        $out | Set-Content (Join-Path $Evidence 'qa-battle.out') -Encoding utf8
        $run += "qa_battle_exit=$LASTEXITCODE"
        $run | Set-Content (Join-Path $Evidence 'run.txt') -Encoding utf8
    }
    }
}
"evidence=$Evidence"
Get-Content (Join-Path $Evidence 'run.txt')




