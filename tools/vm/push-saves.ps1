param([string]$Name='SOS-CoOp-Peer',[string]$User='coop',[string]$Password='CoopLab!2026',
      [string]$Source='',[string]$Log='D:\seaofstars-online\local\vm-saves.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "saves $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
$src = if ($Source) { $Source } else { Join-Path $env:USERPROFILE 'AppData\LocalLow\Sabotage Studio\Sea of Stars' }
if (-not (Test-Path $src)) { Say "no local saves at $src"; exit 1 }
$dest = 'C:\Users\' + $User + '\AppData\LocalLow\Sabotage Studio\Sea of Stars'
Invoke-Command -VMName $Name -Credential $cred -ArgumentList $dest -ScriptBlock {
    param($d) New-Item -ItemType Directory -Force -Path $d | Out-Null
} | Out-Null
foreach ($f in Get-ChildItem $src -File) {
    $bytes = [System.IO.File]::ReadAllBytes($f.FullName)
    $b64 = [Convert]::ToBase64String($bytes)
    Invoke-Command -VMName $Name -Credential $cred -ArgumentList ($dest + '\' + $f.Name), $b64 -ScriptBlock {
        param($p, $d)
        [System.IO.File]::WriteAllBytes($p, [Convert]::FromBase64String($d))
    } | Out-Null
    Say ("pushed " + $f.Name + " (" + $bytes.Length + " bytes)")
}
$list = Invoke-Command -VMName $Name -Credential $cred -ArgumentList $dest -ScriptBlock {
    param($d) (Get-ChildItem $d -File | Select-Object -ExpandProperty Name) -join ', '
}
Say ("guest saves: " + $list)
