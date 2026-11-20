param([string]$Name='SOS-CoOp-Peer',[string]$User='coop',[string]$Password='CoopLab!2026',[string]$Log='D:\seaofstars-online\local\vm-guest.log')
$ErrorActionPreference='Continue'
Import-Module Hyper-V
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "guest inspect $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
try {
  $info = Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    $out = [ordered]@{}
    $out.os = (Get-CimInstance Win32_OperatingSystem).Caption
    $out.build = (Get-CimInstance Win32_OperatingSystem).BuildNumber
    $out.host = $env:COMPUTERNAME
    $out.whoami = (whoami)
    $out.oobe = (Get-Process -Name 'oobe' -ErrorAction SilentlyContinue) -ne $null
    $out.explorer = (Get-Process -Name 'explorer' -ErrorAction SilentlyContinue) -ne $null
    $out.ip = (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -notlike '127.*' } | Select-Object -ExpandProperty IPAddress) -join ','
    $out.sos = (Test-Path 'C:\SOS')
    if (Test-Path 'C:\SOS') { $out.sosFiles = ((Get-ChildItem 'C:\SOS' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name) -join ',') }
    $out.steam = (Test-Path 'C:\Program Files (x86)\Steam\steam.exe')
    try { $out.inet = (Test-NetConnection -ComputerName 'api.steampowered.com' -Port 443 -InformationLevel Quiet -WarningAction SilentlyContinue) } catch { $out.inet = 'check failed' }
    $out.dns = try { (Resolve-DnsName 'steamcommunity.com' -ErrorAction Stop | Select-Object -First 1).Name } catch { 'dns failed' }
    $out
  } -ErrorAction Stop
  $info.GetEnumerator() | ForEach-Object { Say ("$($_.Key) = $($_.Value)") }
} catch {
  Say ('invoke failed: ' + $_.Exception.Message)
}
