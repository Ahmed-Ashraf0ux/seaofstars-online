# Bridges the lab VM onto the LAN (external switch on the physical NIC) so Steam sees two separate
# hosts instead of two clients behind one NAT. Brief host network interruption is expected.
param([string]$Name='SOS-CoOp-Peer',[string]$Adapter='Ethernet',[string]$Switch='SOS-LAN',[string]$Log='D:\seaofstars-online\local\vm-bridge.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "bridge $(Get-Date -Format o)"
$vm = Get-VM -Name $Name
if ($vm.State -ne 'Off') { Stop-VM -Name $Name -Force; Start-Sleep -Seconds 4; Say 'vm stopped' }

$sw = Get-VMSwitch -Name $Switch -ErrorAction SilentlyContinue
if (-not $sw) {
    Say "creating external switch $Switch on $Adapter"
    try {
        New-VMSwitch -Name $Switch -NetAdapterName $Adapter -AllowManagementOS $true -ErrorAction Stop | Out-Null
        Say 'switch created'
    } catch {
        Say ('switch create failed: ' + $_.Exception.Message)
    }
} else { Say 'switch already exists' }

Start-Sleep -Seconds 8
Get-VMNetworkAdapter -VMName $Name | ForEach-Object { Connect-VMNetworkAdapter -VMName $Name -Name $_.Name -SwitchName $Switch }
Say 'adapter connected'
Start-VM -Name $Name
Say 'vm started'

# host connectivity check
Start-Sleep -Seconds 5
try {
    $ping = Test-Connection -ComputerName 8.8.8.8 -Count 2 -Quiet -ErrorAction Stop
    Say ("host internet: " + $ping)
} catch { Say ('host ping failed: ' + $_.Exception.Message) }
(Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway } | ForEach-Object { Say ("host " + $_.InterfaceAlias + " " + $_.IPv4Address.IPAddress) })
