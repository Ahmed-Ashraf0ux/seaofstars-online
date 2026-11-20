# Runs the Steam peer inside the guest's console session (where Steam runs), reads its log.
param([Parameter(Mandatory=$true)][string]$Lobby,[int]$Seconds=45,
      [string]$Name='SOS-CoOp-Peer',[string]$User='coop',[string]$Password='CoopLab!2026',
      [string]$Log='D:\seaofstars-online\local\vm-peer-int.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "peer-interactive $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))

$setup = Invoke-Command -VMName $Name -Credential $cred -ArgumentList $Lobby, $Seconds, $User -ScriptBlock {
    param($lobby, $seconds, $user)
    $result = @{}
    if (Test-Path 'C:\SOS\peer.log') { Remove-Item 'C:\SOS\peer.log' -Force }
    $inner = "cmd /c C:\SOS\SteamPeer.exe join $lobby soso1 --seconds $seconds --char VALERE > C:\SOS\peer.log 2>&1"

    # 1) schtasks without a stored password, interactive token
    & schtasks /Delete /TN SOSPeer /F 2>&1 | Out-Null
    $create = & schtasks /Create /TN SOSPeer /TR $inner /SC ONCE /ST 23:59 /RU "$env:COMPUTERNAME\$user" /IT /F 2>&1
    $result.create = ($create -join ' | ')
    $run = & schtasks /Run /TN SOSPeer 2>&1
    $result.schtasksRun = ($run -join ' | ')
    Start-Sleep -Seconds 4
    $result.proc = (Get-Process -Name SteamPeer -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty SessionId)

    # 2) COM fallback if the process is not there
    if (-not $result.proc) {
        try {
            $svc = New-Object -ComObject Schedule.Service
            $svc.Connect()
            $root = $svc.GetFolder('\')
            $td = $svc.NewTask(0)
            $act = $td.Actions.Create(0)
            $act.Path = 'cmd.exe'
            $act.Arguments = "/c C:\SOS\SteamPeer.exe join $lobby soso1 --seconds $seconds --char VALERE > C:\SOS\peer.log 2>&1"
            $act.WorkingDirectory = 'C:\SOS'
            $td.Settings.AllowDemandStart = $true
            $td.Settings.ExecutionTimeLimit = 'PT5M'
            $td.Principal.UserId = "$env:COMPUTERNAME\$user"
            $td.Principal.LogonType = 3
            $root.RegisterTaskDefinition('SOSPeer', $td, 6, $null, $null, 3) | Out-Null
            $root.GetTask('SOSPeer').Run($null) | Out-Null
            Start-Sleep -Seconds 4
            $result.comRun = 'ok'
            $result.proc2 = (Get-Process -Name SteamPeer -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty SessionId)
        } catch {
            $result.comRun = 'failed: ' + $_.Exception.Message
        }
    }
    $result
}
$setup.GetEnumerator() | ForEach-Object { Say ("guest.$($_.Key) = $($_.Value)") }

Start-Sleep -Seconds ($Seconds + 10)
$out = Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    if (Test-Path 'C:\SOS\peer.log') { Get-Content 'C:\SOS\peer.log' } else { 'no peer log' }
}
$out | ForEach-Object { Say ("peer: " + $_) }
Say 'done'
