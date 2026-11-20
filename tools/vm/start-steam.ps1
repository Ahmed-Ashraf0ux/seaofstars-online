# Starts the lab VM (optional) and Steam in the guest's interactive session.
# No window is opened or raised on the host; Steam runs inside the VM.
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [switch]$StartVm,
    [int]$BootSeconds = 180,
    [string]$Log = 'D:\seaofstars-online\local\vm-startsteam.log'
)
$ErrorActionPreference = 'Continue'
Import-Module Hyper-V
function Say([string]$m) { $l = "$(Get-Date -Format HH:mm:ss) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "start steam $(Get-Date -Format o)"

if ($StartVm) {
    $vm = Get-VM -Name $Name -ErrorAction SilentlyContinue
    if (-not $vm) { Say "VM $Name not found"; exit 1 }
    if ($vm.State -ne 'Running') {
        Say "starting VM $Name"
        Start-VM -Name $Name | Out-Null
        $deadline = (Get-Date).AddSeconds($BootSeconds)
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Seconds 3
            try {
                $hb = (Get-VMIntegrationService -VMName $Name -Name 'Heartbeat').PrimaryStatusDescription
                if ($hb -eq 'OK') { Say 'guest heartbeat OK'; break }
            } catch { }
        }
    } else { Say 'VM already running' }
}

$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
$r = Invoke-Command -VMName $Name -Credential $cred -ArgumentList $User -ScriptBlock {
    param($user)
    $o = [ordered]@{}
    $o.sessions = ((query session 2>&1) -join ' / ')
    $o.running = (Get-Process -Name steam -ErrorAction SilentlyContinue) -ne $null
    if (-not $o.running) {
        & schtasks /Delete /TN SOSSteam /F 2>&1 | Out-Null
        $create = & schtasks /Create /TN SOSSteam /TR 'C:\Program Files (x86)\Steam\steam.exe -silent' /SC ONCE /ST 23:59 /RU "$env:COMPUTERNAME\$user" /IT /F 2>&1
        $o.create = ($create -join ' | ')
        $o.run = ((& schtasks /Run /TN SOSSteam 2>&1) -join ' | ')
        Start-Sleep -Seconds 25
    }
    $o.runningAfter = (Get-Process -Name steam -ErrorAction SilentlyContinue) -ne $null
    $o.steamSession = (Get-Process -Name steam -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty SessionId)
    $o
}
$r.GetEnumerator() | ForEach-Object { Say ("guest.$($_.Key) = $($_.Value)") }
if (-not $r.runningAfter) { Say 'steam is not running in the guest'; exit 1 }
