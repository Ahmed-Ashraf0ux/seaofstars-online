param(
    [string]$Evidence = 'D:\seaofstars-online\local\qa\timed-run',
    [int]$Seconds = 175,
    [string]$Scenario = 'D:\seaofstars-online\tools\bot-scenarios\elder-confirm.json',
    [switch]$HookOnly,
    [switch]$Hold
)
$ErrorActionPreference = 'Stop'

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
$log = 'D:\sos-game\BepInEx\config\seaofstars-online\plugin.log'
Remove-Item $log -Force -ErrorAction SilentlyContinue
$started = Get-Date
$run = @(
    "run-timed-probe $(Get-Date -Format o)",
    "dll=$builtHash",
    "scenario=$Scenario",
    "seconds=$Seconds"
)

$envs = @{
    SOSO_TRANSPORT = 'mock'; SOSO_SLOT = '1'; SOSO_HOST = '1'; SOSO_LOAD_SLOT = '0'
    SOSO_TEST_WINDOW = '1'; SOSO_UI_PROBE = '1'; SOSO_SCRIPT_FILE = $Scenario
}
if ($Hold) {
    $envs['SOSO_DEBUG_TIMED'] = '1'
    $envs['SOSO_DEBUG_TIMED_HOLD'] = '1'
    $envs['SOSO_DEBUG_TIMED_READS'] = '1'
    $envs['SOSO_DEBUG_TIMED_HOOK'] = '1'
} elseif ($HookOnly) {
    $envs['SOSO_DEBUG_TIMED_HOOK'] = '1'
} else {
    $envs['SOSO_DEBUG_TIMED'] = '1'
}
foreach ($k in $envs.Keys) { Set-Item -Path ("env:" + $k) -Value ([string]$envs[$k]) }
try {
    $proc = Start-Process -FilePath 'D:\sos-game\SeaOfStars.exe' -WorkingDirectory 'D:\sos-game' `
        -ArgumentList '-screen-fullscreen', '0', '-screen-width', '1024', '-screen-height', '576' `
        -WindowStyle Minimized -PassThru
} finally {
    foreach ($k in $envs.Keys) { Remove-Item -Path ("env:" + $k) -ErrorAction SilentlyContinue }
}
$run += "pid=$($proc.Id)"
Start-Sleep -Seconds $Seconds
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1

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
"evidence=$Evidence"
Get-Content (Join-Path $Evidence 'run.txt')
