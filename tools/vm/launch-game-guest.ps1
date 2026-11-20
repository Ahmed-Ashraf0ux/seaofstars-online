# Launches the guest game copy inside the VM through a scheduled task with an interactive token.
# PowerShell Direct runs in session 0, so a plain Start-Process would be invisible to Steam and to
# the game; the /IT task runs in the logged-on console session (session 1). The window is started
# minimized and is never raised, restored or focused.
#
#   powershell -ExecutionPolicy Bypass -File tools\vm\launch-game-guest.ps1 -Lobby 123 -PlayerIndex 1
param(
    [Parameter(Mandatory = $true)][string]$Lobby,
    [int]$PlayerIndex = 1,
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [string]$GameDir = 'C:\SOSGame',
    [switch]$ScriptMove,
    [int]$VerifySeconds = 8,
    [string]$Log = 'D:\seaofstars-online\local\vm-launch-game.log'
)
$ErrorActionPreference = 'Continue'
Import-Module Hyper-V
function Say([string]$m) { $l = "$(Get-Date -Format HH:mm:ss) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "launch guest game $(Get-Date -Format o)"

$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
$result = Invoke-Command -VMName $Name -Credential $cred `
    -ArgumentList $Lobby, $PlayerIndex, $GameDir, [bool]$ScriptMove, $VerifySeconds, $Password -ScriptBlock {
    param($lobby, $index, $gameDir, $scriptMove, $verifySeconds, $password)
    $o = [ordered]@{}
    $cmdPath = Join-Path $gameDir 'launch-guest.cmd'
    if (-not (Test-Path $gameDir)) { New-Item -ItemType Directory -Force -Path $gameDir | Out-Null }

    $lines = @(
        '@echo off',
        'set "SOSO_TRANSPORT=steam"',
        'set "SOSO_HOST="',
        'set "SOSO_TEST_WINDOW=1"',
        'set "SOSO_LOAD_SLOT=0"',
        'set "SOSO_NO_OVERLAY=1"',
        "set `"SOSO_JOIN=$lobby`"",
        "set `"SOSO_PLAYER_INDEX=$index`""
    )
    if ($scriptMove) { $lines += 'set "SOSO_SCRIPT_MOVE=1"' }
    $lines += ('start "" /min "' + $gameDir + '\SeaOfStars.exe" -screen-fullscreen 0 -screen-width 1024 -screen-height 576')
    Set-Content -Path $cmdPath -Value $lines -Encoding ASCII
    $o.cmd = $cmdPath

    Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
    & schtasks /End /TN SOSGame 2>&1 | Out-Null
    & schtasks /Delete /TN SOSGame /F 2>&1 | Out-Null

    $runUser = "$env:COMPUTERNAME\$user"
    $tr = '"' + $cmdPath + '"'
    $create = (& schtasks /Create /TN SOSGame /TR $tr /SC ONCE /ST 23:59 /RU $runUser /IT /F 2>&1) -join ' | '
    $o.createCode = $LASTEXITCODE
    if ($LASTEXITCODE -ne 0) {
        # Some images require an explicit password for /IT; retry with the lab credential.
        $create = (& schtasks /Create /TN SOSGame /TR $tr /SC ONCE /ST 23:59 /RU $runUser /RP $password /IT /F 2>&1) -join ' | '
        $o.createCode = $LASTEXITCODE
    }
    $o.create = $create
    $o.run = ((& schtasks /Run /TN SOSGame 2>&1) -join ' | ')

    for ($i = 0; $i -lt $verifySeconds; $i++) {
        Start-Sleep -Seconds 1
        $p = Get-Process -Name SeaOfStars -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($p) { break }
    }
    $o.proc = if ($p) { "pid=$($p.Id) session=$($p.SessionId)" } else { 'not running' }
    $o.logdir = Join-Path $gameDir 'BepInEx\config\seaofstars-online'
    $o
}

$result.GetEnumerator() | ForEach-Object { Say ("guest.$($_.Key) = $($_.Value)") }
if (-not $result) { exit 1 }
$procValue = ''
try { $procValue = [string]$result['proc'] } catch { }
if ($procValue -notlike 'pid=*') { Say 'guest game did not appear; see the launch log above'; exit 1 }
