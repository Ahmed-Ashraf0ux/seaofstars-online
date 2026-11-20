# Copies SteamPeer.exe into the guest. Copy-VMFile fails with 0x80070015 on this host, so the
# transfer uses the same chunked base64 push as push-plugin.ps1.
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [string]$Src = 'D:\seaofstars-online\tools\SteamPeer\bin\Release\net8.0\win-x64\publish\SteamPeer.exe',
    [string]$Dest = 'C:\SOS\SteamPeer.exe',
    [string]$Log = 'D:\seaofstars-online\local\vm-copypeer.log'
)
$ErrorActionPreference = 'Continue'
Import-Module Hyper-V
function Say([string]$m) { $l = "$(Get-Date -Format HH:mm:ss) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "copy peer $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))

Invoke-Command -VMName $Name -Credential $cred -ArgumentList $Dest -ScriptBlock {
    param($p)
    $dir = Split-Path -Parent $p
    if ($dir) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    if (Test-Path $p) { Remove-Item $p -Force }
} | Out-Null

$bytes = [System.IO.File]::ReadAllBytes($Src)
$chunk = 262144
$total = [int][math]::Ceiling($bytes.Length / $chunk)
for ($i = 0; $i -lt $total; $i++) {
    $off = $i * $chunk
    $len = [math]::Min($chunk, $bytes.Length - $off)
    $b64 = [Convert]::ToBase64String($bytes, $off, $len)
    Invoke-Command -VMName $Name -Credential $cred -ArgumentList $Dest, $b64 -ScriptBlock {
        param($p, $d)
        $raw = [Convert]::FromBase64String($d)
        $fs = [System.IO.File]::Open($p, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write)
        try { $fs.Write($raw, 0, $raw.Length) } finally { $fs.Dispose() }
    } | Out-Null
}
$size = Invoke-Command -VMName $Name -Credential $cred -ArgumentList $Dest -ScriptBlock { param($p) (Get-Item $p).Length }
Say "pushed $Dest size=$size local=$($bytes.Length) match=$($size -eq $bytes.Length)"
if ($size -ne $bytes.Length) { exit 1 }
