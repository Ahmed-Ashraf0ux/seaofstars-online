param([string]$Name='SOS-CoOp-Peer',[string]$User='coop',[string]$Password='CoopLab!2026',[string]$Log='D:\seaofstars-online\local\vm-autologon.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "autologon $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
$r = Invoke-Command -VMName $Name -Credential $cred -ArgumentList $User, $Password -ScriptBlock {
    param($user, $pwd)
    $o = [ordered]@{}
    $wl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
    Set-ItemProperty $wl -Name AutoAdminLogon -Value '1' -Type String -Force
    Set-ItemProperty $wl -Name DefaultUserName -Value $user -Type String -Force
    Set-ItemProperty $wl -Name DefaultDomainName -Value $env:COMPUTERNAME -Type String -Force
    Set-ItemProperty $wl -Name DefaultPassword -Value $pwd -Type String -Force
    Set-ItemProperty $wl -Name ForceAutoLogon -Value '1' -Type String -Force
    $o.autoAdmin = (Get-ItemProperty $wl -Name AutoAdminLogon).AutoAdminLogon
    if (-not (Get-Process -Name steam -ErrorAction SilentlyContinue)) {
        & schtasks /Delete /TN SOSSteam /F 2>&1 | Out-Null
        & schtasks /Create /TN SOSSteam /TR "C:\Program Files (x86)\Steam\steam.exe" /SC ONCE /ST 23:59 /RU "$env:COMPUTERNAME\$user" /IT /F 2>&1 | Out-Null
        $o.run = ((& schtasks /Run /TN SOSSteam 2>&1) -join ' | ')
    }
    Start-Sleep -Seconds 30
    $o.steam = (Get-Process -Name steam -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty SessionId)
    $o.sessions = ((query session 2>&1) -join ' / ')
    $vdf = 'C:\Program Files (x86)\Steam\config\loginusers.vdf'
    $o.login = if (Test-Path $vdf) { ((Get-Content $vdf | Select-String 'AccountName|MostRecent') | ForEach-Object { $_.Line.Trim() }) -join ' | ' } else { 'none' }
    $o
}
$r.GetEnumerator() | ForEach-Object { Say ("guest.$($_.Key) = $($_.Value)") }
