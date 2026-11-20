# Pushes the staged plugin package into the guest and runs the guest-side install.ps1.
# Copy-VMFile fails with 0x80070015 on this host; the transfer is a chunked base64 push.
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [string]$RepoRoot = 'D:\seaofstars-online',
    [string]$GuestGameDir = 'C:\SOSGame',
    [string]$Log = 'D:\seaofstars-online\local\vm-push-plugin.log'
)
$ErrorActionPreference = 'Continue'
Import-Module Hyper-V
function Say([string]$m) { $l = "$(Get-Date -Format HH:mm:ss) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "push-plugin $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    New-Item -ItemType Directory -Force -Path 'C:\Mod\plugin\native' | Out-Null
} | Out-Null

function Push([string]$local, [string]$remote) {
    $bytes = [System.IO.File]::ReadAllBytes($local)
    $chunk = 262144
    $total = [int][math]::Ceiling($bytes.Length / $chunk)
    Invoke-Command -VMName $Name -Credential $cred -ArgumentList $remote -ScriptBlock {
        param($p) if (Test-Path $p) { Remove-Item $p -Force }; New-Item -ItemType File -Path $p -Force | Out-Null
    } | Out-Null
    for ($i = 0; $i -lt $total; $i++) {
        $off = $i * $chunk; $len = [math]::Min($chunk, $bytes.Length - $off)
        $b64 = [Convert]::ToBase64String($bytes, $off, $len)
        Invoke-Command -VMName $Name -Credential $cred -ArgumentList $remote, $b64 -ScriptBlock {
            param($p, $d)
            $raw = [Convert]::FromBase64String($d)
            $fs = [System.IO.File]::Open($p, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write)
            try { $fs.Write($raw, 0, $raw.Length) } finally { $fs.Dispose() }
        } | Out-Null
    }
    $size = Invoke-Command -VMName $Name -Credential $cred -ArgumentList $remote -ScriptBlock { param($p) (Get-Item $p).Length }
    Say ("pushed $remote size=$size local=$($bytes.Length) match=$($size -eq $bytes.Length)")
    if ($size -ne $bytes.Length) { throw "size mismatch for $remote" }
}

Push (Join-Path $RepoRoot 'plugin\SeaOfStarsOnline.dll') 'C:\Mod\plugin\SeaOfStarsOnline.dll'
Push (Join-Path $RepoRoot 'plugin\native\steam_api64.dll') 'C:\Mod\plugin\native\steam_api64.dll'
# The installer script itself is small; keep the guest copy current too.
Push (Join-Path $RepoRoot 'install.ps1') 'C:\Mod\install.ps1'

$r = Invoke-Command -VMName $Name -Credential $cred -ArgumentList $GuestGameDir -ScriptBlock {
    param($gameDir)
    $out = & powershell -NoProfile -ExecutionPolicy Bypass -File 'C:\Mod\install.ps1' -GameDir $gameDir 2>&1 | Out-String
    $o = [ordered]@{ log = ($out -replace "`r?`n", ' | ') }
    $o.plugin = Test-Path (Join-Path $gameDir 'BepInEx\plugins\SeaOfStarsOnline\SeaOfStarsOnline.dll')
    $o.native = Test-Path (Join-Path $gameDir 'BepInEx\plugins\SeaOfStarsOnline\native\steam_api64.dll')
    $o.game = Test-Path (Join-Path $gameDir 'SeaOfStars.exe')
    $o
}
$r.GetEnumerator() | ForEach-Object { Say ("guest.$($_.Key) = $($_.Value)") }
if (-not $r.plugin -or -not $r.native) { exit 1 }
