param([string]$GameDir = 'D:\sos-game')
$ErrorActionPreference = 'Stop'
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class W {
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2
$env:SOSO_TEST_WINDOW = '1'
$p = Start-Process -FilePath (Join-Path $GameDir 'SeaOfStars.exe') -WorkingDirectory $GameDir `
    -ArgumentList '-screen-fullscreen','0','-screen-width','1024','-screen-height','576' -WindowStyle Minimized -PassThru
for ($i = 0; $i -lt 25; $i++) {
    Start-Sleep -Seconds 2
    if ($p.HasExited) { "exited early"; break }
    $p.Refresh()
    $h = $p.MainWindowHandle
    if ($h -eq [IntPtr]::Zero) { "t=$($i*2)s no window yet"; continue }
    [W]::ShowWindow($h, 6) | Out-Null
    $r = New-Object W+RECT
    [W]::GetWindowRect($h, [ref]$r) | Out-Null
    "t=$($i*2)s iconic=$([W]::IsIconic($h)) visible=$([W]::IsWindowVisible($h)) rect=$($r.Right-$r.Left)x$($r.Bottom-$r.Top) at $($r.Left),$($r.Top)"
    if ($i -ge 6) { break }
}
Get-Process SeaOfStars -ErrorAction SilentlyContinue | Stop-Process -Force
"stopped"
