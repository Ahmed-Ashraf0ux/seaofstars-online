param([string]$Key='A',[int]$Ms=3000)
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class WK2 {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
}
"@
$p = Get-Process SeaOfStars -ErrorAction Stop | Select-Object -First 1
$h = $p.MainWindowHandle
[WK2]::ShowWindow($h, 9) | Out-Null
$ok = $false
for ($i = 0; $i -lt 4 -and -not $ok; $i++) {
    [WK2]::keybd_event(0x12, 0, 0, [UIntPtr]::Zero); [WK2]::keybd_event(0x12, 0, 2, [UIntPtr]::Zero)
    [uint32]$pid2 = 0
    $tid = [WK2]::GetWindowThreadProcessId($h, [ref]$pid2)
    [WK2]::AttachThreadInput([WK2]::GetCurrentThreadId(), $tid, $true) | Out-Null
    [WK2]::BringWindowToTop($h) | Out-Null
    [WK2]::SetForegroundWindow($h) | Out-Null
    [WK2]::AttachThreadInput([WK2]::GetCurrentThreadId(), $tid, $false) | Out-Null
    Start-Sleep -Milliseconds 400
    $ok = ([WK2]::GetForegroundWindow() -eq $h)
}
"focused=$ok hwnd=$h title='$($p.MainWindowTitle)'"
$vk = switch ($Key.ToUpper()) { 'A' {0x41} 'D' {0x44} 'W' {0x57} 'S' {0x53} default {0x41} }
[WK2]::keybd_event([byte]$vk, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds $Ms
[WK2]::keybd_event([byte]$vk, 0, 2, [UIntPtr]::Zero)
"held $Key ${Ms}ms"
