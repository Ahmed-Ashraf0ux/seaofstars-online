# Waits for the unattended install to finish, then provisions the guest in one elevated run:
# installs Steam, copies the Steam peer, starts Steam. Progress goes to local\vm-provision.log.
#   powershell -ExecutionPolicy Bypass -File tools\vm\wait-and-provision.ps1
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [string]$PeerExe = 'D:\seaofstars-online\tools\SteamPeer\bin\Release\net8.0\win-x64\SteamPeer.exe',
    [string]$SteamApi = 'D:\seaofstars-online\tools\native\steam_api64.dll',
    [string]$Log = 'D:\seaofstars-online\local\vm-provision.log',
    [int]$TimeoutMinutes = 45
)
$ErrorActionPreference = 'Stop'
Import-Module Hyper-V -ErrorAction Stop
New-Item -ItemType Directory -Force -Path (Split-Path $Log) | Out-Null
function Say([string]$m) { $line = "$(Get-Date -Format HH:mm:ss) $m"; Add-Content -Path $Log -Value $line; Write-Host $line }

$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
Say "waiting for $Name (PowerShell Direct as $User)"
$ready = $false
while ((Get-Date) -lt $deadline) {
    try {
        $probe = Invoke-Command -VMName $Name -Credential $cred -ScriptBlock { $env:COMPUTERNAME } -ErrorAction Stop
        if ($probe) { Say "guest up: $probe"; $ready = $true; break }
    } catch {
        Start-Sleep -Seconds 20
    }
}
if (-not $ready) { Say 'guest never answered PowerShell Direct'; exit 1 }

try {
    Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
        New-Item -ItemType Directory -Force -Path 'C:\SOS' | Out-Null
        $ProgressPreference = 'SilentlyContinue'
        if (-not (Test-Path 'C:\SOS\SteamSetup.exe')) {
            Invoke-WebRequest -Uri 'https://cdn.akamai.steamstatic.com/client/installer/SteamSetup.exe' -OutFile 'C:\SOS\SteamSetup.exe'
        }
        'installer bytes: ' + (Get-Item 'C:\SOS\SteamSetup.exe').Length
    } | ForEach-Object { Say "guest: $_" }
} catch {
    Say ('guest download failed: ' + $_.Exception.Message)
}

Say 'copying peer files'
foreach ($pair in @(@($PeerExe, 'C:\SOS\SteamPeer.exe'), @($SteamApi, 'C:\SOS\steam_api64.dll'))) {
    try {
        Copy-VMFile -VMName $Name -SourcePath $pair[0] -DestinationPath $pair[1] -CreateFullPath -FileSource Host -Force
        Say "copied $($pair[0])"
    } catch {
        Say ("copy failed for $($pair[0]): " + $_.Exception.Message)
    }
}
$appid = Join-Path $env:TEMP 'sos-appid480.txt'
Set-Content -Path $appid -Value '480' -NoNewline
try {
    Copy-VMFile -VMName $Name -SourcePath $appid -DestinationPath 'C:\SOS\steam_appid.txt' -CreateFullPath -FileSource Host -Force
    Say 'copied steam_appid.txt'
} catch {
    Say ('appid copy failed: ' + $_.Exception.Message)
}

try {
    Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
        Set-Location 'C:\SOS'
        if (-not (Test-Path 'C:\Program Files (x86)\Steam\steam.exe')) {
            Start-Process -FilePath 'C:\SOS\SteamSetup.exe' -ArgumentList '/S' -Wait
        }
        $steam = 'C:\Program Files (x86)\Steam\steam.exe'
        'steam exe: ' + (Test-Path $steam)
        if (Test-Path $steam) { Start-Process -FilePath $steam }
        'files: ' + ((Get-ChildItem 'C:\SOS' | Select-Object -ExpandProperty Name) -join ', ')
    } | ForEach-Object { Say "guest: $_" }
} catch {
    Say ('steam install failed: ' + $_.Exception.Message)
}

Say 'provisioning done: Steam should be running in the VM, waiting for the second account login'
