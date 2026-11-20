param([string]$Name='SOS-CoOp-Peer',[string]$User='coop',[string]$Password='CoopLab!2026',[string]$Log='D:\seaofstars-online\local\vm-install-guest.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "install-in-guest $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
$out = Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    $r = [ordered]@{}
    $vol = Get-Volume | Where-Object { $_.FileSystemLabel -eq 'PAYLOAD' } | Select-Object -First 1
    if (-not $vol) { $r.error = 'payload volume not found'; return $r }
    $d = $vol.DriveLetter
    $r.payload = "${d}:"
    robocopy "${d}:\Game" 'C:\SOSGame' /E /NFL /NDL /NJH /NJS /R:1 /W:1 | Out-Null
    robocopy "${d}:\Mod" 'C:\Mod' /E /NFL /NDL /NJH /NJS /R:1 /W:1 | Out-Null
    $r.gameExe = Test-Path 'C:\SOSGame\SeaOfStars.exe'
    $r.modFiles = ((Get-ChildItem 'C:\Mod' -Recurse -File | Select-Object -ExpandProperty Name) -join ',')
    $r.installLog = (& powershell -NoProfile -ExecutionPolicy Bypass -File 'C:\Mod\install.ps1' -GameDir 'C:\SOSGame' 2>&1 | Out-String)
    $r.bepinex = Test-Path 'C:\SOSGame\BepInEx\core\BepInEx.Unity.IL2CPP.dll'
    $r.plugin = Test-Path 'C:\SOSGame\BepInEx\plugins\SeaOfStarsOnline\SeaOfStarsOnline.dll'
    $r.appid = if (Test-Path 'C:\SOSGame\steam_appid.txt') { Get-Content 'C:\SOSGame\steam_appid.txt' } else { 'missing' }
    $r
}
$out.GetEnumerator() | ForEach-Object { Say ("guest.$($_.Key) = " + (($_.Value -replace "`r?`n", ' | '))) }
