# Runs one acceptance gate and writes its artefacts under local\qa\.
#   powershell -File tools\gate.ps1 -Gate A
#   powershell -File tools\gate.ps1 -Gate loss -Loss 10 -DelayMs 80
# The Gate A harness lives verbatim at local\pre-s6-original\ (never edited); this wrapper only
# records stdout so a RESULT line exists as a file, not as a sentence in a report.
param(
    [string]$Gate = 'A',
    [int]$Loss = 0,
    [int]$DelayMs = 0,
    [string]$HostLog   = 'D:\sos-game\BepInEx\config\seaofstars-online\plugin.log',
    [string]$ClientLog = 'D:\sos-game2\BepInEx\config\seaofstars-online\plugin.log',
    [string]$HostDir   = 'D:\sos-game',
    [string]$ClientDir = 'D:\sos-game2'
)

. (Join-Path $PSScriptRoot 'game-lease.ps1')
$leaseBuild = ''
try { $leaseBuild = (& git -C (Split-Path $PSScriptRoot -Parent) rev-parse --short HEAD 2>$null) } catch { }
$lease = Enter-GameLease -Holder 'gate.ps1' -Build $leaseBuild
if (-not $lease) { exit 2 }

$ErrorActionPreference = 'Continue'
$root = 'D:\seaofstars-online'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$dir = Join-Path $root 'local\qa'
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$harnessOut = Join-Path $dir "$Gate-$stamp.harness.log"
$qaOut = Join-Path $dir "$Gate-$stamp.qa.out"

# Mock gates and a running lab VM do not mix: the host copies freeze right after
# TitleScreen.OnContinue() at the save load while the guest Steam client is up. Fail fast instead
# of producing a 0/8 that looks like a code failure.
$vmFlag = Join-Path 'D:\seaofstars-online\local' 'vm-running.flag'
if (Test-Path $vmFlag) {
    Write-Host 'REFUSED: the lab VM is flagged as running. Stop it first (local\stop-vm.ps1) and rerun.'
    exit 3
}
if (Get-Process vmwp -ErrorAction SilentlyContinue) {
    Write-Host 'note: vmwp exists; on this host it is always present, so the flag decides, not the process.'
}
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2

$args2 = @('-NoProfile','-ExecutionPolicy','Bypass','-File', (Join-Path $root 'local\pre-s6-original\two-client.ps1'), '-ScriptMove')
if ($Loss -gt 0) { $args2 += @('-Loss', $Loss) }
if ($DelayMs -gt 0) { $args2 += @('-DelayMs', $DelayMs) }
& powershell @args2 *>&1 | Tee-Object -FilePath $harnessOut | Select-Object -Last 3

& python -I (Join-Path $root 'local\pre-s6-original\qa-two-client.py') --host $HostLog --client $ClientLog 2>&1 |
    Tee-Object -FilePath $qaOut | Select-Object -Last 6
$code = $LASTEXITCODE

# keep the plugin logs that produced this result next to it
Copy-Item $HostLog   (Join-Path $dir "$Gate-$stamp.host.log")   -Force -ErrorAction SilentlyContinue
Copy-Item $ClientLog (Join-Path $dir "$Gate-$stamp.guest.log")  -Force -ErrorAction SilentlyContinue
"artefacts: $qaOut"
"artefacts: $harnessOut"

# Harmony guard: a gate that ran with zero patches must never print a RESULT.
$harmonyBad = @(Select-String -Path $HostLog,$ClientLog -Pattern 'PATCHALL FAILED|INPUT PATCHES MISSING' -ErrorAction SilentlyContinue)
if ($harmonyBad.Count -gt 0) {
    'HARMONY: PATCHALL FAILED - refusing to report a RESULT'
    $harmonyBad | ForEach-Object { $_.Line } | Select-Object -First 3
    Exit-GameLease $lease
    exit 3
}
Exit-GameLease $lease
exit $code
