param([string]$GameDir = 'D:\sos-game')
$ErrorActionPreference = 'Stop'
$log = Join-Path $GameDir 'BepInEx\config\seaofstars-online\plugin.log'
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
$env:SOSO_TEST_WINDOW = '1'; $env:SOSO_LOAD_SLOT = '0'
$env:SOSO_TRANSPORT = 'mock'; $env:SOSO_SLOT = '1'; $env:SOSO_HOST = '1'
$p = Start-Process -FilePath (Join-Path $GameDir 'SeaOfStars.exe') -WorkingDirectory $GameDir `
    -ArgumentList '-screen-fullscreen','0','-screen-width','1024','-screen-height','576' -WindowStyle Minimized -PassThru
for ($i = 0; $i -lt 45; $i++) {
    Start-Sleep -Seconds 2
    if ($p.HasExited) { "exited early"; break }
    $inGame = (Test-Path $log) -and (Select-String -Path $log -Pattern "coop: entered map 'Mooncradle" -Quiet)
    "t=$($i*2)s in-game=$inGame"
    if ($inGame) { break }
}
if (Test-Path $log) { Select-String -Path $log -Pattern 'auto: LoadSaveSlot' | Select-Object -First 2 | ForEach-Object { $_.Line } }
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
"stopped"
