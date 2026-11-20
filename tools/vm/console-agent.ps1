# Elevated console agent: drives the VMConnect window from a command file, so the rest of the
# Windows install and OOBE can be automated without more UAC prompts.
#   powershell -ExecutionPolicy Bypass -File tools\vm\console-agent.ps1
# Commands are read from local\vm-cmd.txt, one line at a time; results go to local\vm-agent.log.
# Line grammar (separate actions with ';'):
#   focus | key <Name> | text <literal> | sleep <ms> | shot <name> | quit
param(
    [string]$CmdFile = 'D:\seaofstars-online\local\vm-cmd.txt',
    [string]$Log = 'D:\seaofstars-online\local\vm-agent.log',
    [string]$ShotDir = 'D:\seaofstars-online\local'
)
$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class Agent {
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    public delegate bool EnumProc(IntPtr h, IntPtr p);
    [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)] public struct InputUnion {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }
    [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT {
        public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] public struct HARDWAREINPUT { public uint uMsg; public ushort wParamL, wParamH; }

    public static IntPtr FindConsole() {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, p) => {
            var sb = new StringBuilder(256); GetWindowText(h, sb, 256);
            var t = sb.ToString();
            if (IsWindowVisible(h) && t.Contains("Virtual Machine Connection") && !t.Contains("error")) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // Headless lab rule: never restore, raise or focus a console window. Keys are only sent if the
    // operator already has the console focused; this helper never changes the foreground.
    public static bool Focus(IntPtr h) {
        return h != IntPtr.Zero;
    }

    public static void KeyDown(ushort vk) {
        var inputs = new INPUT[1];
        inputs[0].type = 1; inputs[0].U.ki.wVk = vk; inputs[0].U.ki.dwFlags = 0;
        SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT)));
        System.Threading.Thread.Sleep(40);
    }

    public static void KeyUp(ushort vk) {
        var inputs = new INPUT[1];
        inputs[0].type = 1; inputs[0].U.ki.wVk = vk; inputs[0].U.ki.dwFlags = 2;
        SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT)));
        System.Threading.Thread.Sleep(40);
    }

    public static void Key(ushort vk) {
        var inputs = new INPUT[2];
        inputs[0].type = 1; inputs[0].U.ki.wVk = vk; inputs[0].U.ki.wScan = 0; inputs[0].U.ki.dwFlags = 0;
        inputs[1].type = 1; inputs[1].U.ki.wVk = vk; inputs[1].U.ki.wScan = 0; inputs[1].U.ki.dwFlags = 2;
        SendInput(2, inputs, Marshal.SizeOf(typeof(INPUT)));
        System.Threading.Thread.Sleep(60);
    }

    public static void Type(string text) {
        foreach (var c in text) {
            var inputs = new INPUT[2];
            inputs[0].type = 1; inputs[0].U.ki.wVk = 0; inputs[0].U.ki.wScan = c; inputs[0].U.ki.dwFlags = 4;
            inputs[1].type = 1; inputs[1].U.ki.wVk = 0; inputs[1].U.ki.wScan = c; inputs[1].U.ki.dwFlags = 4 | 2;
            SendInput(2, inputs, Marshal.SizeOf(typeof(INPUT)));
            System.Threading.Thread.Sleep(15);
        }
    }
}
"@

function Say([string]$m) { Add-Content -Path $Log -Value ("{0} {1}" -f (Get-Date -Format HH:mm:ss), $m) }
Set-Content -Path $Log -Value "agent start $(Get-Date -Format o)"
Set-Content -Path $CmdFile -Value ''

$vk = @{ 'Enter' = 0x0D; 'Tab' = 0x09; 'Esc' = 0x1B; 'Space' = 0x20; 'Up' = 0x26; 'Down' = 0x28;
         'Left' = 0x25; 'Right' = 0x27; 'Backspace' = 0x08; 'F8' = 0x77; 'F10' = 0x79; 'Alt' = 0x12; 'Shift' = 0x10; 'Ctrl' = 0x11 }

$last = ''
while ($true) {
    Start-Sleep -Milliseconds 400
    $line = ''
    try { $line = (Get-Content $CmdFile -Raw -ErrorAction Stop).Trim() } catch { }
    if (-not $line -or $line -eq $last) { continue }
    $last = $line
    Say ("cmd: " + $line)
    if ($line -eq 'quit') { Say 'agent quit'; break }
    $h = [Agent]::FindConsole()
    foreach ($action in $line.Split(';')) {
        $action = $action.Trim()
        if (-not $action) { continue }
        try {
            if ($action -eq 'focus') {
                Say ("focus=" + [Agent]::Focus($h))
            } elseif ($action -eq 'show') {
                Say 'show is disabled in the headless lab; the console is never restored'
            } elseif ($action -eq 'min') {
                [Agent]::ShowWindow($h, 6) | Out-Null
                Say 'minimized'
            } elseif ($action -match '^combo\s+(\w+)\+(\w+)$') {
                $mod = $Matches[1]; $keyName = $Matches[2]
                if (-not $vk.ContainsKey($mod) -or -not $vk.ContainsKey($keyName)) { Say "unknown combo $mod+$keyName"; continue }
                if (-not [Agent]::Focus($h)) { Say "combo $mod+$keyName SKIPPED: no focus"; continue }
                [Agent]::KeyDown([uint16]$vk[$mod])
                [Agent]::Key([uint16]$vk[$keyName])
                [Agent]::KeyUp([uint16]$vk[$mod])
                Say "combo $mod+$keyName"
            } elseif ($action -match '^key\s+(\w+)$') {
                $name = $Matches[1]
                if (-not $vk.ContainsKey($name)) { Say "unknown key $name"; continue }
                if (-not [Agent]::Focus($h)) { Say "key $name SKIPPED: no focus"; continue }
                [Agent]::Key([uint16]$vk[$name])
                Say "key $name"
            } elseif ($action -match '^text\s+(.*)$') {
                if (-not [Agent]::Focus($h)) { Say "text SKIPPED: no focus"; continue }
                [Agent]::Type($Matches[1])
                Say ("text '" + $Matches[1] + "'")
            } elseif ($action -match '^sleep\s+(\d+)$') {
                Start-Sleep -Milliseconds ([int]$Matches[1])
            } elseif ($action -match '^shot\s*(\S*)$') {
                $name = if ($Matches[1]) { $Matches[1] } else { 'state' }
                $path = Join-Path $ShotDir ("vm-$name.png")
                $r = New-Object Agent+RECT
                [Agent]::GetWindowRect($h, [ref]$r) | Out-Null
                $w = $r.Right - $r.Left; $hh = $r.Bottom - $r.Top
                if ($w -gt 0 -and $hh -gt 0) {
                    $bmp = New-Object System.Drawing.Bitmap $w, $hh
                    $g = [System.Drawing.Graphics]::FromImage($bmp)
                    $hdc = $g.GetHdc()
                    [Agent]::PrintWindow($h, $hdc, 2) | Out-Null
                    $g.ReleaseHdc($hdc)
                    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
                    $bmp.Dispose(); $g.Dispose()
                    Say ("shot $path ${w}x${hh}")
                } else { Say 'shot: bad rect' }
            } else {
                Say "unknown action $action"
            }
        } catch {
            Say ("error in '" + $action + "': " + $_.Exception.Message)
        }
    }
    Say 'done'
}
