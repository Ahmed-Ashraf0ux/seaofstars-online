# Installs Sea of Stars Online into a Sea of Stars folder.
#
#   powershell -ExecutionPolicy Bypass -File install.ps1 -GameDir "D:\Games\Sea of Stars"
#   powershell -ExecutionPolicy Bypass -File install.ps1                 # auto-detect, else prompt
#   powershell -ExecutionPolicy Bypass -File install.ps1 -Verify         # read-only check, writes nothing
#   powershell -ExecutionPolicy Bypass -File install.ps1 -Uninstall
#
# What it does: BepInEx 6 (IL2CPP, pinned build) if missing, this plugin + the real Steamworks
# steam_api64.dll next to it, steam_appid.txt = 480, and the BepInEx logging setting this IL2CPP
# build needs. No game files are modified or shipped. Uninstall with -Uninstall.
param(
    [string]$GameDir,
    [switch]$Uninstall,
    [switch]$Verify
)
$ErrorActionPreference = 'Stop'

$gameBuild = '2.0.58728'
# The exe this mod is built against (quoted in README.md). The hash is the build identity; the
# version string above is the label the docs use for the same build.
$gameExeSha = '8009B8C8F842E02C12F8576F3B3AEFCADDFC76048FE4D5233F5B5055BF08E427'
$bepInExZipName = 'BepInEx-Unity.IL2CPP-win-x64-6.0.0-pre.2.zip'
$bepInExZipSha = '616EC7EB06CF11B2A0000E8FCEF04D1B12BB58E84A2E0BDAC9523234FC193CEB'
$pluginDll = Join-Path $PSScriptRoot 'plugin\SeaOfStarsOnline.dll'
$nativeDll = Join-Path $PSScriptRoot 'plugin\native\steam_api64.dll'
$nativeSha = 'eb17909a76668cf9ae0b92a618a34a50f6c73d3a6787cb4dd8ce36a8b10bfb75'

# Finds a Steam-installed Sea of Stars without writing anything. Returns $null when none is found.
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
                # An unreadable library file is not fatal; the default location is still tried.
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

function Resolve-GameDir {
    param([string]$Given, [switch]$NoPrompt)
    if (-not $Given) {
        $recorded = Join-Path $PSScriptRoot 'install-location.txt'
        if (Test-Path $recorded) {
            $candidate = (Get-Content $recorded -Raw).Trim()
            if ($candidate -and (Test-Path (Join-Path $candidate 'SeaOfStars.exe'))) {
                Write-Host "using the recorded install: $candidate"
                return $candidate
            }
        }
        $found = Find-SeaOfStarsDir
        if ($found) {
            Write-Host "detected Sea of Stars: $found"
            return $found
        }
        if ($NoPrompt) { return $null }
        if ([Console]::IsInputRedirected) {
            throw 'Sea of Stars was not found in a Steam library. Pass -GameDir "<folder>".'
        }
        Write-Host 'Sea of Stars was not found in a Steam library.'
        $Given = Read-Host 'Enter the Sea of Stars folder (the one containing SeaOfStars.exe)'
    }
    $Given = $Given.Trim().Trim('"')
    if (-not $Given) { throw 'No game folder given.' }
    return $Given
}

# --- verify (read-only) -----------------------------------------------------------------------
if ($Verify) {
    Write-Host 'Sea of Stars Online - install verification (read-only)'
    Write-Host ''
    $resolved = Resolve-GameDir -Given $GameDir -NoPrompt
    if (-not $resolved) {
        Write-Host 'RESULT: FAIL - no Sea of Stars install found in a Steam library.'
        Write-Host 'Pass the folder explicitly: install.ps1 -Verify -GameDir "<folder>"'
        exit 1
    }
    $GameDir = $resolved
    $pluginDir = Join-Path $GameDir 'BepInEx\plugins\SeaOfStarsOnline'
    $configDir = Join-Path $GameDir 'BepInEx\config'
    Write-Host "Game folder: $GameDir"

    $exe = Join-Path $GameDir 'SeaOfStars.exe'
    if (-not (Test-Path $exe)) {
        Write-Host "[FAIL] SeaOfStars.exe not found in $GameDir"
        Write-Host 'RESULT: FAIL - this folder is not a Sea of Stars install; nothing was written.'
        exit 1
    }

    $results = New-Object System.Collections.Generic.List[object]
    function Add-Check {
        param([bool]$Ok, [string]$Name, [string]$Detail)
        $label = if ($Ok) { 'PASS' } else { 'FAIL' }
        Write-Host ("[{0}] {1}: {2}" -f $label, $Name, $Detail)
        $script:results.Add([pscustomobject]@{ Ok = $Ok; Name = $Name })
    }

    $exeItem = Get-Item $exe
    Add-Check $true 'game executable' ("$($exeItem.FullName) ($('{0:N0}' -f $exeItem.Length) bytes)")
    $exeHash = (Get-FileHash $exe -Algorithm SHA256).Hash
    Add-Check ($exeHash -eq $gameExeSha) 'game build SHA-256' $(if ($exeHash -eq $gameExeSha) { "$exeHash (matches the pinned build)" } else { "$exeHash (expected $gameExeSha for build $gameBuild)" })
    $product = $exeItem.VersionInfo.ProductVersion
    if ($product -and $product -like '*2021.3.25f1*') {
        Write-Host "[INFO] exe product version: $product (expected Unity 2021.3.25f1 for build $gameBuild)"
    } else {
        Write-Host "[INFO] exe product version: $(if ($product) { $product } else { 'unknown' }) (expected Unity 2021.3.25f1 for build $gameBuild)"
    }
    if ($exeHash -ne $gameExeSha) {
        Write-Host "[INFO] game build $gameBuild could not be confirmed: this mod is pinned to that exe SHA-256."
    }

    $core = Join-Path $GameDir 'BepInEx\core\BepInEx.Unity.IL2CPP.dll'
    $doorstop = Join-Path $GameDir 'winhttp.dll'
    $bepOk = (Test-Path $core) -and (Test-Path $doorstop)
    Add-Check $bepOk 'BepInEx 6 loader' $(if ($bepOk) { "core + winhttp.dll present" } elseif (-not (Test-Path $core)) { "missing $core" } else { "missing $doorstop" })

    $installedPlugin = Join-Path $pluginDir 'SeaOfStarsOnline.dll'
    Add-Check (Test-Path $installedPlugin) 'mod plugin' $(if (Test-Path $installedPlugin) { $installedPlugin } else { "missing $installedPlugin" })

    if (Test-Path $installedPlugin) {
        if (Test-Path $pluginDll) {
            $installedHash = (Get-FileHash $installedPlugin -Algorithm SHA256).Hash
            $packageHash = (Get-FileHash $pluginDll -Algorithm SHA256).Hash
            Add-Check ($installedHash -eq $packageHash) 'plugin matches this package' $(if ($installedHash -eq $packageHash) { 'same build' } else { "installed $installedHash, package $packageHash (re-run Install.cmd)" })
        } else {
            Write-Host '[WARN] package plugin not next to install.ps1; skipped the installed-vs-package comparison.'
        }
    }

    $installedNative = Join-Path $pluginDir 'native\steam_api64.dll'
    if (Test-Path $installedNative) {
        $nativeHash = (Get-FileHash $installedNative -Algorithm SHA256).Hash
        Add-Check ($nativeHash -eq $nativeSha) 'native steam_api64.dll' $(if ($nativeHash -eq $nativeSha) { "$nativeHash (pinned)" } else { "$nativeHash (expected $nativeSha)" })
    } else {
        Add-Check $false 'native steam_api64.dll' "missing $installedNative"
    }

    $appId = Join-Path $GameDir 'steam_appid.txt'
    if (Test-Path $appId) {
        $appIdValue = (Get-Content $appId -Raw).Trim()
        Add-Check ($appIdValue -eq '480') 'steam_appid.txt' $(if ($appIdValue -eq '480') { '480 (Spacewar)' } else { "'$appIdValue' (expected 480)" })
    } else {
        Add-Check $false 'steam_appid.txt' "missing $appId"
    }

    $cfg = Join-Path $configDir 'BepInEx.cfg'
    if (Test-Path $cfg) {
        $cfgText = Get-Content $cfg -Raw
        if ($cfgText -match '(?m)^\s*UnityLogListening\s*=\s*true') {
            Write-Host '[WARN] BepInEx.cfg has UnityLogListening = true; this IL2CPP build needs false. Re-run Install.cmd.'
        } else {
            Write-Host '[INFO] BepInEx.cfg: UnityLogListening is not true'
        }
    } else {
        Write-Host "[WARN] BepInEx.cfg not found at $cfg; Install.cmd creates it with UnityLogListening = false."
    }

    $failed = @($results | Where-Object { -not $_.Ok }).Count
    $passed = $results.Count - $failed
    Write-Host ''
    if ($failed -eq 0) {
        Write-Host "RESULT: PASS ($passed/$($results.Count) checks) - this folder is ready."
        exit 0
    }
    if (($exeHash -eq $gameExeSha) -and (-not $bepOk) -and -not (Test-Path $installedPlugin)) {
        Write-Host "VERDICT: game build $gameBuild is correct, but the mod is not installed. Run Install.cmd."
    } elseif ($exeHash -ne $gameExeSha) {
        Write-Host "VERDICT: wrong game build. This package supports $gameBuild only (exe SHA-256 $gameExeSha)."
    } else {
        Write-Host 'VERDICT: the install is incomplete or damaged. Run Install.cmd again.'
    }
    Write-Host "RESULT: FAIL ($passed/$($results.Count) checks passed) - nothing was written."
    exit 1
}

# --- install / uninstall ----------------------------------------------------------------------
$GameDir = Resolve-GameDir -Given $GameDir
if (-not $GameDir) { throw 'No game folder given.' }
$pluginDir = Join-Path $GameDir 'BepInEx\plugins\SeaOfStarsOnline'
$configDir = Join-Path $GameDir 'BepInEx\config'
$pluginDll = Join-Path $PSScriptRoot 'plugin\SeaOfStarsOnline.dll'
$nativeDll = Join-Path $PSScriptRoot 'plugin\native\steam_api64.dll'

if (-not (Test-Path (Join-Path $GameDir 'SeaOfStars.exe'))) {
    throw "SeaOfStars.exe not found in $GameDir"
}

if ($Uninstall) {
    if (Test-Path $pluginDir) { Remove-Item $pluginDir -Recurse -Force }
    Write-Host "Removed $pluginDir. BepInEx itself is left in place; delete winhttp.dll and the BepInEx folder to remove it too."
    return
}

$exe = Join-Path $GameDir 'SeaOfStars.exe'
$exeHash = (Get-FileHash $exe -Algorithm SHA256).Hash
if ($exeHash -ne $gameExeSha) {
    Write-Host "WARNING: this is not the pinned build $gameBuild (exe SHA-256 $exeHash, expected $gameExeSha)."
    Write-Host 'The mod may fail to load or behave differently. Continue only if you accept that.'
}

if (-not (Test-Path (Join-Path $GameDir 'BepInEx\core\BepInEx.Unity.IL2CPP.dll'))) {
    $zipPath = Join-Path $PSScriptRoot $bepInExZipName
    if (-not (Test-Path $zipPath)) { $zipPath = Join-Path $PSScriptRoot (Join-Path 'tools' $bepInExZipName) }
    if (-not (Test-Path $zipPath)) { $zipPath = Join-Path $PSScriptRoot 'tools\bepinex.zip' }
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

# The Play shortcuts read this instead of guessing. Best effort: a read-only package folder is fine.
try {
    Set-Content -Path (Join-Path $PSScriptRoot 'install-location.txt') -Value $GameDir -Encoding utf8 -ErrorAction Stop
} catch {
    Write-Host "note: could not record the install location next to the package ($($_.Exception.Message)); the Play shortcuts will auto-detect."
}

Write-Host 'Installed.'
Write-Host 'Host: run the game, load a save, press F9.'
Write-Host 'Friend: run the game, load the same save, press F10 (lobby id from the host log/config folder).'
Write-Host "Logs: $configDir\seaofstars-online\plugin.log"
