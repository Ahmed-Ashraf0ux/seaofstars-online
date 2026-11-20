# Starts the Steam peer inside the lab VM and returns its output.
#   powershell -ExecutionPolicy Bypass -File tools\vm\run-peer.ps1 -Lobby 109775245114291199
param(
    [Parameter(Mandatory = $true)][string]$Lobby,
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [int]$Seconds = 60,
    [string]$Key = 'soso1',
    [string]$Log = 'D:\seaofstars-online\local\vm-peer.log'
)
$ErrorActionPreference = 'Stop'
Import-Module Hyper-V -ErrorAction Stop

Set-Content -Path $Log -Value "peer run $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
$out = Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    param($lobby, $seconds, $key)
    Set-Location 'C:\SOS'
    # Keep the console output: the peer prints lobby/peer/session lines and a RESULT line.
    & 'C:\SOS\SteamPeer.exe' join $lobby $key --seconds $seconds --char VALERE 2>&1 | Out-String
} -ArgumentList $Lobby, $Seconds, $Key
$out | ForEach-Object { Add-Content -Path $Log -Value $_ }
