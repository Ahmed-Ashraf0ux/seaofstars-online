param([string]$Name='SOS-CoOp-Peer',[string]$User='coop',[string]$Password='CoopLab!2026',[string]$Log='D:\seaofstars-online\local\vm-guestgame.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "guest game log $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
$r = Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    $o = [ordered]@{}
    $log = 'C:\SOSGame\BepInEx\config\seaofstars-online\plugin.log'
    $o.exists = Test-Path $log
    if ($o.exists) { $o.tail = ((Get-Content $log -Tail 8) -join ' || ') }
    $p = Get-Process -Name SeaOfStars -ErrorAction SilentlyContinue | Select-Object -First 1
    $o.proc = if ($p) { "pid=$($p.Id) cpu=$([math]::Round($p.CPU,1)) ws=$([math]::Round($p.WorkingSet64/1MB))MB" } else { 'gone' }
    $o
}
$r.GetEnumerator() | ForEach-Object { Say ("guest.$($_.Key) = $($_.Value)") }
