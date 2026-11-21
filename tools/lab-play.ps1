# Lab-only: focus a game window properly and press real keys (keybd_event), then capture it.
#   powershell -File tools\lab-play.ps1 -ProcessId 12456 -Steps "d:2000" -Out local\evidence\x.png
# AttachThreadInput + SetForegroundWindow is what makes Windows actually hand the window focus.
param(
    [Parameter(Mandatory=$true)][int]$ProcessId,
    [Parameter(Mandatory=$true)][string]$Steps,
    [string]$Out = ''
)
Add-Type -Namespace Lab -Name Win -MemberDefinition @"
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool BringWindowToTop(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindow(System.IntPtr h, int c);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool f);
[System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, System.UIntPtr extra);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SwitchToThisWindow(System.IntPtr h, bool altTab);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void SetCursorPos(int x, int y);
"@
$p = Get-Process -Id $ProcessId -ErrorAction Stop
$h = $p.MainWindowHandle
if ($h -eq [IntPtr]::Zero) { throw "no main window" }

$fgPid = 0
$fgThread = [Lab.Win]::GetWindowThreadProcessId([Lab.Win]::GetForegroundWindow(), [ref]$fgPid)
$myThread = [Lab.Win]::GetCurrentThreadId()
[void][Lab.Win]::AttachThreadInput($myThread, $fgThread, $true)
# Windows only lets a process take the foreground if it produced the last input event.
# A synthetic ALT press counts, so do that first - this is the documented workaround.
[Lab.Win]::keybd_event(0x12, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 60
[Lab.Win]::keybd_event(0x12, 0, 2, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 60
[void][Lab.Win]::ShowWindow($h, 9)
[void][Lab.Win]::BringWindowToTop($h)
[void][Lab.Win]::SetForegroundWindow($h)
Start-Sleep -Milliseconds 300
$now = [Lab.Win]::GetForegroundWindow()
if ($now -ne $h) { [void][Lab.Win]::SwitchToThisWindow($h, $true); Start-Sleep -Milliseconds 300; $now = [Lab.Win]::GetForegroundWindow() }
if ($now -ne $h) { [void][Lab.Win]::AttachThreadInput($myThread, $fgThread, $true); [void][Lab.Win]::SetForegroundWindow($h); Start-Sleep -Milliseconds 300; $now = [Lab.Win]::GetForegroundWindow() }
[void][Lab.Win]::AttachThreadInput($myThread, $fgThread, $false)
Write-Host ("foreground={0} want={1} match={2}" -f $now, $h, ($now -eq $h))

$vk = @{ 'w'=0x57; 'a'=0x41; 's'=0x53; 'd'=0x44; 'e'=0x45; 'q'=0x51; 'f'=0x46;
         'space'=0x20; 'enter'=0x0D; 'esc'=0x1B; 'up'=0x26; 'down'=0x28; 'left'=0x25; 'right'=0x27 }
foreach ($step in $Steps.Split(',')) {
    $kv = $step.Split(':')
    $name = $kv[0].Trim().ToLower()
    $hold = if ($kv.Length -gt 1) { [int]$kv[1] } else { 250 }
    if (-not $vk.ContainsKey($name)) { Write-Host "unknown key '$name'"; continue }
    $code = [byte]$vk[$name]
    [Lab.Win]::keybd_event($code, 0, 0, [UIntPtr]::Zero)     # key down
    Start-Sleep -Milliseconds $hold
    [Lab.Win]::keybd_event($code, 0, 2, [UIntPtr]::Zero)     # key up
    Write-Host ("pressed {0} ({1}ms)" -f $name, $hold)
    Start-Sleep -Milliseconds 150
}
Start-Sleep -Milliseconds 400
if ($Out -ne '') {
    $s = Join-Path $env:USERPROFILE '.agents\skills\windows-window-capture\window.ps1'
    & powershell -NoProfile -ExecutionPolicy Bypass -File $s -ProcessId $ProcessId -Out $Out
}
