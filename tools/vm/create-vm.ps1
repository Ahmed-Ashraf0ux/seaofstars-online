# Creates the lab VM for the second Steam account. Run elevated:
#   powershell -ExecutionPolicy Bypass -File tools\vm\create-vm.ps1
# Windows Setup runs interactively in the VM window (no unattended answer file): pick English,
# "I don't have a product key", the Enterprise LTSC image, and create the local account
#   coop / CoopLab!2026
# which the provisioning script uses to reach the guest over PowerShell Direct.
param(
    [string]$Iso = 'G:\Windows10LITE\en-us_windows_10_enterprise_ltsc_2021_x64_dvd_d289cf96.iso',
    [string]$VmRoot = 'G:\VMs',
    [string]$Name = 'SOS-CoOp-Peer',
    [int]$MemoryGb = 6,
    [int]$Cpu = 4,
    [int]$DiskGb = 60
)
$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'This script must run elevated (Hyper-V management).'
}
if (-not (Test-Path $Iso)) { throw "ISO not found: $Iso" }

Import-Module Hyper-V -ErrorAction Stop
New-Item -ItemType Directory -Force -Path $VmRoot | Out-Null
$dir = Join-Path $VmRoot $Name
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$vhd = Join-Path $dir 'system.vhdx'

if (Get-VM -Name $Name -ErrorAction SilentlyContinue) {
    throw "VM $Name already exists; remove it first (Remove-VM -Name $Name -Force) if you want a rebuild."
}

$switch = (Get-VMSwitch | Where-Object { $_.SwitchType -eq 'Internal' -or $_.Name -eq 'Default Switch' } | Select-Object -First 1)
if (-not $switch) {
    New-VMSwitch -Name 'SOS-Lab' -SwitchType Internal | Out-Null
    $switch = Get-VMSwitch -Name 'SOS-Lab'
}

New-VHD -Path $vhd -SizeBytes ($DiskGb * 1GB) -Dynamic | Out-Null

$vm = New-VM -Name $Name -Path $dir -MemoryStartupBytes ($MemoryGb * 1GB) -Generation 2 `
    -VHDPath $vhd -SwitchName $switch.Name
Set-VMProcessor -VM $vm -Count $Cpu
Set-VM -VM $vm -CheckpointType Disabled -AutomaticStartAction Nothing -AutomaticStopAction ShutDown
Set-VMFirmware -VM $vm -EnableSecureBoot Off
Add-VMDvdDrive -VM $vm -Path $Iso | Out-Null

# Boot from the DVD once; the disk becomes the boot device after setup.
$dvd = Get-VMDvdDrive -VM $vm
Set-VMFirmware -VM $vm -BootOrder $dvd

Start-VM -VM $vm | Out-Null
Write-Host "VM $Name started (switch: $($switch.Name), $MemoryGb GB, $Cpu vCPU, $DiskGb GB disk)"
Write-Host "ISO: $Iso"
Write-Host 'Opening the VM console. In Windows Setup: English, "I don''t have a product key",'
Write-Host 'select "Windows 10 Enterprise LTSC", custom install to the 60 GB disk.'
Write-Host 'At OOBE choose "Set up for an organization" / offline account and create: coop / CoopLab!2026'
Start-Process vmconnect.exe -ArgumentList "localhost $Name"
