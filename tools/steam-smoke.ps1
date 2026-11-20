# Real Steam path, one account, one minimized copy: init, lobby create, lobby id.
# Times out quietly; never focuses or un-minimizes a window.
param([string]$GameDir = 'D:\sos-game')
$ErrorActionPreference = 'Stop'
$log = Join-Path $GameDir 'BepInEx\config\seaofstars-online\plugin.log'
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
$env:SOSO_TEST_WINDOW = '1'; $env:SOSO_LOAD_SLOT = '0'; $env:SOSO_HOST = '1'; $env:SOSO_NO_OVERLAY = '1'
Remove-Item Env:SOSO_TRANSPORT -ErrorAction SilentlyContinue
$p = Start-Process -FilePath (Join-Path $GameDir 'SeaOfStars.exe') -WorkingDirectory $GameDir `
    -ArgumentList '-screen-fullscreen','0','-screen-width','1024','-screen-height','576' -WindowStyle Minimized -PassThru
$done = $false
for ($i = 0; $i -lt 45; $i++) {
    Start-Sleep -Seconds 2
    if ($p.HasExited) { "exited early"; break }
    $p.Refresh(); [void]$p.MainWindowHandle
    if ((Test-Path $log) -and (Select-String -Path $log -Pattern 'steam: lobby created' -Quiet)) { $done = $true; break }
    if ((Test-Path $log) -and (Select-String -Path $log -Pattern 'Steam unavailable|steam: .*failed' -Quiet)) { break }
}
"lobby created: $done"
if (Test-Path $log) { Select-String -Path $log -Pattern 'transport: steam|steam:' | ForEach-Object { $_.Line } }
$endpoint = Join-Path $GameDir 'BepInEx\config\seaofstars-online\endpoint.txt'
if (Test-Path $endpoint) { "--- endpoint"; Get-Content $endpoint }
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
"stopped"
