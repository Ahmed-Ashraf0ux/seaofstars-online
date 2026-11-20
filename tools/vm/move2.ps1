param([string]$Name='SOS-CoOp-Peer',[string]$Dest='D:\VMs\SOS-CoOp-Peer',[string]$Log='D:\seaofstars-online\local\vm-move.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "move2 $(Get-Date -Format o)"
$vm = Get-VM -Name $Name -ErrorAction SilentlyContinue
if (-not $vm) { Say 'VM not found'; exit 1 }
Say ("state=" + $vm.State)
Get-VMHardDiskDrive -VMName $Name | ForEach-Object { Say ("disk: " + $_.Path) }
Get-VMFloppyDiskDrive -VMName $Name | ForEach-Object { Say ("floppy: " + $_.Path) }
if ($vm.State -ne 'Off') { Stop-VM -Name $Name -Force; Start-Sleep -Seconds 4; Say 'stopped' }
if (Test-Path $Dest) { Remove-Item $Dest -Recurse -Force -ErrorAction SilentlyContinue }
Say 'moving (Move-VM)'
try {
    Move-VM -Name $Name -DestinationStoragePath $Dest -ErrorAction Stop
    Say 'Move-VM ok'
} catch {
    Say ('Move-VM failed: ' + $_.Exception.Message)
    Say 'trying manual move'
    $srcDir = Split-Path (Get-VMHardDiskDrive -VMName $Name | Select-Object -First 1).Path
    New-Item -ItemType Directory -Force -Path $Dest | Out-Null
    Copy-Item (Join-Path $srcDir '*') $Dest -Recurse -Force
    foreach ($d in Get-VMHardDiskDrive -VMName $Name) {
        $new = Join-Path $Dest (Split-Path $d.Path -Leaf)
        Set-VMHardDiskDrive -VMName $Name -ControllerType $d.ControllerType -ControllerNumber $d.ControllerNumber -ControllerLocation $d.ControllerLocation -Path $new
        Say ("repointed disk -> " + $new)
    }
    $fl = Get-VMFloppyDiskDrive -VMName $Name
    if ($fl -and $fl.Path) {
        $newFl = Join-Path $Dest (Split-Path $fl.Path -Leaf)
        if (Test-Path $newFl) { Set-VMFloppyDiskDrive -VMName $Name -Path $newFl; Say ("repointed floppy -> " + $newFl) }
    }
}
Get-VMHardDiskDrive -VMName $Name | ForEach-Object { Say ("final disk: " + $_.Path) }
Start-VM -Name $Name -ErrorAction SilentlyContinue
Say ("final state=" + (Get-VM -Name $Name).State)
