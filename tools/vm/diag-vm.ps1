# Elevated diagnostic: VM state, boot order, and a screenshot of the VM console window.
#   powershell -ExecutionPolicy Bypass -File tools\vm\diag-vm.ps1 [-PressKey]
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [switch]$PressKey,
    [string]$Out = 'D:\seaofstars-online\local\vm-shot.png',
    [string]$Log = 'D:\seaofstars-online\local\vm-diag.log'
)
$ErrorActionPreference = 'Continue'
Import-Module Hyper-V -ErrorAction SilentlyContinue
function Say([string]$m) { $line = "$(Get-Date -Format HH:mm:ss) $m"; Add-Content -Path $Log -Value $line; Write-Host $line }
Set-Content -Path $Log -Value "diag $(Get-Date -Format o)"

$vm = Get-VM -Name $Name -ErrorAction SilentlyContinue
if (-not $vm) { Say "VM $Name not found"; exit 1 }
Say ("state=" + $vm.State + " uptime=" + $vm.Uptime + " memory=" + [math]::Round($vm.MemoryAssigned/1MB) + "MB cpu=" + $vm.ProcessorCount)
try { (Get-VMFirmware -VMName $Name).BootOrder | ForEach-Object { Say ("boot: " + $_.BootType + " " + $_.Device.Name) } } catch { Say ("bootorder: " + $_.Exception.Message) }
try { Get-VMHardDiskDrive -VMName $Name | ForEach-Object { Say ("disk: ctrl=" + $_.ControllerType + " " + $_.ControllerNumber + "/" + $_.ControllerLocation + " " + $_.Path) } } catch {}
try { Get-VMDvdDrive -VMName $Name | ForEach-Object { Say ("dvd: " + $_.Path) } } catch {}
try { Get-VMIntegrationService -VMName $Name | ForEach-Object { Say ("integration: " + $_.Name + "=" + $_.Enabled) } } catch {}

Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class CW {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    public delegate bool EnumProc(IntPtr h, IntPtr p);
    public static IntPtr FindVmConnect() {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, p) => {
            var sb = new StringBuilder(256); GetWindowText(h, sb, 256);
            if (IsWindowVisible(h) && sb.ToString().Contains("Virtual Machine Connection")) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@

$h = [CW]::FindVmConnect()
if ($h -eq [IntPtr]::Zero) {
    Say 'vmconnect window not open; starting it'
    Start-Process vmconnect.exe -ArgumentList 'localhost', $Name
    Start-Sleep -Seconds 6
    $h = [CW]::FindVmConnect()
}
Say ("vmconnect window: " + $h)

if ($PressKey) {
    # Type into the VM through the WMI keyboard, never through the console window: the console is
    # not focused and must never be raised.
    try {
        $ns = 'root\virtualization\v2'
        $vmObj = Get-WmiObject -Namespace $ns -Class Msvm_ComputerSystem -Filter "ElementName='$Name'"
        $kb = Get-WmiObject -Namespace $ns -Class Msvm_Keyboard -Filter "SystemName='$($vmObj.Name)'"
        $kb.PressKey(13); Start-Sleep -Milliseconds 80; $kb.ReleaseKey(13)
        Say 'sent Enter to the VM keyboard'
    } catch { Say ('PressKey failed: ' + $_.Exception.Message) }
    Start-Sleep -Seconds 2
}

if ($h -ne [IntPtr]::Zero) {
    $r = New-Object CW+RECT
    [CW]::GetWindowRect($h, [ref]$r) | Out-Null
    $w = $r.Right - $r.Left; $hh = $r.Bottom - $r.Top
    if ($w -gt 0 -and $hh -gt 0) {
        $bmp = New-Object System.Drawing.Bitmap $w, $hh
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $hdc = $g.GetHdc()
        [CW]::PrintWindow($h, $hdc, 2) | Out-Null
        $g.ReleaseHdc($hdc)
        $bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
        Say ("screenshot: $Out ${w}x${hh}")
    }
}
Say 'done'
