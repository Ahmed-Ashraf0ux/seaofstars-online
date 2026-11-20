# Moves the lab VM (config + disks) to the NVMe drive. Elevated.
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$Dest = 'D:\VMs\SOS-CoOp-Peer'
)
$ErrorActionPreference = 'Stop'
Import-Module Hyper-V
$vm = Get-VM -Name $Name
if ($vm.State -ne 'Off') { Stop-VM -Name $Name -Force; Start-Sleep -Seconds 3 }
New-Item -ItemType Directory -Force -Path (Split-Path $Dest) | Out-Null
Move-VM -Name $Name -DestinationStoragePath $Dest
Get-VMHardDiskDrive -VMName $Name | Select-Object Path | Format-Table -AutoSize | Out-String | Write-Host
Get-VMDvdDrive -VMName $Name | Select-Object Path | Format-Table -AutoSize | Out-String | Write-Host
Start-VM -Name $Name
"moved to $Dest and started"
