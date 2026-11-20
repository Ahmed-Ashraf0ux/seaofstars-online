# Unattended Windows install for the lab VM (no clicks, no answer-file disk ambiguity):
# the answer file rides on a small read-only VHDX and the system disk is attached first.
#   powershell -ExecutionPolicy Bypass -File tools\vm\unattended-install.ps1
param(
    [string]$Iso = 'G:\Windows10LITE\en-us_windows_10_enterprise_ltsc_2021_x64_dvd_d289cf96.iso',
    [string]$VmRoot = 'G:\VMs',
    [string]$Name = 'SOS-CoOp-Peer',
    [int]$MemoryGb = 6,
    [int]$Cpu = 4,
    [int]$DiskGb = 60,
    [int]$Generation = 1,
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [string]$Log = 'D:\seaofstars-online\local\vm-install.log'
)
$ErrorActionPreference = 'Stop'
Import-Module Hyper-V -ErrorAction Stop
New-Item -ItemType Directory -Force -Path (Split-Path $Log) | Out-Null
Start-Transcript -Path $Log -Force | Out-Null

try {
    if (-not (Test-Path $Iso)) { throw "ISO not found: $Iso" }

    # --- image name straight from the ISO, so nothing is guessed
    $mounted = Mount-DiskImage -ImagePath $Iso -PassThru
    $drive = ($mounted | Get-Volume).DriveLetter
    $wim = "${drive}:\sources\install.wim"
    if (-not (Test-Path $wim)) { throw "install.wim not found in $Iso" }
    $images = Get-WindowsImage -ImagePath $wim
    $images | Select-Object ImageIndex, ImageName | Format-Table -AutoSize | Out-String | Write-Host
    $pick = $images | Where-Object { $_.ImageName -match 'Enterprise.*LTSC' } | Select-Object -First 1
    if (-not $pick) { $pick = $images | Select-Object -First 1 }
    $imageName = $pick.ImageName
    Write-Host "image: $imageName"
    Dismount-DiskImage -ImagePath $Iso | Out-Null

    # --- fresh VM
    if (Get-VM -Name $Name -ErrorAction SilentlyContinue) {
        Stop-VM -Name $Name -Force -ErrorAction SilentlyContinue
        Remove-VM -Name $Name -Force
        Start-Sleep -Seconds 2
    }
    $dir = Join-Path $VmRoot $Name
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Get-ChildItem $dir -Filter *.vhdx | Remove-Item -Force -ErrorAction SilentlyContinue
    $systemVhd = Join-Path $dir 'system.vhdx'

    $switch = (Get-VMSwitch | Where-Object { $_.Name -eq 'Default Switch' -or $_.SwitchType -eq 'Internal' } | Select-Object -First 1)
    if (-not $switch) {
        New-VMSwitch -Name 'SOS-Lab' -SwitchType Internal | Out-Null
        $switch = Get-VMSwitch -Name 'SOS-Lab'
    }

    New-VHD -Path $systemVhd -SizeBytes ($DiskGb * 1GB) -Dynamic | Out-Null

    # --- answer file on its own tiny read-only disk
    $unattend = @"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <settings pass="windowsPE">
    <component name="Microsoft-Windows-International-Core-WinPE" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <SetupUILanguage><UILanguage>en-US</UILanguage></SetupUILanguage>
      <InputLocale>en-US</InputLocale>
      <SystemLocale>en-US</SystemLocale>
      <UILanguage>en-US</UILanguage>
      <UserLocale>en-US</UserLocale>
    </component>
    <component name="Microsoft-Windows-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <DiskConfiguration>
        <WillShowUI>OnError</WillShowUI>
        <Disk wcm:action="add">
          <DiskID>0</DiskID>
          <WillWipeDisk>true</WillWipeDisk>
          <CreatePartitions>
            <CreatePartition wcm:action="add"><Order>1</Order><Type>Primary</Type><Size>500</Size></CreatePartition>
            <CreatePartition wcm:action="add"><Order>2</Order><Type>Primary</Type><Extend>true</Extend></CreatePartition>
          </CreatePartitions>
          <ModifyPartitions>
            <ModifyPartition wcm:action="add"><Order>1</Order><PartitionID>1</PartitionID><Format>NTFS</Format><Label>System Reserved</Label><Active>true</Active></ModifyPartition>
            <ModifyPartition wcm:action="add"><Order>2</Order><PartitionID>2</PartitionID><Format>NTFS</Format><Label>Windows</Label><Letter>C</Letter></ModifyPartition>
          </ModifyPartitions>
        </Disk>
      </DiskConfiguration>
      <ImageInstall>
        <OSImage>
          <InstallFrom><MetaData wcm:action="add"><Key>/IMAGE/NAME</Key><Value>$imageName</Value></MetaData></InstallFrom>
          <InstallTo><DiskID>0</DiskID><PartitionID>2</PartitionID></InstallTo>
          <WillShowUI>OnError</WillShowUI>
        </OSImage>
      </ImageInstall>
      <UserData><AcceptEula>true</AcceptEula><FullName>coop</FullName><Organization>lab</Organization></UserData>
    </component>
  </settings>
  <settings pass="specialize">
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <ComputerName>SOS-PEER</ComputerName>
      <TimeZone>UTC</TimeZone>
    </component>
  </settings>
  <settings pass="oobeSystem">
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <OOBE>
        <HideEULAPage>true</HideEULAPage>
        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>
        <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>
        <HideLocalAccountScreen>true</HideLocalAccountScreen>
        <ProtectYourPC>3</ProtectYourPC>
        <SkipMachineOOBE>true</SkipMachineOOBE>
        <SkipUserOOBE>true</SkipUserOOBE>
      </OOBE>
      <UserAccounts>
        <LocalAccounts>
          <LocalAccount wcm:action="add">
            <Name>$User</Name>
            <DisplayName>$User</DisplayName>
            <Group>Administrators</Group>
            <Password><Value>$Password</Value><PlainText>true</PlainText></Password>
          </LocalAccount>
        </LocalAccounts>
      </UserAccounts>
      <AutoLogon>
        <Enabled>true</Enabled>
        <Username>$User</Username>
        <LogonCount>999</LogonCount>
        <Password><Value>$Password</Value><PlainText>true</PlainText></Password>
      </AutoLogon>
      <FirstLogonCommands>
        <SynchronousCommand wcm:action="add">
          <Order>1</Order>
          <CommandLine>cmd /c powercfg /h off &amp; powercfg /change monitor-timeout-ac 0 &amp; powercfg /change standby-timeout-ac 0</CommandLine>
        </SynchronousCommand>
      </FirstLogonCommands>
    </component>
  </settings>
</unattend>
"@

    $xmlPath = Join-Path $dir 'autounattend.xml'
    $floppy = Join-Path $dir 'answer.vfd'
    [System.IO.File]::WriteAllText($xmlPath, $unattend, (New-Object System.Text.UTF8Encoding($false)))
    $py = (Get-Command python -ErrorAction SilentlyContinue)
    if (-not $py) { throw 'python not found; needed to build the answer floppy' }
    & $py.Source (Join-Path $PSScriptRoot 'make-floppy.py') $xmlPath $floppy
    if (-not (Test-Path $floppy)) { throw 'floppy image was not created' }
    Write-Host "answer floppy: $floppy ($((Get-Item $floppy).Length) bytes)"

    # --- VM: system disk first (disk 0), then the answer disk
    $vm = New-VM -Name $Name -Path $dir -MemoryStartupBytes ($MemoryGb * 1GB) -Generation $Generation -VHDPath $systemVhd -SwitchName $switch.Name
    Set-VMProcessor -VM $vm -Count $Cpu
    Set-VM -VM $vm -CheckpointType Disabled -AutomaticStartAction Nothing -AutomaticStopAction ShutDown
    if ($Generation -eq 2) {
        Set-VMFirmware -VM $vm -EnableSecureBoot Off
        Add-VMDvdDrive -VM $vm -Path $Iso | Out-Null
        Set-VMFirmware -VM $vm -BootOrder (Get-VMDvdDrive -VM $vm)
    } else {
        Add-VMDvdDrive -VM $vm -Path $Iso -ControllerNumber 1 | Out-Null
        Set-VMFloppyDiskDrive -VM $vm -Path $floppy
    }

    Start-VM -VM $vm | Out-Null
    Write-Host "VM $Name started unattended (image: $imageName)"
    Write-Host "Install takes ~15-25 min. Guest account: $User"
}
finally {
    Stop-Transcript | Out-Null
}
