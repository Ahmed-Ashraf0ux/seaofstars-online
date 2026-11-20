# Copies a file out of the guest over PowerShell Direct in base64 chunks. Copy-VMFile fails with
# 0x80070015 on this host, so every guest transfer (plugin, saves, logs) uses this path.
#
#   powershell -ExecutionPolicy Bypass -File tools\vm\pull-guest-log.ps1 -Dest local\run-x\guest-1.log
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [string]$Src = 'C:\SOSGame\BepInEx\config\seaofstars-online\plugin.log',
    [Parameter(Mandatory = $true)][string]$Dest,
    [int]$ChunkBytes = 262144,
    [string]$Log = ''
)
$ErrorActionPreference = 'Continue'
Import-Module Hyper-V
function Say([string]$m) { if ($Log) { Add-Content -Path $Log -Value "$(Get-Date -Format HH:mm:ss) $m" }; Write-Host $m }
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))

$exists = Invoke-Command -ErrorAction Stop -VMName $Name -Credential $cred -ArgumentList $Src -ScriptBlock {
    param($p) Test-Path $p
}
if (-not $exists) { Say "guest file missing: $Src"; exit 1 }

$dir = Split-Path -Parent $Dest
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
$fs = [System.IO.File]::Open($Dest, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
$offset = 0
try {
    while ($true) {
        $b64 = Invoke-Command -ErrorAction Stop -VMName $Name -Credential $cred -ArgumentList $Src, $offset, $ChunkBytes -ScriptBlock {
            param($p, $off, $len)
            $fs = [System.IO.File]::Open($p, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
            try {
                if ($off -ge $fs.Length) { return '' }
                $fs.Seek($off, [System.IO.SeekOrigin]::Begin) | Out-Null
                $n = [math]::Min($len, $fs.Length - $off)
                $buf = New-Object byte[] $n
                $read = $fs.Read($buf, 0, $buf.Length)
                if ($read -le 0) { return '' }
                return [Convert]::ToBase64String($buf, 0, $read)
            } finally { $fs.Dispose() }
        }
        if (-not $b64) { break }
        $bytes = [Convert]::FromBase64String($b64)
        $fs.Write($bytes, 0, $bytes.Length)
        $offset += $bytes.Length
    }
} finally { $fs.Dispose() }
Say "pulled $Src -> $Dest ($offset bytes)"
