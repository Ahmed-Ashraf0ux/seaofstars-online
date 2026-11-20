param(
    [string]$ProcessName = 'SeaOfStars',
    [string]$Out = 'D:\seaofstars-online\local\shot.png',
    [string]$Keys = '',
    [int]$Wait = 1200
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class W {
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
$p = Get-Process $ProcessName -ErrorAction Stop | Select-Object -First 1
$h = $p.MainWindowHandle
if ($h -eq [IntPtr]::Zero) { throw "no main window for $ProcessName" }
[W]::ShowWindow($h, 9) | Out-Null
[W]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 400
if ($Keys) {
    foreach ($k in $Keys.Split(',')) {
        if ($k -match '^sleep(\d+)$') { Start-Sleep -Milliseconds ([int]$Matches[1]); continue }
        $vk = switch ($k) {
            'enter' { 0x0D } 'space' { 0x20 } 'esc' { 0x1B } 'up' { 0x26 } 'down' { 0x28 }
            'left' { 0x25 } 'right' { 0x27 } 'tab' { 0x09 } 'f9' { 0x78 } 'f10' { 0x79 }
            default { if ($k.Length -eq 1) { [int][char]$k.ToUpper() } else { throw "unknown key $k" } }
        }
        [W]::keybd_event([byte]$vk, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 60
        [W]::keybd_event([byte]$vk, 0, 2, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 120
    }
}
Start-Sleep -Milliseconds $Wait
$r = New-Object W+RECT
[W]::GetWindowRect($h, [ref]$r) | Out-Null
$w = $r.Right - $r.Left; $hh = $r.Bottom - $r.Top
if ($w -le 0 -or $hh -le 0) { throw "bad window rect $w x $hh" }
$bmp = New-Object System.Drawing.Bitmap $w, $hh
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($r.Left, $r.Top, 0, 0, $bmp.Size)
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
"$Out ${w}x${hh}"
