# Builds the installable package: out\SeaOfStarsOnline-<version>.zip
#
#   powershell -ExecutionPolicy Bypass -File tools\package.ps1
#   powershell -ExecutionPolicy Bypass -File tools\package.ps1 -Version 0.2.0
#
# The package contains a Release plugin build, plugin\native\steam_api64.dll, the pinned BepInEx zip
# from tools\, install.ps1, the Install/Uninstall/Play launchers and the README/KNOWN-ISSUES files.
# The build is refused when install.ps1's pinned SHA-256 values do not match the files being shipped.
param(
    [string]$Version = '0.1.0',
    [string]$Dotnet = 'D:\New folder (2)\popcoop\tools\dotnet\dotnet.exe',
    [string]$BepInExZip,
    [switch]$SkipBuild,
    [switch]$KeepStage
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$packageRoot = Join-Path $PSScriptRoot 'package'
$outDir = Join-Path $root 'out'

if ($Version -notmatch '^[0-9A-Za-z][0-9A-Za-z._-]*$') {
    throw "invalid version '$Version' (use letters, digits, dot, dash, underscore)"
}

function Get-Pin {
    param([string]$Text, [string]$Name)
    $pattern = '(?m)^\s*\$' + [regex]::Escape($Name) + "\s*=\s*'([^']+)'"
    $m = [regex]::Match($Text, $pattern)
    if (-not $m.Success) { throw "install.ps1: pinned variable `$$Name not found; cannot verify the package" }
    return $m.Groups[1].Value
}

function Assert-Hash {
    param([string]$Path, [string]$Expected, [string]$What)
    if (-not (Test-Path -LiteralPath $Path)) { throw "refusing to package: $What is missing at $Path" }
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($actual -ne $Expected) {
        throw "refusing to package: $What hash mismatch.`n  file: $Path`n  actual: $actual`n  pinned: $Expected`nFix the pin in install.ps1 or replace the file; a wrong hash must never ship."
    }
    Write-Host ("hash ok: {0} {1}" -f $What, $actual)
}

# --- pinned hashes must match the files that will ship ---------------------------------------
$installText = Get-Content -LiteralPath (Join-Path $root 'install.ps1') -Raw
$bepInExZipName = Get-Pin $installText 'bepInExZipName'
$bepInExZipSha = Get-Pin $installText 'bepInExZipSha'
$nativeSha = Get-Pin $installText 'nativeSha'

if ($BepInExZip) {
    $bepInExSource = $BepInExZip
} else {
    $bepInExSource = Join-Path $root (Join-Path 'tools' $bepInExZipName)
    if (-not (Test-Path -LiteralPath $bepInExSource)) { $bepInExSource = Join-Path $root 'tools\bepinex.zip' }
}
Assert-Hash $bepInExSource $bepInExZipSha 'BepInEx zip'

$nativeSource = Join-Path $root 'plugin\native\steam_api64.dll'
Assert-Hash $nativeSource $nativeSha 'steam_api64.dll (plugin\native)'
$toolsNative = Join-Path $root 'tools\native\steam_api64.dll'
if (Test-Path -LiteralPath $toolsNative) {
    Assert-Hash $toolsNative $nativeSha 'steam_api64.dll (tools\native)'
}

# --- Release build ---------------------------------------------------------------------------
# The project's Deploy target copies the DLL into $(GameDir)\BepInEx\plugins, which is how the lab
# gets a build. Packaging must never write into a live game install (it may be running), so the
# deploy target is pointed at a throwaway folder inside out\. References still come from the pinned
# D:\sos-game BepInEx/interop folders, which are only read.
$builtDll = Join-Path $root 'src\SeaOfStarsOnline\bin\Release\net6.0\SeaOfStarsOnline.dll'
$deployDir = Join-Path $outDir ("build-deploy-" + $Version)
if (-not $SkipBuild) {
    New-Item -ItemType Directory -Force -Path $deployDir | Out-Null
    $dotnetExe = $Dotnet
    if (-not (Test-Path -LiteralPath $dotnetExe)) {
        $command = Get-Command dotnet -ErrorAction SilentlyContinue
        if (-not $command) { throw "dotnet not found: neither '$Dotnet' nor 'dotnet' on PATH" }
        $dotnetExe = $command.Source
    }
    Write-Host "building Release with $dotnetExe (deploy target: $deployDir)"
    & $dotnetExe build (Join-Path $root 'src\SeaOfStarsOnline') -c Release "-p:GameDir=$deployDir"
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed (exit $LASTEXITCODE)" }
}
if (Test-Path -LiteralPath $deployDir) { Remove-Item -LiteralPath $deployDir -Recurse -Force }
if (-not (Test-Path -LiteralPath $builtDll)) {
    if ($SkipBuild) {
        $builtDll = Join-Path $root 'plugin\SeaOfStarsOnline.dll'
        Write-Host "no Release output; packaging the staged plugin DLL at $builtDll"
    }
    if (-not (Test-Path -LiteralPath $builtDll)) { throw "plugin DLL not found at $builtDll" }
}
$pluginHash = (Get-FileHash -LiteralPath $builtDll -Algorithm SHA256).Hash
Write-Host ("plugin: {0} ({1:N0} bytes, sha256 {2})" -f $builtDll, (Get-Item -LiteralPath $builtDll).Length, $pluginHash)

# --- stage -----------------------------------------------------------------------------------
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$stage = Join-Path $outDir ("stage-" + $Version)
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'plugin\native') | Out-Null

$templates = @(
    'Install.cmd',
    'Uninstall.cmd',
    'Play Host.cmd',
    'Play Join.cmd',
    'launch.ps1'
)
foreach ($name in $templates) {
    $source = Join-Path $packageRoot $name
    if (-not (Test-Path -LiteralPath $source)) { throw "package template missing: $source" }
    Copy-Item -LiteralPath $source -Destination (Join-Path $stage $name)
}

# README/KNOWN-ISSUES carry the package version.
$utf8 = New-Object System.Text.UTF8Encoding($false)
foreach ($name in @('README.txt', 'KNOWN-ISSUES.md')) {
    $source = Join-Path $packageRoot $name
    if (-not (Test-Path -LiteralPath $source)) { throw "package template missing: $source" }
    $text = ([System.IO.File]::ReadAllText($source, [System.Text.Encoding]::UTF8)) -replace '@VERSION@', $Version
    [System.IO.File]::WriteAllText((Join-Path $stage $name), $text, $utf8)
}

Copy-Item -LiteralPath (Join-Path $root 'install.ps1') -Destination (Join-Path $stage 'install.ps1')
Copy-Item -LiteralPath $builtDll -Destination (Join-Path $stage 'plugin\SeaOfStarsOnline.dll')
Copy-Item -LiteralPath $nativeSource -Destination (Join-Path $stage 'plugin\native\steam_api64.dll')
Copy-Item -LiteralPath $bepInExSource -Destination (Join-Path $stage $bepInExZipName)

# --- zip -------------------------------------------------------------------------------------
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipPath = Join-Path $outDir ("SeaOfStarsOnline-" + $Version + '.zip')
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stage,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)
if (-not $KeepStage) { Remove-Item -LiteralPath $stage -Recurse -Force }

Write-Host ''
Write-Host ("package: {0} ({1:N0} bytes)" -f $zipPath, (Get-Item -LiteralPath $zipPath).Length)
$zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $total = 0
    Write-Host 'contents:'
    foreach ($entry in $zip.Entries | Sort-Object FullName) {
        $total += $entry.Length
        Write-Host ("  {0,12:N0}  {1}" -f $entry.Length, $entry.FullName)
    }
    Write-Host ("  {0,12:N0}  {1} files (uncompressed)" -f $total, $zip.Entries.Count)
} finally {
    $zip.Dispose()
}
Write-Host ("sha256: {0}" -f (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash)
Write-Host "plugin sha256: $pluginHash"
