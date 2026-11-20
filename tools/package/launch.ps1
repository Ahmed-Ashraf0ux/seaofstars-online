# Starts Sea of Stars for the shipping mod, with no lab switches.
# Called by "Play Host.cmd" and "Play Join.cmd". The only setting this touches is
# steam_appid.txt = 480 (Spacewar), as a file in the game folder; no SOSO_* variables are set.
param(
    [ValidateSet('Host', 'Join')][string]$Mode = 'Host'
)
$ErrorActionPreference = 'Stop'

function Find-SeaOfStarsDir {
    $libs = New-Object System.Collections.Generic.List[string]
    $roots = New-Object System.Collections.Generic.List[string]
    foreach ($key in @('HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKLM:\SOFTWARE\Valve\Steam')) {
        try {
            $props = Get-ItemProperty -Path $key -ErrorAction Stop
            foreach ($name in @('SteamPath', 'InstallPath')) {
                $value = $props.$name
                if ($value) {
                    $root = ($value -replace '/', '\')
                    if (-not $roots.Contains($root)) { $roots.Add($root) }
                }
            }
        } catch {
            # Missing key or no read access: try the next one.
        }
    }
    foreach ($root in $roots) {
        if (-not $libs.Contains($root)) { $libs.Add($root) }
        $vdf = Join-Path $root 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            try {
                $text = Get-Content $vdf -Raw
                foreach ($m in [regex]::Matches($text, '"path"\s+"([^"]+)"')) {
                    $lib = $m.Groups[1].Value -replace '\\\\', '\' -replace '/', '\'
                    if (-not $libs.Contains($lib)) { $libs.Add($lib) }
                }
            } catch {
                # The default location is still tried.
            }
        }
    }
    $libs.Add('C:\Program Files (x86)\Steam')
    foreach ($lib in $libs) {
        $candidate = Join-Path $lib 'steamapps\common\Sea of Stars'
        if (Test-Path (Join-Path $candidate 'SeaOfStars.exe')) { return $candidate }
    }
    return $null
}

$gameDir = $null
$recorded = Join-Path $PSScriptRoot 'install-location.txt'
if (Test-Path $recorded) {
    $candidate = (Get-Content $recorded -Raw).Trim()
    if ($candidate -and (Test-Path (Join-Path $candidate 'SeaOfStars.exe'))) { $gameDir = $candidate }
}
if (-not $gameDir) { $gameDir = Find-SeaOfStarsDir }
if (-not $gameDir) {
    if ([Console]::IsInputRedirected) { throw 'Sea of Stars not found. Run Install.cmd first, or pass the folder to install.ps1.' }
    Write-Host 'Sea of Stars was not found in a Steam library.'
    $gameDir = (Read-Host 'Enter the Sea of Stars folder (the one containing SeaOfStars.exe)').Trim().Trim('"')
}
if (-not $gameDir -or -not (Test-Path (Join-Path $gameDir 'SeaOfStars.exe'))) {
    throw "SeaOfStars.exe not found in '$gameDir'. Run Install.cmd first."
}

# Shipping setting: the game must initialize Steam as Spacewar (AppID 480), so it is launched
# directly with this file present rather than through the Steam client.
$appIdPath = Join-Path $gameDir 'steam_appid.txt'
$needAppId = $true
if (Test-Path $appIdPath) {
    $current = (Get-Content $appIdPath -Raw)
    if ($current -and $current.Trim() -eq '480') { $needAppId = $false }
}
if ($needAppId) {
    try {
        Set-Content -Path $appIdPath -Value '480' -NoNewline -Encoding ascii -ErrorAction Stop
        Write-Host 'wrote steam_appid.txt = 480'
    } catch {
        Write-Warning "Could not write $appIdPath ($($_.Exception.Message)). Run Install.cmd again as administrator."
    }
}

# A player may have a lab shell open; strip every SOSO_* switch so none leaks into the game.
Get-ChildItem Env: | Where-Object { $_.Name -like 'SOSO_*' } | ForEach-Object {
    Remove-Item ("Env:" + $_.Name) -ErrorAction SilentlyContinue
}

if (-not (Get-Process steam -ErrorAction SilentlyContinue)) {
    Write-Warning 'Steam does not appear to be running. Sign in to Steam first: without it the game cannot create or join a lobby.'
}

Write-Host ''
if ($Mode -eq 'Host') {
    Write-Host 'HOST'
    Write-Host '  1. In the game, load the save you want to play and stand in the area.'
    Write-Host '  2. Press F9 to create the friends-only lobby.'
    Write-Host "  3. The lobby id is written to:"
    Write-Host "       $(Join-Path $gameDir 'BepInEx\config\seaofstars-online\endpoint.txt')"
    Write-Host "     (and to the plugin log). Send it to your friend."
    Write-Host '  4. F11 leaves the session.'
    Write-Host ''
    Write-Host 'Your Steam account must be signed in, and your friend must be on your Steam friends list.'
} else {
    Write-Host 'JOIN'
    Write-Host '  1. Ask the host for the lobby id.'
    Write-Host '  2. Save it in %TEMP%\seaofstars-online\join.txt, or copy it to the clipboard.'
    Write-Host '  3. In the game, load the same save as the host and stand in the same area.'
    Write-Host '  4. Press F10 to join.'
    Write-Host '  5. F11 leaves the session.'
    Write-Host ''
    Write-Host 'Steam must be signed in, and the host must have you on their Steam friends list.'
}
Write-Host ''

$exe = Join-Path $gameDir 'SeaOfStars.exe'
$process = Start-Process -FilePath $exe -WorkingDirectory $gameDir -PassThru
Write-Host "started SeaOfStars.exe (pid $($process.Id)) from $gameDir"
