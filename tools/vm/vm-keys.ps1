# Sends keystrokes to a VM through Msvm_Keyboard (WMI). No window, no focus, works minimized.
#   powershell -File vm-keys.ps1 -Name SOS-CoOp-Peer -Actions "key:16;key:121;release:121;release:16;sleep:1200;type:dir;enter"
param(
    [string]$Name = 'SOS-CoOp-Peer',
    [string]$Actions = '',
    [string]$ActionsFile = '',
    [string]$Log = 'D:\seaofstars-online\local\vm-keys.log'
)
$ErrorActionPreference='Continue'
function Say([string]$m){ $l="$((Get-Date -Format HH:mm:ss)) $m"; Add-Content -Path $Log -Value $l; Write-Host $l }
Set-Content -Path $Log -Value "vm-keys $(Get-Date -Format o)"
try {
$ns = 'root\virtualization\v2'
$vmObj = Get-WmiObject -Namespace $ns -Class Msvm_ComputerSystem -Filter "ElementName='$Name'"
if (-not $vmObj) { throw "VM $Name not found" }
$kb = Get-WmiObject -Namespace $ns -Class Msvm_Keyboard -Filter "SystemName='$($vmObj.Name)'"
if (-not $kb) { throw 'Msvm_Keyboard not found for the VM' }


function Press([int]$vk) { $r = $kb.PressKey([uint32]$vk); if ($r -ne 0) { Say "press $vk rc=$r" } }
function Release([int]$vk) { $r = $kb.ReleaseKey([uint32]$vk); if ($r -ne 0) { Say "release $vk rc=$r" } }
function TypeIt([string]$t) { $r = $kb.TypeText($t); if ($r -ne 0) { Say "type rc=$r" } }

if ($ActionsFile) { $Actions = (Get-Content $ActionsFile -Raw).Trim() }
Say ('actions: ' + $Actions)
foreach ($a in $Actions.Split(';')) {
    $a = $a.Trim()
    if (-not $a) { continue }
    if ($a -match '^press:(\d+)$') { Press ([int]$Matches[1]) }
    elseif ($a -match '^release:(\d+)$') { Release ([int]$Matches[1]) }
    elseif ($a -match '^key:(\d+)$') { $v=[int]$Matches[1]; Press $v; Start-Sleep -Milliseconds 60; Release $v }
    elseif ($a -match '^type:(.*)$') { TypeIt $Matches[1] }
    elseif ($a -match '^sleep:(\d+)$') { Start-Sleep -Milliseconds ([int]$Matches[1]) }
    elseif ($a -eq 'enter') { Press 13; Start-Sleep -Milliseconds 60; Release 13 }
    elseif ($a -eq 'tab') { Press 9; Start-Sleep -Milliseconds 60; Release 9 }
    elseif ($a -eq 'esc') { Press 27; Start-Sleep -Milliseconds 60; Release 27 }
    elseif ($a -eq 'down') { Press 40; Start-Sleep -Milliseconds 60; Release 40 }
    elseif ($a -eq 'space') { Press 32; Start-Sleep -Milliseconds 60; Release 32 }
    else { Say "unknown action $a" }
    Start-Sleep -Milliseconds 80
}
Say 'actions done'
} catch {
    Say ('FAILED: ' + $_.Exception.Message)
}
