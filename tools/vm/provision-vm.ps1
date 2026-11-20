# Provisions the lab VM after Windows is installed: installs Steam, copies the Steam peer, starts Steam.
# Run elevated on the host:
#   powershell -ExecutionPolicy Bypass -File tools\vm\provision-vm.ps1
# Uses PowerShell Direct against the local account created during setup (coop / CoopLab!2026).
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [string]$PeerExe = 'D:\seaofstars-online\tools\SteamPeer\bin\Release\net8.0\win-x64\SteamPeer.exe',
    [string]$SteamApi = 'D:\seaofstars-online\tools\native\steam_api64.dll'
)
$ErrorActionPreference = 'Stop'
Import-Module Hyper-V -ErrorAction Stop

$secure = ConvertTo-SecureString $Password -AsPlainText -Force
$cred = New-Object System.Management.Automation.PSCredential($User, $secure)

Write-Host "waiting for $Name to finish starting and for the coop account to accept PowerShell Direct..."
$deadline = (Get-Date).AddMinutes(20)
$ready = $false
while ((Get-Date) -lt $deadline) {
    try {
        $probe = Invoke-Command -VMName $Name -Credential $cred -ScriptBlock { $env:COMPUTERNAME } -ErrorAction Stop
        if ($probe) { $ready = $true; Write-Host "guest reached: $probe"; break }
    } catch {
        Start-Sleep -Seconds 15
    }
}
if (-not $ready) { throw "guest did not accept PowerShell Direct within 20 minutes" }

Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    Set-ItemProperty -Path 'HKLM:\System\CurrentControlSet\Control\Terminal Server' -Name 'fDenyTSConnections' -Value 0 -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path 'C:\SOS' | Out-Null
    $ProgressPreference = 'SilentlyContinue'
    if (-not (Test-Path 'C:\SOS\SteamSetup.exe')) {
        Invoke-WebRequest -Uri 'https://cdn.akamai.steamstatic.com/client/installer/SteamSetup.exe' -OutFile 'C:\SOS\SteamSetup.exe'
    }
    Write-Host ('steam installer bytes: ' + (Get-Item 'C:\SOS\SteamSetup.exe').Length)
}

Write-Host 'copying the peer into the guest...'
Copy-VMFile -VMName $Name -SourcePath $PeerExe -DestinationPath 'C:\SOS\SteamPeer.exe' -CreateFullPath -FileSource Host -Force
Copy-VMFile -VMName $Name -SourcePath $SteamApi -DestinationPath 'C:\SOS\steam_api64.dll' -CreateFullPath -FileSource Host -Force
Set-Content -Path (Join-Path $env:TEMP 'appid480.txt') -Value '480' -NoNewline
Copy-VMFile -VMName $Name -SourcePath (Join-Path $env:TEMP 'appid480.txt') -DestinationPath 'C:\SOS\steam_appid.txt' -CreateFullPath -FileSource Host -Force

Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    Set-Location 'C:\SOS'
    if (-not (Test-Path 'C:\Program Files (x86)\Steam\steam.exe')) {
        Start-Process -FilePath 'C:\SOS\SteamSetup.exe' -ArgumentList '/S' -Wait
    }
    'steam installed: ' + (Test-Path 'C:\Program Files (x86)\Steam\steam.exe')
    Start-Process -FilePath 'C:\Program Files (x86)\Steam\steam.exe'
}

Write-Host ''
Write-Host 'Guest is ready. In the VM window: log in to Steam (second account), then tell the agent.'
Write-Host 'The peer is at C:\SOS\SteamPeer.exe (steam_api64.dll and steam_appid.txt sit next to it).'
