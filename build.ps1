# Builds the plugin and stages the release layout install.ps1 expects.
#   powershell -ExecutionPolicy Bypass -File build.ps1 -GameDir "D:\sos-game"
param(
    [string]$GameDir = 'D:\sos-game',
    [string]$Dotnet = 'D:\New folder (2)\popcoop\tools\dotnet\dotnet.exe'
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

& $Dotnet build (Join-Path $root 'src\SeaOfStarsOnline') -c Release "-p:GameDir=$GameDir"
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

$package = Join-Path $root 'plugin'
New-Item -ItemType Directory -Force -Path (Join-Path $package 'native') | Out-Null
Copy-Item (Join-Path $root 'src\SeaOfStarsOnline\bin\Release\net6.0\SeaOfStarsOnline.dll') $package -Force
Copy-Item (Join-Path $root 'tools\native\steam_api64.dll') (Join-Path $package 'native') -Force
Copy-Item (Join-Path $root 'tools\bepinex.zip') $root -Force -ErrorAction SilentlyContinue

Write-Host "plugin package staged in $package"
Write-Host "install: install.ps1 -GameDir `"<game dir>`""
