param([Parameter(Mandatory=$true)][string]$Lobby,[int]$Seconds=40,
      [string]$Name='SOS-CoOp-Peer',[string]$User='coop',[string]$Password='CoopLab!2026',
      [string]$Log='D:\seaofstars-online\local\vm-peer-once.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "peer-once $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
$out = Invoke-Command -VMName $Name -Credential $cred -ArgumentList $Lobby, $Seconds -ScriptBlock {
    param($lobby, $seconds)
    Set-Location 'C:\SOS'
    & 'C:\SOS\SteamPeer.exe' join $lobby soso1 --seconds $seconds --char VALERE 2>&1 | Out-String
} -ErrorAction Stop
$out -split "`n" | ForEach-Object { if ($_.Trim()) { Say ("peer: " + $_.Trim()) } }
Say 'done'
