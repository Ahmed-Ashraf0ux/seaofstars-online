param([string]$Name='SOS-CoOp-Peer',[string]$User='coop',[string]$Password='CoopLab!2026',
      [string]$Lobby='109775245120961497',[string]$Log='D:\seaofstars-online\local\vm-peer-diag.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "peer diag $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
$out = Invoke-Command -VMName $Name -Credential $cred -ArgumentList $Lobby, $User, $Password -ScriptBlock {
    param($lobby, $user, $pwd)
    $r = [ordered]@{}
    $r.steamSession = (Get-Process -Name steam -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty SessionId)
    $r.steamExeSession = (Get-Process -Name steamwebhelper -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty SessionId)
    $r.mySession = (Get-Process -Id $PID).SessionId
    $r.sessions = ((query session 2>&1) -join ' / ')
    & schtasks /Delete /TN SOSPeer /F 2>&1 | Out-Null
    $inner = "C:\SOS\SteamPeer.exe join $lobby soso1 --seconds 30 --char VALERE > C:\SOS\peer.log 2>&1"
    $r.create = (& schtasks /Create /TN SOSPeer /TR "cmd /c $inner" /SC ONCE /ST 00:00 /RU $user /RP $pwd /IT /F 2>&1) -join ' | '
    $r.run = (& schtasks /Run /TN SOSPeer 2>&1) -join ' | '
    Start-Sleep -Seconds 12
    $r.query = ((& schtasks /Query /TN SOSPeer /V /FO LIST 2>&1) | Select-String -Pattern 'Status|Last Result|结果|任务') -join ' | '
    $r.steamPeer = (Get-Process -Name SteamPeer -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty SessionId)
    $r.peerLog = if (Test-Path 'C:\SOS\peer.log') { (Get-Content 'C:\SOS\peer.log' -TotalCount 12) -join ' || ' } else { 'no log' }
    $r
}
$out.GetEnumerator() | ForEach-Object { Say ("$($_.Key) = $($_.Value)") }
