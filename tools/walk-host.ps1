param([string]$ProcessName='SeaOfStars',[string]$Key='A',[int]$Ms=2200)
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class WK {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
}
"@
$p = Get-Process $ProcessName -ErrorAction Stop | Select-Object -First 1
[WK]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
Start-Sleep -Milliseconds 400
$vk = switch ($Key.ToUpper()) { 'A' {0x41} 'D' {0x44} 'W' {0x57} 'S' {0x53} default {0x41} }
[WK]::keybd_event([byte]$vk, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds $Ms
[WK]::keybd_event([byte]$vk, 0, 2, [UIntPtr]::Zero)
"walked $Key for ${Ms}ms pid=$($p.Id)"
