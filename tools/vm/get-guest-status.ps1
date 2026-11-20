# Reads the guest game's plugin log and process state over PowerShell Direct, as one JSON line.
# Cheap enough to poll every few seconds while run-lab.ps1 waits for readiness.
#
#   powershell -ExecutionPolicy Bypass -File tools\vm\get-guest-status.ps1
# Prints e.g. {"peers":2,"connected":2,"bindings":2,"bot":true,"ingame":true,"proc":"pid=123 session=1"}
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [string]$LogPath = 'C:\SOSGame\BepInEx\config\seaofstars-online\plugin.log',
    [string]$Out = ''
)
$ErrorActionPreference = 'Continue'
$json = '{"error":"guest unreachable"}'
try {
    Import-Module Hyper-V -ErrorAction Stop
    $cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
    $json = Invoke-Command -ErrorAction Stop -VMName $Name -Credential $cred -ArgumentList $LogPath -ScriptBlock {
        param($logPath)
        $o = [ordered]@{ peers = 0; connected = 0; bindings = 0; bot = $false; ingame = $false; proc = 'gone'; size = 0 }
        try {
            $p = Get-Process -Name SeaOfStars -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($p) { $o.proc = "pid=$($p.Id) session=$($p.SessionId)" }
            if (Test-Path $logPath) {
                $fs = [System.IO.File]::Open($logPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
                try {
                    $text = (New-Object System.IO.StreamReader($fs)).ReadToEnd()
                    $o.size = $text.Length
                } finally { $fs.Dispose() }
                $m = [regex]::Matches($text, 'session: peers=(\d+) connected=(\d+)')
                if ($m.Count -gt 0) {
                    $o.peers = [int]$m[$m.Count - 1].Groups[1].Value
                    $o.connected = [int]$m[$m.Count - 1].Groups[2].Value
                }
                $o.bindings = ([regex]::Matches($text, 'coop: remote player bound to')).Count
                $o.bot = [bool]([regex]::Match($text, 'bot: stopped')).Success
                $o.ingame = [bool]([regex]::Match($text, 'sync: t=')).Success
            }
        } catch { $o.error = $_.Exception.Message }
        $o | ConvertTo-Json -Compress
    }
} catch {
    $json = (@{ error = $_.Exception.Message } | ConvertTo-Json -Compress)
}
if ($Out) { try { Set-Content -Path $Out -Value $json -Encoding UTF8 } catch { } }
Write-Output $json
