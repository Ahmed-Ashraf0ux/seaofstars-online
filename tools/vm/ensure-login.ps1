param([string]$Name='SOS-CoOp-Peer',[string]$User='coop',[string]$Password='CoopLab!2026',
      [string]$Log='D:\seaofstars-online\local\vm-login.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "ensure-login $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))

$state = Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    $o = [ordered]@{}
    $o.host = $env:COMPUTERNAME
    $o.sessions = ((query session 2>&1) -join ' / ')
    $wl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
    $o.autoAdmin = (Get-ItemProperty $wl -Name AutoAdminLogon -ErrorAction SilentlyContinue).AutoAdminLogon
    $o.defaultUser = (Get-ItemProperty $wl -Name DefaultUserName -ErrorAction SilentlyContinue).DefaultUserName
    $o.defaultDomain = (Get-ItemProperty $wl -Name DefaultDomainName -ErrorAction SilentlyContinue).DefaultDomainName
    $o
}
$state.GetEnumerator() | ForEach-Object { Say ("guest.$($_.Key) = $($_.Value)") }

if ($state.sessions -notmatch 'coop') {
    Say 'no console user; typing the password with the virtual keyboard'
    $ns = 'root\virtualization\v2'
    $vmObj = Get-WmiObject -Namespace $ns -Class Msvm_ComputerSystem -Filter "ElementName='$Name'"
    $kb = Get-WmiObject -Namespace $ns -Class Msvm_Keyboard -Filter "SystemName='$($vmObj.Name)'"
    $kb.PressKey(32); Start-Sleep -Milliseconds 80; $kb.ReleaseKey(32)
    Start-Sleep -Milliseconds 800
    $kb.TypeText($Password)
    Start-Sleep -Milliseconds 400
    $kb.PressKey(13); Start-Sleep -Milliseconds 80; $kb.ReleaseKey(13)
    Say 'password typed'
    Start-Sleep -Seconds 15
    $after = Invoke-Command -VMName $Name -Credential $cred -ScriptBlock { ((query session 2>&1) -join ' / ') }
    Say ('sessions after login: ' + $after)
}
