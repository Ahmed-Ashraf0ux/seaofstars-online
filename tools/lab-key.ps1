# Lab-only: send a key down/up straight to a game window with PostMessage, so a visual session can
# drive the game without taking the user's keyboard. Works for legacy Unity input; if the game ignores
# it, the run's log shows a stationary body and that is the answer.
param(
    [Parameter(Mandatory=$true)][int]$ProcessId,
    [Parameter(Mandatory=$true)][string]$Key,      # W A S D E Space Enter Escape Up Down Left Right
    [int]$HoldMs = 800
)
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class LabKey {
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}
"@
$map = @{
 'W'=0x57; 'A'=0x41; 'S'=0x53; 'D'=0x44; 'E'=0x45; 'SPACE'=0x20; 'ENTER'=0x0D; 'ESC'=0x1B
 'UP'=0x26; 'DOWN'=0x28; 'LEFT'=0x25; 'RIGHT'=0x27; 'F'=0x46; 'Q'=0x51
}
$vkText = $Key.ToUpper()
if (-not $map.ContainsKey($vkText)) { Write-Host "unknown key $Key"; exit 2 }
$vk = $map[$vkText]
$p = Get-Process -Id $ProcessId -ErrorAction Stop
$h = $p.MainWindowHandle
if ($h -eq [IntPtr]::Zero) { Write-Host "no main window"; exit 2 }
$scan = [byte]($vk)
$lDown = [IntPtr](1 -bor ($scan -shl 16))
$lUp   = [IntPtr](1 -bor ($scan -shl 16) -bor (0xC0000000))
[void][LabKey]::PostMessage($h, 0x0100, [IntPtr]$vk, $lDown)   # WM_KEYDOWN
Start-Sleep -Milliseconds $HoldMs
[void][LabKey]::PostMessage($h, 0x0101, [IntPtr]$vk, $lUp)     # WM_KEYUP
Write-Host ("sent {0} (0x{1:X2}) to pid {2} for {3}ms" -f $vkText, $vk, $ProcessId, $HoldMs)
