# Pushes files into the VM over PowerShell Direct (chunked base64), independent of Guest Services.
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [string[]]$Files = @(
        'D:\seaofstars-online\tools\SteamPeer\bin\Release\net8.0\win-x64\SteamPeer.exe=C:\SOS\SteamPeer.exe',
        'D:\seaofstars-online\tools\native\steam_api64.dll=C:\SOS\steam_api64.dll'
    ),
    [string]$Log = 'D:\seaofstars-online\local\vm-push.log'
)
$ErrorActionPreference = 'Continue'
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "push $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))

Invoke-Command -VMName $Name -Credential $cred -ScriptBlock { New-Item -ItemType Directory -Force -Path 'C:\SOS' | Out-Null } | Out-Null

foreach ($entry in $Files) {
    $parts = $entry.Split('=')
    $local = $parts[0]; $remote = $parts[1]
    if (-not (Test-Path $local)) { Say "missing $local"; continue }
    $bytes = [System.IO.File]::ReadAllBytes($local)
    $chunk = 256KB
    $total = [int][math]::Ceiling($bytes.Length / $chunk)
    Say "pushing $local -> $remote ($($bytes.Length) bytes, $total chunks)"
    Invoke-Command -VMName $Name -Credential $cred -ArgumentList $remote -ScriptBlock {
        param($path)
        if (Test-Path $path) { Remove-Item $path -Force }
        New-Item -ItemType File -Path $path -Force | Out-Null
    } | Out-Null
    $ok = $true
    for ($i = 0; $i -lt $total; $i++) {
        $offset = $i * $chunk
        $length = [math]::Min($chunk, $bytes.Length - $offset)
        $b64 = [Convert]::ToBase64String($bytes, $offset, $length)
        try {
            Invoke-Command -VMName $Name -Credential $cred -ArgumentList $remote, $b64 -ScriptBlock {
                param($path, $data)
                $raw = [Convert]::FromBase64String($data)
                $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write)
                try { $fs.Write($raw, 0, $raw.Length) } finally { $fs.Dispose() }
            } -ErrorAction Stop | Out-Null
        } catch {
            Say ("chunk $i failed: " + $_.Exception.Message)
            $ok = $false
            break
        }
        if ($i % 40 -eq 0) { Say "  $i/$total" }
    }
    if ($ok) {
        $size = Invoke-Command -VMName $Name -Credential $cred -ArgumentList $remote -ScriptBlock { param($p) (Get-Item $p).Length }
        Say "done $remote size=$size local=$($bytes.Length) match=$($size -eq $bytes.Length)"
    }
}

$appid = Join-Path $env:TEMP 'sos-appid.txt'
Set-Content -Path $appid -Value '480' -NoNewline
Invoke-Command -VMName $Name -Credential $cred -ArgumentList '480' -ScriptBlock {
    param($v)
    Set-Content -Path 'C:\SOS\steam_appid.txt' -Value $v -NoNewline
} | Out-Null
Say 'appid written'
Say 'push complete'
