# Installs Sea of Stars Online into a Sea of Stars folder.
#
#   powershell -ExecutionPolicy Bypass -File install.ps1 -GameDir "D:\Games\Sea of Stars"
#
# What it does: BepInEx 6 (IL2CPP, pinned build) if missing, this plugin + the real Steamworks
# steam_api64.dll next to it, steam_appid.txt = 480, and the BepInEx logging setting this IL2CPP
# build needs. No game files are modified or shipped. Uninstall with -Uninstall.
param(
    [Parameter(Mandatory = $true)][string]$GameDir,
    [switch]$Uninstall
)
$ErrorActionPreference = 'Stop'

$bepInExZipName = 'BepInEx-Unity.IL2CPP-win-x64-6.0.0-pre.2.zip'
$bepInExZipSha = '616EC7EB06CF11B2A0000E8FCEF04D1B12BB58E84A2E0BDAC9523234FC193CEB'
$pluginDll = Join-Path $PSScriptRoot 'plugin\SeaOfStarsOnline.dll'
$nativeDll = Join-Path $PSScriptRoot 'plugin\native\steam_api64.dll'
$nativeSha = 'eb17909a76668cf9ae0b92a618a34a50f6c73d3a6787cb4dd8ce36a8b10bfb75'
$pluginDir = Join-Path $GameDir 'BepInEx\plugins\SeaOfStarsOnline'
$configDir = Join-Path $GameDir 'BepInEx\config'

if (-not (Test-Path (Join-Path $GameDir 'SeaOfStars.exe'))) {
    throw "SeaOfStars.exe not found in $GameDir"
}

if ($Uninstall) {
    if (Test-Path $pluginDir) { Remove-Item $pluginDir -Recurse -Force }
    Write-Host "Removed $pluginDir. BepInEx itself is left in place; delete winhttp.dll and the BepInEx folder to remove it too."
    return
}

if (-not (Test-Path (Join-Path $GameDir 'BepInEx\core\BepInEx.Unity.IL2CPP.dll'))) {
    $zipPath = Join-Path $PSScriptRoot $bepInExZipName
    if (-not (Test-Path $zipPath)) {
        # No package next to the script: fetch the pinned build from BepInEx's official build server.
        $zipPath = Join-Path $env:TEMP $bepInExZipName
        $url = 'https://github.com/BepInEx/BepInEx/releases/download/v6.0.0-pre.2/BepInEx-Unity.IL2CPP-win-x64-6.0.0-pre.2.zip'
        Write-Host "downloading $url"
        Invoke-WebRequest -Uri $url -OutFile $zipPath -UseBasicParsing
    }
    $hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash
    if ($hash -ne $bepInExZipSha) { throw "BepInEx zip hash mismatch: $hash (want $bepInExZipSha)" }
    Expand-Archive -Path $zipPath -DestinationPath $GameDir -Force
    Write-Host 'BepInEx 6 installed'
}

foreach ($file in @($pluginDll, $nativeDll)) {
    if (-not (Test-Path $file)) { throw "package incomplete, missing $file" }
}
$hash = (Get-FileHash $nativeDll -Algorithm SHA256).Hash
if ($hash -ne $nativeSha) { throw "steam_api64.dll hash mismatch: $hash" }

New-Item -ItemType Directory -Force -Path (Join-Path $pluginDir 'native') | Out-Null
Copy-Item $pluginDll $pluginDir -Force
Copy-Item $nativeDll (Join-Path $pluginDir 'native') -Force

# Spacewar: both players appear as AppID 480 to Steam, no ownership needed.
Set-Content -Path (Join-Path $GameDir 'steam_appid.txt') -Value '480' -NoNewline -Encoding ascii

# This IL2CPP build's chainloader dies in Il2CppInterop when Unity's log listener is on.
$cfg = Join-Path $configDir 'BepInEx.cfg'
if (Test-Path $cfg) {
    $lines = Get-Content $cfg
    $patched = $false
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^UnityLogListening\s*=') { $lines[$i] = 'UnityLogListening = false'; $patched = $true }
    }
    if (-not $patched) { $lines += @('', '[Logging]', 'UnityLogListening = false') }
    $lines | Set-Content $cfg -Encoding utf8
} else {
    New-Item -ItemType Directory -Force -Path $configDir | Out-Null
    "[Logging]`r`n`r`nUnityLogListening = false`r`n" | Set-Content $cfg -Encoding utf8
}

Write-Host 'Installed.'
Write-Host 'Host: run the game, load a save, press F9.'
Write-Host 'Friend: run the game, load the same save, press F10 (lobby id from the host log/config folder).'
Write-Host "Logs: $configDir\seaofstars-online\plugin.log"
