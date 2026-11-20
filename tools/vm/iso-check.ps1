# Elevated: inspect the Windows ISO's boot files, retry the VM boot, screenshot the console.
param(
    [string]$Iso = 'G:\Windows10LITE\en-us_windows_10_enterprise_ltsc_2021_x64_dvd_d289cf96.iso',
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$Log = 'D:\seaofstars-online\local\vm-iso.log'
)
$ErrorActionPreference = 'Continue'
Import-Module Hyper-V -ErrorAction SilentlyContinue
function Say([string]$m) { $line = "$(Get-Date -Format HH:mm:ss) $m"; Add-Content -Path $Log -Value $line; Write-Host $line }
Set-Content -Path $Log -Value "iso check $(Get-Date -Format o)"

$img = Mount-DiskImage -ImagePath $Iso -PassThru
$vol = $img | Get-Volume
$d = $vol.DriveLetter
Say "mounted ${d}: label=$($vol.FileSystemLabel) fs=$($vol.FileSystem) size=$([math]::Round($vol.Size/1GB,2))GB"
foreach ($p in 'efi\boot\bootx64.efi', 'efi\microsoft\boot\efisys.bin', 'bootmgr.efi', 'sources\boot.wim', 'sources\install.wim', 'autorun.inf') {
    $full = "${d}:\$p"
    Say ("$p = " + (Test-Path $full))
}
Say 'root entries:'
Get-ChildItem "${d}:\" -ErrorAction SilentlyContinue | Select-Object -First 15 -ExpandProperty Name | ForEach-Object { Say ("  " + $_) }
Dismount-DiskImage -ImagePath $Iso | Out-Null
Say 'iso dismounted'

Stop-VM -Name $Name -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 3
Start-VM -Name $Name
Say 'vm restarted'

Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class CW2 {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    public delegate bool EnumProc(IntPtr h, IntPtr p);
    public static IntPtr Find() {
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
Start-Sleep -Seconds 20
$h = [CW2]::Find()
Say ("console window: " + $h)
if ($h -ne [IntPtr]::Zero) {
    $r = New-Object CW2+RECT
    [CW2]::GetWindowRect($h, [ref]$r) | Out-Null
    $w = $r.Right - $r.Left; $hh = $r.Bottom - $r.Top
    $bmp = New-Object System.Drawing.Bitmap $w, $hh
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    [CW2]::PrintWindow($h, $hdc, 2) | Out-Null
    $g.ReleaseHdc($hdc)
    $bmp.Save('D:\seaofstars-online\local\vm-shot.png', [System.Drawing.Imaging.ImageFormat]::Png)
    Say "screenshot saved ${w}x${hh}"
}
Say 'done'
