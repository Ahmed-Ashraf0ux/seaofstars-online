# One-command human slot for the timed QTE. Starts ONE visible copy with the hook-only
# instrumentation (SOSO_DEBUG_TIMED_HOOK=1), serves the Elder contact save, waits for the timed
# window, prints one instruction line, and then stops touching the machine. It never presses a
# key and never kills the game; the owner plays and we read the log afterwards.
#
#   powershell -ExecutionPolicy Bypass -File tools\human-timed-slot.ps1
param(
    [string]$GameDir = 'D:\sos-game',
    [string]$ElderSave = 'D:\seaofstars-online\local\save-lab\slot0-elder-cp0.sos',
    [int]$WaitSeconds = 240
)
$ErrorActionPreference = 'Stop'

$games = @(Get-Process SeaOfStars -ErrorAction SilentlyContinue)
if ($games.Count -gt 0) { throw "REFUSED: SeaOfStars already running (pid $($games.Id -join ',')); close it first" }
$leasePath = 'D:\seaofstars-online\local\game.lease'
if (Test-Path $leasePath) {
    $lease = $null
    try { $lease = Get-Content $leasePath -Raw | ConvertFrom-Json } catch { }
    if ($lease -and $lease.pid -and (Get-Process -Id ([int]$lease.pid) -ErrorAction SilentlyContinue)) {
        throw "REFUSED: lease held by $($lease.holder) pid $($lease.pid)"
    }
    throw "REFUSED: game.lease present (holder='$($lease.holder)'); remove it explicitly if the run is gone"
}

$built = 'D:\seaofstars-online\plugin\SeaOfStarsOnline.dll'
$builtHash = (Get-FileHash $built -Algorithm SHA256).Hash
$dst = Join-Path $GameDir 'BepInEx\plugins\SeaOfStarsOnline\SeaOfStarsOnline.dll'
Copy-Item $built $dst -Force
if ((Get-FileHash $dst -Algorithm SHA256).Hash -ne $builtHash) { throw "REFUSED: deployed DLL hash differs from built $builtHash" }

if (-not (Test-Path $ElderSave)) { throw "REFUSED: Elder save missing at $ElderSave" }
$saves = Join-Path $env:USERPROFILE 'AppData\LocalLow\Sabotage Studio\Sea of Stars'
Copy-Item $ElderSave (Join-Path $saves 'SOS_SaveSlot0.sos') -Force

$log = Join-Path $GameDir 'BepInEx\config\seaofstars-online\plugin.log'
Remove-Item $log -Force -ErrorAction SilentlyContinue
$envs = @{
    SOSO_TRANSPORT = 'mock'; SOSO_SLOT = '1'; SOSO_HOST = '1'; SOSO_LOAD_SLOT = '0'
    SOSO_TEST_WINDOW = '1'; SOSO_DEBUG_TIMED_HOOK = '1'
}
foreach ($k in $envs.Keys) { Set-Item -Path ("env:" + $k) -Value ([string]$envs[$k]) }
try {
    $proc = Start-Process -FilePath (Join-Path $GameDir 'SeaOfStars.exe') -WorkingDirectory $GameDir `
        -ArgumentList '-screen-fullscreen', '0', '-screen-width', '1280', '-screen-height', '720' `
        -WindowStyle Normal -PassThru
} finally {
    foreach ($k in $envs.Keys) { Remove-Item -Path ("env:" + $k) -ErrorAction SilentlyContinue }
}

# Hold the lab lease against the game's own pid so other gates refuse while the owner plays.
(@{ holder = 'human-timed-slot'; pid = $proc.Id; started = (Get-Date -Format o); build = $builtHash } |
    ConvertTo-Json -Compress) | Set-Content $leasePath -Encoding utf8

$deadline = (Get-Date).AddSeconds($WaitSeconds)
$sawHook = $false
$sawWindow = $false
while ((Get-Date) -lt $deadline) {
    if (Test-Path $log) {
        if (-not $sawHook -and (Select-String -Path $log -Pattern 'timing: hook type=' -Quiet)) { $sawHook = $true }
        if ($sawHook -and -not $sawWindow -and (Select-String -Path $log -Pattern 'timing: window open' -Quiet)) { $sawWindow = $true; break }
    }
    if ($proc.HasExited) { break }
    Start-Sleep -Seconds 2
}

if ($sawWindow) {
    Write-Host "HUMAN SLOT READY: in the Sea of Stars window press Confirm once when the timed-hit indicator appears on Valere's attack (~0.13 s window); watch $log for 'timing: read ... action=...' lines. Do not run another copy; leave the game running."
} elseif ($sawHook) {
    Write-Host "HUMAN SLOT READY (no window yet): the fight is loading/running in the Sea of Stars window; walk forward into the Elder contact if needed, then press Confirm once when the timed-hit indicator appears; watch $log for 'timing: read ... action=...'. Do not run another copy; leave the game running."
} else {
    Write-Host "HUMAN SLOT STARTED but no hook line yet; leave the game running and watch $log. Do not run another copy."
}
