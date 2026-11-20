# Runs the Steam peer in the guest's console session via the Task Scheduler COM API
# (interactive token, no password), then returns its log.
param(
    [Parameter(Mandatory=$true)][string]$Lobby,
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [int]$Seconds = 45,
    [string]$Key = 'soso1',
    [string]$Log = 'D:\seaofstars-online\local\vm-peer3.log'
)
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "peer3 $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))

$start = Invoke-Command -VMName $Name -Credential $cred -ArgumentList $Lobby, $Key, $Seconds -ScriptBlock {
    param($lobby, $key, $seconds)
    if (Test-Path 'C:\SOS\peer.log') { Remove-Item 'C:\SOS\peer.log' -Force }
    $cmd = "cmd /c C:\SOS\SteamPeer.exe join $lobby $key --seconds $seconds --char VALERE > C:\SOS\peer.log 2>&1"
    $svc = New-Object -ComObject Schedule.Service
    $svc.Connect()
    $root = $svc.GetFolder('\')
    try { $root.DeleteTask('SOSPeer', 0) } catch {}
    $td = $svc.NewTask(0)
    $td.RegistrationInfo.Description = 'Sea of Stars Online peer'
    $action = $td.Actions.Create(0)
    $action.Path = 'cmd.exe'
    $action.Arguments = "/c C:\SOS\SteamPeer.exe join $lobby $key --seconds $seconds --char VALERE > C:\SOS\peer.log 2>&1"
    $action.WorkingDirectory = 'C:\SOS'
    $td.Settings.ExecutionTimeLimit = 'PT10M'
    $td.Settings.AllowDemandStart = $true
    $td.Principal.UserId = "$env:COMPUTERNAME\$env:USERNAME"
    $td.Principal.LogonType = 3   # TASK_LOGON_INTERACTIVE_TOKEN: runs in the console session
    try {
        $root.RegisterTaskDefinition('SOSPeer', $td, 6, $null, $null, 3) | Out-Null
        $task = $root.GetTask('SOSPeer')
        $task.Run($null) | Out-Null
        'task started'
    } catch {
        'task error: ' + $_.Exception.Message
    }
} | Out-String
Say ("guest: " + $start.Trim())

Start-Sleep -Seconds ($Seconds + 12)
$out = Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    if (Test-Path 'C:\SOS\peer.log') { Get-Content 'C:\SOS\peer.log' } else { 'no peer log' }
}
$out | ForEach-Object { Say ("peer: " + $_) }
Say 'done'
