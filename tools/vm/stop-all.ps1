# Stops every lab process and the VM. Writes local\vm-stop.log.
param([string]$Name='SOS-CoOp-Peer',[string]$User='coop',[string]$Password='CoopLab!2026',
      [bool]$StopVm=$true,[bool]$RestoreSaves=$true,
      [string]$Log='D:\seaofstars-online\local\vm-stop.log')
$ErrorActionPreference='Continue'
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "stop-all $(Get-Date -Format o)"

# 1. guest: stop the game and scheduled tasks
try {
    Import-Module Hyper-V -ErrorAction Stop
    $vm = Get-VM -Name $Name -ErrorAction SilentlyContinue
    if ($vm -and $vm.State -eq 'Running') {
        $cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
        try {
            Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
                foreach ($t in 'SOSGame','SOSPeer','SOSSteam') { & schtasks /End /TN $t 2>&1 | Out-Null; & schtasks /Delete /TN $t /F 2>&1 | Out-Null }
                Get-Process SeaOfStars,SteamPeer -ErrorAction SilentlyContinue | Stop-Process -Force
                'guest tasks ended'
            } -ErrorAction Stop | ForEach-Object { Say "guest: $_" }
        } catch { Say ('guest cleanup skipped: ' + $_.Exception.Message) }
        if ($StopVm) {
            Stop-VM -Name $Name -Force
            Start-Sleep -Seconds 4
            Say ('vm state=' + (Get-VM -Name $Name).State)
        } else {
            Say 'vm left running (-StopVm:$false)'
        }
    } else { Say 'vm not running' }
} catch { Say ('hyperv step failed: ' + $_.Exception.Message) }

# 2. host processes
foreach ($n in 'SeaOfStars','SteamPeer','vmconnect') {
    $p = Get-Process -Name $n -ErrorAction SilentlyContinue
    if ($p) { $p | Stop-Process -Force; Say "killed $n ($($p.Count))" }
}

# 3. helper scripts still looping
Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object {
    $_.CommandLine -match 'console-agent|wait-and-provision|provision2|peer-interactive|push-files|push-plugin|tail-guest-log|launch-game-guest|inspect-guest|check-steam|fix-autologon|ensure-login|start-steam'
} | ForEach-Object {
    try { Stop-Process -Id $_.ProcessId -Force; Say ("stopped helper pid " + $_.ProcessId) } catch { Say ("could not stop " + $_.ProcessId) }
}

# 4. owner saves back from the pre-test backup
if (-not $RestoreSaves) { Say 'save restore skipped'; Say 'done'; return }
try {
    $backup = 'D:\seaofstars-online\local\save-backup-pre-two-client'
    $live = Join-Path $env:USERPROFILE 'AppData\LocalLow\Sabotage Studio\Sea of Stars'
    if (Test-Path $backup) {
        Copy-Item (Join-Path $backup '*') $live -Force -Recurse
        Say 'owner saves restored'
    }
} catch { Say ('save restore failed: ' + $_.Exception.Message) }

Say 'done'
