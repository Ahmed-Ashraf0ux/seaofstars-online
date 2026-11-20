param([string]$Name='SOS-CoOp-Peer',[string]$User='coop',[string]$Password='CoopLab!2026',[string]$Log='D:\seaofstars-online\local\vm-steam.log')
$ErrorActionPreference='Continue'
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "steam check $(Get-Date -Format o)"
$cred = New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
Invoke-Command -VMName $Name -Credential $cred -ScriptBlock {
    $out = [ordered]@{}
    $out.sos = ((Get-ChildItem 'C:\SOS' | Select-Object Name,Length | ForEach-Object { "$($_.Name)=$($_.Length)" }) -join '; ')
    $vdf = 'C:\Program Files (x86)\Steam\config\loginusers.vdf'
    $out.loginusers = if (Test-Path $vdf) { ((Get-Content $vdf | Select-String -Pattern 'AccountName|MostRecent|PersonaName') | ForEach-Object { $_.Line.Trim() }) -join ' | ' } else { 'no loginusers.vdf' }
    $out.steamRunning = (Get-Process -Name steam -ErrorAction SilentlyContinue) -ne $null
    $out.steamExe = Test-Path 'C:\Program Files (x86)\Steam\steam.exe'
    $out
} | ForEach-Object { $_.GetEnumerator() | ForEach-Object { Say ("$($_.Key) = $($_.Value)") } }
