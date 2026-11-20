# Builds a payload VHDX with the game + mod package, then attaches it to the VM as a spare disk.
param(
    [string]$Name='SOS-CoOp-Peer',
    [string]$Game='D:\Games\Sea of Stars',
    [string]$Repo='D:\seaofstars-online',
    [string]$Vhd='D:\VMs\sos-payload.vhdx',
    [int]$SizeGb=8,
    [string]$Log='D:\seaofstars-online\local\vm-payload.log'
)
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "payload $(Get-Date -Format o)"

if (Test-Path $Vhd) {
    try { Dismount-VHD -Path $Vhd -ErrorAction SilentlyContinue } catch {}
    Remove-Item $Vhd -Force -ErrorAction SilentlyContinue
}
New-VHD -Path $Vhd -SizeBytes ($SizeGb*1GB) -Dynamic | Out-Null
$disk = Mount-VHD -Path $Vhd -PassThru | Get-Disk
Initialize-Disk -Number $disk.Number -PartitionStyle MBR
$part = New-Partition -DiskNumber $disk.Number -UseMaximumSize -AssignDriveLetter
Format-Volume -Partition $part -FileSystem NTFS -NewFileSystemLabel 'PAYLOAD' -Confirm:$false | Out-Null
$letter = (Get-Partition -PartitionNumber $part.PartitionNumber -DiskNumber $disk.Number | Get-Volume).DriveLetter
Say "payload mounted at ${letter}:"

Say 'copying game (this is the slow part)'
$rc = robocopy $Game "${letter}:\Game" /E /NFL /NDL /NJH /NJS /R:1 /W:1
Say ("game copy rc=" + $LASTEXITCODE)

Say 'copying mod package'
New-Item -ItemType Directory -Force -Path "${letter}:\Mod" | Out-Null
robocopy $Repo "${letter}:\Mod" install.ps1 build.ps1 README.md /NFL /NDL /NJH /NJS | Out-Null
robocopy (Join-Path $Repo 'plugin') "${letter}:\Mod\plugin" /E /NFL /NDL /NJH /NJS | Out-Null
robocopy (Join-Path $Repo 'tools\native') "${letter}:\Mod\plugin\native" /E /NFL /NDL /NJH /NJS | Out-Null
Copy-Item (Join-Path $Repo 'tools\BepInEx-Unity.IL2CPP-win-x64-6.0.0-pre.2.zip') "${letter}:\Mod\" -Force -ErrorAction SilentlyContinue
Say ("mod files: " + ((Get-ChildItem "${letter}:\Mod" -Recurse -File | Measure-Object).Count))
Say ("payload used: " + [math]::Round(((Get-ChildItem "${letter}:\" -Recurse -File | Measure-Object Length -Sum).Sum/1GB),2) + ' GB')

Dismount-VHD -Path $Vhd
Say 'payload dismounted'
Get-VMHardDiskDrive -VMName $Name | ForEach-Object { Say ("existing disk " + $_.Path) }
Add-VMHardDiskDrive -VMName $Name -Path $Vhd -ControllerType SCSI -ControllerNumber 0 -ErrorAction SilentlyContinue | Out-Null
Say 'payload attached to the VM'
