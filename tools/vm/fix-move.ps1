param([string]$Name='SOS-CoOp-Peer',[string]$Dest='D:\VMs\SOS-CoOp-Peer',[string]$Log='D:\seaofstars-online\local\vm-move2.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "fix-move $(Get-Date -Format o)"

# kill the stuck move2.ps1 prompt window
Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" |
    Where-Object { $_.CommandLine -like '*move2.ps1*' } |
    ForEach-Object { Say ("killing stuck pid " + $_.ProcessId); Stop-Process -Id $_.ProcessId -Force }

$vm = Get-VM -Name $Name
Say ("state=" + $vm.State)
if ($vm.State -ne 'Off') { Stop-VM -Name $Name -Force; Start-Sleep -Seconds 4 }

if (Test-Path $Dest) { Remove-Item $Dest -Recurse -Force -ErrorAction SilentlyContinue }
Say 'Move-VM with DestinationHost + IncludeStorage'
try {
    Move-VM -Name $Name -DestinationHost $env:COMPUTERNAME -IncludeStorage -DestinationStoragePath $Dest -ErrorAction Stop
    Say 'Move-VM ok'
} catch {
    Say ('Move-VM failed: ' + $_.Exception.Message)
    Say 'manual move of disks'
    $srcDir = Split-Path (Get-VMHardDiskDrive -VMName $Name | Select-Object -First 1).Path
    New-Item -ItemType Directory -Force -Path $Dest | Out-Null
    Say ("copying $srcDir -> $Dest")
    Copy-Item (Join-Path $srcDir '*') $Dest -Recurse -Force
    foreach ($d in Get-VMHardDiskDrive -VMName $Name) {
        $new = Join-Path $Dest (Split-Path $d.Path -Leaf)
        Set-VMHardDiskDrive -VMName $Name -ControllerType $d.ControllerType -ControllerNumber $d.ControllerNumber -ControllerLocation $d.ControllerLocation -Path $new
        Say ("disk -> " + $new)
    }
    $fl = Get-VMFloppyDiskDrive -VMName $Name
    if ($fl -and $fl.Path) {
        $newFl = Join-Path $Dest (Split-Path $fl.Path -Leaf)
        if (Test-Path $newFl) { Set-VMFloppyDiskDrive -VMName $Name -Path $newFl; Say ("floppy -> " + $newFl) }
    }
}
Get-VMHardDiskDrive -VMName $Name | ForEach-Object { Say ("final disk: " + $_.Path) }
Start-VM -Name $Name
Say ("final state=" + (Get-VM -Name $Name).State)
