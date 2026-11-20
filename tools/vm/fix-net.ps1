param([string]$Name='SOS-CoOp-Peer',[string]$Log='D:\seaofstars-online\local\vm-net.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "fix-net $(Get-Date -Format o)"
Get-VMSwitch | ForEach-Object { Say ("switch: " + $_.Name + " " + $_.SwitchType) }
$target = Get-VMSwitch | Where-Object { $_.Name -eq 'Default Switch' } | Select-Object -First 1
if (-not $target) { $target = Get-VMSwitch | Where-Object { $_.SwitchType -ne 'Internal' } | Select-Object -First 1 }
if (-not $target) { Say 'no external/NAT switch available'; exit 1 }
Say ("using switch " + $target.Name)
$adapters = Get-VMNetworkAdapter -VMName $Name
$adapters | ForEach-Object { Say ("adapter " + $_.Name + " switch=" + $_.SwitchName + " mac=" + $_.MacAddress) }
$vm = Get-VM -Name $Name
if ($vm.State -ne 'Off') { Stop-VM -Name $Name -Force; Start-Sleep -Seconds 4 }
foreach ($a in $adapters) { Connect-VMNetworkAdapter -VMName $Name -Name $a.Name -SwitchName $target.Name }
Start-VM -Name $Name
Say 'restarted with the new switch'
Start-Sleep -Seconds 25
Get-VMNetworkAdapter -VMName $Name | ForEach-Object { Say ("now switch=" + $_.SwitchName + " ip=" + ($_.IPAddresses -join ',')) }
