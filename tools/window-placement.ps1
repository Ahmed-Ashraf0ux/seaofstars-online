param([string]$GameDir = 'D:\sos-game')
$ErrorActionPreference = 'Stop'
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class P {
    [DllImport("user32.dll")] public static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT p);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct WINDOWPLACEMENT {
        public int length, flags, showCmd;
        public POINT ptMinPosition, ptMaxPosition;
        public RECT rcNormalPosition;
    }
}
"@
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
$env:SOSO_TEST_WINDOW = '1'
$p = Start-Process -FilePath (Join-Path $GameDir 'SeaOfStars.exe') -WorkingDirectory $GameDir `
    -ArgumentList '-screen-fullscreen','0','-screen-width','1024','-screen-height','576' -WindowStyle Minimized -PassThru
for ($i = 0; $i -lt 40; $i++) {
    Start-Sleep -Seconds 2
    if ($p.HasExited) { "exited early"; break }
    $p.Refresh()
    $h = $p.MainWindowHandle
    if ($h -eq [IntPtr]::Zero) { continue }
    [P]::ShowWindow($h, 6) | Out-Null
    $wp = New-Object P+WINDOWPLACEMENT
    $wp.length = [System.Runtime.InteropServices.Marshal]::SizeOf($wp)
    [P]::GetWindowPlacement($h, [ref]$wp) | Out-Null
    $w = $wp.rcNormalPosition.Right - $wp.rcNormalPosition.Left
    $hh = $wp.rcNormalPosition.Bottom - $wp.rcNormalPosition.Top
    "t=$($i*2)s iconic=$([P]::IsIconic($h)) showCmd=$($wp.showCmd) restored=${w}x${hh} at $($wp.rcNormalPosition.Left),$($wp.rcNormalPosition.Top)"
    if ($i -ge 6) { break }
}
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
"stopped"
