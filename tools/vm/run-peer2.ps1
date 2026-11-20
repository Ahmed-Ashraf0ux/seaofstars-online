# Runs the Steam peer inside the guest's interactive session (scheduled task), where the Steam
# client lives, and returns its log.
param(
    [Parameter(Mandatory=$true)][string]$Lobby,
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [int]$Seconds = 45,
    [string]$Key = 'soso1',
    [string]$Log = 'D:\seaofstars-online\local\vm-peer2.log'
)
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "peer2 $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))

Invoke-Command -VMName $Name -Credential $cred -ArgumentList $Lobby, $Key, $Seconds, $User, $Password -ScriptBlock {
    param($lobby, $key, $seconds, $user, $pwd)
    $inner = "C:\SOS\SteamPeer.exe join $lobby $key --seconds $seconds --char VALERE > C:\SOS\peer.log 2>&1"
    $cmd = "cmd /c $inner"
    if (Test-Path 'C:\SOS\peer.log') { Remove-Item 'C:\SOS\peer.log' -Force }
    & schtasks /Delete /TN SOSPeer /F 2>$null | Out-Null
    & schtasks /Create /TN SOSPeer /TR $cmd /SC ONCE /ST 00:00 /RU $user /RP $pwd /IT /F | Out-Null
    & schtasks /Run /TN SOSPeer | Out-Null
    Start-Sleep -Seconds 3
    'task status: ' + ((& schtasks /Query /TN SOSPeer /V /FO LIST | Select-String -Pattern 'Status|Last Result|上次') -join ' | ')
} | ForEach-Object { Say "guest: $_" }

Say "waiting $Seconds s for the peer"
Start-Sleep -Seconds ($Seconds + 10)

$out = Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    if (Test-Path 'C:\SOS\peer.log') { Get-Content 'C:\SOS\peer.log' } else { 'no peer log' }
}
$out | ForEach-Object { Say ("peer: " + $_) }
Say 'done'
