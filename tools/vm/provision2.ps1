# Robust guest provisioning: waits for PowerShell Direct (fresh credentials each attempt), enables
# Guest Service Interface, copies the peer (Copy-VMFile, with a chunked base64 fallback), installs
# Steam. Elevated; writes local\vm-provision2.log.
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$User = 'coop',
    [string]$Password = 'CoopLab!2026',
    [string]$PeerExe = 'D:\seaofstars-online\tools\SteamPeer\bin\Release\net8.0\win-x64\SteamPeer.exe',
    [string]$SteamApi = 'D:\seaofstars-online\tools\native\steam_api64.dll',
    [string]$Log = 'D:\seaofstars-online\local\vm-provision2.log',
    [int]$TimeoutMinutes = 30
)
$ErrorActionPreference = 'Continue'
Import-Module Hyper-V
New-Item -ItemType Directory -Force -Path (Split-Path $Log) | Out-Null
function Say([string]$m) { $line = "$(Get-Date -Format HH:mm:ss) $m"; Add-Content -Path $Log -Value $line; Write-Host $line }
Set-Content -Path $Log -Value "provision2 $(Get-Date -Format o)"

function New-Cred {
    New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
}

# 1. Guest Service Interface must be on before Copy-VMFile can work.
$vm = Get-VM -Name $Name
$gsi = Get-VMIntegrationService -VMName $Name -Name 'Guest Service Interface'
if (-not $gsi.Enabled) {
    Say 'enabling Guest Service Interface (vm stop/start)'
    if ($vm.State -ne 'Off') { Stop-VM -Name $Name -Force; Start-Sleep -Seconds 4 }
    Set-VMIntegrationService -VMName $Name -Name 'Guest Service Interface' -Enabled $true
    Start-VM -Name $Name
    Start-Sleep -Seconds 10
} else {
    Say 'Guest Service Interface already enabled'
}
if ((Get-VM -Name $Name).State -eq 'Off') { Start-VM -Name $Name }

# 2. Wait for PowerShell Direct.
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
$ready = $false
while ((Get-Date) -lt $deadline) {
    try {
        $probe = Invoke-Command -VMName $Name -Credential (New-Cred) -ScriptBlock { $env:COMPUTERNAME } -ErrorAction Stop
        if ($probe) { Say "guest up: $probe"; $ready = $true; break }
    } catch {
        Start-Sleep -Seconds 15
    }
}
if (-not $ready) { Say 'guest never answered PowerShell Direct'; exit 1 }

function Guest([scriptblock]$block, [object[]]$args = @()) {
    return Invoke-Command -VMName $Name -Credential (New-Cred) -ScriptBlock $block -ArgumentList $args -ErrorAction Stop
}

# 3. Prepare the folder and the Steam installer inside the guest.
try {
    Guest { New-Item -ItemType Directory -Force -Path 'C:\SOS' | Out-Null; 'dir ready' } | ForEach-Object { Say "guest: $_" }
} catch { Say ('guest prep failed: ' + $_.Exception.Message) }

try {
    Guest {
        $ProgressPreference = 'SilentlyContinue'
        if (-not (Test-Path 'C:\SOS\SteamSetup.exe')) {
            Invoke-WebRequest -Uri 'https://cdn.akamai.steamstatic.com/client/installer/SteamSetup.exe' -OutFile 'C:\SOS\SteamSetup.exe'
        }
        'steam setup bytes: ' + (Get-Item 'C:\SOS\SteamSetup.exe').Length
    } | ForEach-Object { Say "guest: $_" }
} catch { Say ('steam download failed: ' + $_.Exception.Message) }

# 4. Copy the peer: Copy-VMFile first, chunked base64 over PowerShell Direct as fallback.
function Send-File([string]$local, [string]$remote) {
    try {
        Copy-VMFile -VMName $Name -SourcePath $local -DestinationPath $remote -CreateFullPath -FileSource Host -Force -ErrorAction Stop
        Say "copy-vmfile ok: $remote"
        return $true
    } catch {
        Say ("copy-vmfile failed ($($_.Exception.Message)); using base64 transfer for $remote")
    }
    try {
        $bytes = [System.IO.File]::ReadAllBytes($local)
        $chunk = 192KB
        $total = [math]::Ceiling($bytes.Length / $chunk)
        Guest { param($path) if (Test-Path $path) { Remove-Item $path -Force } } @($remote) | Out-Null
        for ($i = 0; $i -lt $total; $i++) {
            $offset = $i * $chunk
            $length = [math]::Min($chunk, $bytes.Length - $offset)
            $b64 = [Convert]::ToBase64String($bytes, $offset, $length)
            Guest {
                param($path, $data, $first)
                $bytes = [Convert]::FromBase64String($data)
                $mode = if ($first) { 'Create' } else { 'Append' }
                $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::$mode, [System.IO.FileAccess]::Write)
                try { $fs.Write($bytes, 0, $bytes.Length) } finally { $fs.Dispose() }
            } @($remote, $b64, ($i -eq 0)) | Out-Null
            if ($i % 50 -eq 0) { Say ("  $remote chunk $i/$total") }
        }
        $remoteSize = Guest { param($path) (Get-Item $path).Length } @($remote)
        Say "base64 transfer ok: $remote ($remoteSize bytes, local $($bytes.Length))"
        return ($remoteSize -eq $bytes.Length)
    } catch {
        Say ('base64 transfer failed: ' + $_.Exception.Message)
        return $false
    }
}

$null = Send-File $PeerExe 'C:\SOS\SteamPeer.exe'
$null = Send-File $SteamApi 'C:\SOS\steam_api64.dll'
$appid = Join-Path $env:TEMP 'sos-appid480.txt'
Set-Content -Path $appid -Value '480' -NoNewline
$null = Send-File $appid 'C:\SOS\steam_appid.txt'

# 5. Install Steam silently and start it.
try {
    Guest {
        if (-not (Test-Path 'C:\Program Files (x86)\Steam\steam.exe')) {
            Start-Process -FilePath 'C:\SOS\SteamSetup.exe' -ArgumentList '/S' -Wait
        }
        $steam = 'C:\Program Files (x86)\Steam\steam.exe'
        'steam exe: ' + (Test-Path $steam)
        if (Test-Path $steam) { Start-Process -FilePath $steam }
        'C:\SOS: ' + ((Get-ChildItem 'C:\SOS' | Select-Object -ExpandProperty Name) -join ', ')
    } | ForEach-Object { Say "guest: $_" }
} catch { Say ('steam install failed: ' + $_.Exception.Message) }

Say 'done: guest should have Steam running and the peer staged in C:\SOS'
