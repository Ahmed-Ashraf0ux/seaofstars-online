# One command for the whole co-op acceptance verdict.
#
#   powershell -ExecutionPolicy Bypass -File tools\acceptance.ps1
#   powershell -ExecutionPolicy Bypass -File tools\acceptance.ps1 -SkipGateA -SkipGateALoss -SkipGateC -SkipGateD -SkipStory
#
# It does not launch the game itself. Each row calls an existing gate script and keeps that
# script's own artifact names and RESULT line as the source of truth:
#
#   Gate A       tools\gate.ps1 -Gate A                      (pre-S6 mock pair, clean)
#   Gate A loss  tools\gate.ps1 -Gate loss -Loss 10 -DelayMs 80
#   Gate C2      tools\gate-c.ps1 -Mover guest               (real Steam, friends-only)
#   Gate D       tools\two-client.ps1 -Clients 2 -BattleEntry with SOSO_DEBUG_FORCE_ENCOUNTER
#                then tools\qa-battle.py --require-probe --forced on the collected logs
#   Story        tools\two-client.ps1 -Clients 2 with SOSO_SCRIPT_FILE=<archivist-talk.json>
#                then tools\qa-story.py --require-snapshot on the collected logs
#
# Everything those runs produce is copied into local\qa\acceptance-<stamp>\ (one subfolder per
# gate) together with SUMMARY.md. The same table is printed here.
#
# Exit code: 1 if any gate that ran failed, 0 only when every gate that ran passed. A skipped
# gate is not a pass; the table says so and the overall line says how many gates were skipped.
#
# Prerequisites are checked before a gate is invoked. A missing prerequisite fails that gate with
# a "prerequisite missing:" line; it never becomes a silent skip. Acceptance does not start the
# lab VM, swap saves, build the plugin, or delete stale logs.
param(
    [switch]$SkipGateA,
    [switch]$SkipGateALoss,
    [switch]$SkipGateC,
    [switch]$SkipGateD,
    [switch]$SkipStory,

    [int]$LossPercent = 10,
    [int]$LossDelayMs = 80,

    [string]$HostDir = 'D:\sos-game',
    [string]$GuestDir = 'D:\sos-game2',
    # tools\gate.ps1 hardcodes D:\seaofstars-online for the pre-S6 harness and for local\qa.
    [string]$GateRepo = 'D:\seaofstars-online',

    [string]$Vm = 'SOS-CoOp-Peer',
    [string]$VmUser = 'coop',
    [string]$VmPassword = 'CoopLab!2026',
    [string]$VmGameDir = 'C:\SOSGame',
    [string]$SteamDir = 'C:\Program Files (x86)\Steam',
    [string]$VmSteamDir = 'C:\Program Files (x86)\Steam',
    # Opt-in: after Gate C2, run local\stop-vm.ps1 so the mock gates that follow can run. Off by
    # default because acceptance does not change machine state on its own.
    [switch]$StopVmAfterGateC,

    [string]$ForceEncounter = 'Encounter_KidsFight',
    [string]$StoryScenario = '',
    [int]$StorySyncSeconds = 90,

    # Level GUIDs of the two lab saves (checkpointData.level.levelDefinitionGuid). The mock gates
    # need the Mooncradle training save served as slot 0; the story gate needs the ArchivistRoom
    # save served as slot 0 (the manual swap in docs\headless-lab.md). Empty disables the check.
    [string]$MooncradleLevelGuid = '304315e8f18ddf149a746e9ecb9db201',
    [string]$ArchivistLevelGuid = 'bfe9060167f8f0b42ac1c56a554f16a5',

    [string]$Python = ''
)

$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'

$repo = Split-Path $PSScriptRoot -Parent
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$accRoot = Join-Path $repo 'local\qa'
$accDir = Join-Path $accRoot "acceptance-$stamp"
New-Item -ItemType Directory -Force -Path $accDir | Out-Null
$logPath = Join-Path $accDir 'acceptance.log'
$saveDir = Join-Path $env:USERPROFILE 'AppData\LocalLow\Sabotage Studio\Sea of Stars'
# Join-Path throws when the base names a drive that does not exist (so a bogus -HostDir would
# skip the prerequisite check and invoke the gate anyway). Path.Combine only builds the string.
function JP([string]$Base, [string]$Child) {
    if (-not $Base) { return $null }
    return [System.IO.Path]::Combine($Base, $Child)
}
$vmFlag = JP $GateRepo 'local\vm-running.flag'
$gateCLock = JP $GateRepo 'local\gate-c.lock'

function Add-Log([string]$Message) {
    $line = "$(Get-Date -Format HH:mm:ss) $Message"
    Write-Host $line
    try { Add-Content -Path $logPath -Value $line -Encoding UTF8 } catch { }
}

function Resolve-Python {
    if ($Python) { return $Python }
    $c = Get-Command python -ErrorAction SilentlyContinue
    if ($c) { return $c.Source }
    $c = Get-Command py -ErrorAction SilentlyContinue
    if ($c) { return $c.Source }
    return $null
}
$script:PythonExe = Resolve-Python

function Get-Slot0LevelGuid {
    $path = Join-Path $saveDir 'SOS_SaveSlot0.sos'
    if (-not (Test-Path $path)) { return $null }
    try {
        $text = [System.Text.Encoding]::UTF8.GetString([System.IO.File]::ReadAllBytes($path))
        $brace = $text.IndexOf('{')
        if ($brace -lt 0) { return $null }
        $obj = $text.Substring($brace) | ConvertFrom-Json
        return [string]$obj.checkpointData.level.levelDefinitionGuid
    } catch {
        return $null
    }
}

function Test-SaveLevel([string]$Want, [string]$Label) {
    $got = Get-Slot0LevelGuid
    if (-not $got) {
        return "slot-0 save is missing or unreadable at $saveDir\SOS_SaveSlot0.sos (SOSO_LOAD_SLOT=0 needs one)"
    }
    if ($Want -and $got -ne $Want) {
        return "slot-0 save level is $got, expected $Label ($Want); serve the right save as slot 0 (docs\headless-lab.md 'Loading a specific save slot')"
    }
    return $null
}

function Get-VmState {
    try {
        Import-Module Hyper-V -ErrorAction Stop
        $v = Get-VM -Name $Vm -ErrorAction Stop
        return [string]$v.State
    } catch {
        return 'unreadable'
    }
}

function Get-MockProblems {
    $p = @()
    if (-not $script:PythonExe) { $p += 'python not found on PATH (qa-*.py cannot run)' }
    if (-not (Test-Path (JP $HostDir 'SeaOfStars.exe'))) { $p += "host game folder missing: $HostDir\SeaOfStars.exe" }
    if (-not (Test-Path (JP $GuestDir 'SeaOfStars.exe'))) { $p += "guest game folder missing: $GuestDir\SeaOfStars.exe" }
    $dll = JP $HostDir 'BepInEx\plugins\SeaOfStarsOnline\SeaOfStarsOnline.dll'
    if (-not $dll) { $p += 'host game folder not set' }
    elseif (-not (Test-Path $dll)) { $p += "built plugin DLL missing: $dll (build/install first)" }
    if (Test-Path $vmFlag) { $p += "lab VM is flagged running: $vmFlag (mock gates freeze with it up; run $GateRepo\local\stop-vm.ps1)" }
    return $p
}

function Get-GateAProblems {
    $p = Get-MockProblems
    if ($HostDir -ne 'D:\sos-game' -or $GuestDir -ne 'D:\sos-game2') {
        $p += "the pre-S6 harness behind tools\gate.ps1 always launches D:\sos-game and D:\sos-game2; -HostDir/-GuestDir cannot redirect Gate A/loss"
    }
    if ($GateRepo -ne 'D:\seaofstars-online') {
        $p += "tools\gate.ps1 hardcodes D:\seaofstars-online for the pre-S6 harness and its local\qa artifacts; -GateRepo cannot redirect it"
    }
    $pre = JP $GateRepo 'local\pre-s6-original\two-client.ps1'
    if (-not (Test-Path $pre)) { $p += "pre-S6 harness missing: $pre (tools\gate.ps1 hardcodes D:\seaofstars-online)" }
    $preqa = JP $GateRepo 'local\pre-s6-original\qa-two-client.py'
    if (-not (Test-Path $preqa)) { $p += "pre-S6 checker missing: $preqa" }
    return $p
}

function Get-GateCProblems {
    $p = @()
    if (-not $script:PythonExe) { $p += 'python not found on PATH (qa-realsteam.py cannot run)' }
    $identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        $p += 'Gate C2 needs an elevated PowerShell (Hyper-V and PowerShell Direct)'
    }
    if (-not (Test-Path (JP $HostDir 'SeaOfStars.exe'))) { $p += "host game folder missing: $HostDir\SeaOfStars.exe" }
    $dll = JP $HostDir 'BepInEx\plugins\SeaOfStarsOnline\SeaOfStarsOnline.dll'
    if (-not $dll) { $p += 'host game folder not set' }
    elseif (-not (Test-Path $dll)) { $p += "built plugin DLL missing: $dll (gate-c pushes it into the guest)" }
    if (-not (Get-Process steam -ErrorAction SilentlyContinue)) { $p += 'Steam is not running on the host PC (the real-Steam gate needs it logged in)' }
    try {
        Import-Module Hyper-V -ErrorAction Stop
        $v = Get-VM -Name $Vm -ErrorAction Stop
        if ([string]$v.State -ne 'Running') {
            $p += "VM '$Vm' is $($v.State), not Running; the real-Steam gate needs it up (acceptance does not start it - start it or run tools\gate-c.ps1 directly)"
        }
    } catch {
        $p += "VM '$Vm' unreadable ($($_.Exception.Message)); Hyper-V module/elevation required"
    }
    if (Test-Path $gateCLock) {
        $age = (Get-Date) - (Get-Item $gateCLock).LastWriteTime
        if ($age.TotalMinutes -lt 15) {
            $p += "another gate-c run holds the lock: $gateCLock ($([int]$age.TotalMinutes)m old; wait or remove it if the run is gone)"
        }
    }
    return $p
}

function New-Row([string]$Gate, [string]$Note) {
    return [pscustomobject]@{
        Gate = $Gate
        Note = $Note
        Artifact = '-'
        Result = ''
        Ran = $false
        Passed = $false
        Problems = @()
    }
}

function Set-Skipped($Row, [string]$Switch) {
    $Row.Ran = $false
    $Row.Passed = $false
    $Row.Artifact = '-'
    $Row.Result = "SKIPPED ($Switch)"
    $Row.Note = "$($Row.Note); SKIPPED is not a pass"
}

function Set-PrereqFailed($Row, [string[]]$Problems) {
    $Row.Ran = $true
    $Row.Passed = $false
    $Row.Result = 'FAIL: prerequisite missing - ' + ($Problems -join '; ')
    $Row.Problems = $Problems
}

function Get-ResultLine([string]$Path) {
    if (-not $Path -or -not (Test-Path $Path)) { return $null }
    $hit = Select-String -Path $Path -Pattern '^RESULT:' -ErrorAction SilentlyContinue | Select-Object -Last 1
    if ($null -eq $hit) { return $null }
    return $hit.Line.Trim()
}

function Get-FreshFiles([string]$Directory, [string[]]$Prefixes, [datetime]$Since) {
    $out = @()
    if (-not (Test-Path $Directory)) { return $out }
    $cut = $Since.AddSeconds(-2)
    foreach ($f in @(Get-ChildItem -Path $Directory -File -ErrorAction SilentlyContinue)) {
        if ($f.LastWriteTime -lt $cut) { continue }
        foreach ($pre in $Prefixes) {
            if ($f.Name -like "$pre*") { $out += $f; break }
        }
    }
    return @($out | Sort-Object LastWriteTime)
}

function Copy-Into([System.IO.FileInfo[]]$Files, [string]$Dest, [string[]]$AlsoCopy = @()) {
    New-Item -ItemType Directory -Force -Path $Dest | Out-Null
    $names = @()
    $all = @($Files)
    foreach ($extra in $AlsoCopy) { if ($extra -and (Test-Path $extra)) { $all += (Get-Item $extra) } }
    foreach ($f in $all) {
        if ($null -eq $f) { continue }
        $target = Join-Path $Dest $f.Name
        Copy-Item $f.FullName $target -Force
        $names += $f.Name
    }
    return $names
}

function Test-FreshLog([string]$Path, [datetime]$Since) {
    if (-not (Test-Path $Path)) { return 'missing' }
    if ((Get-Item $Path).LastWriteTime -lt $Since.AddSeconds(-2)) { return 'stale' }
    return $null
}

function Get-FreshByName([object[]]$Files, [string]$Pattern) {
    $hit = @($Files | Where-Object { $_.Name -like $Pattern } | Sort-Object LastWriteTime -Descending | Select-Object -First 1)
    if ($hit.Count -eq 0) { return $null }
    return $hit[0]
}

function Get-LogProblem([object[]]$Files, [string]$Pattern, [string]$Label, [string]$Dest, [datetime]$Since) {
    $f = Get-FreshByName $Files $Pattern
    if ($null -eq $f) { return "$Label plugin log missing from this run (the game may not have started; the checker may have read an old log)" }
    $why = Test-FreshLog (Join-Path $Dest $f.Name) $Since
    if ($why) { return "$Label plugin log $why (the game may not have started; QA may have read an old log)" }
    return $null
}

function Invoke-Child {
    param(
        [string]$OutFile,
        [string[]]$Arguments,
        [hashtable]$SetVars = @{},
        [string[]]$ClearVars = @()
    )
    $saved = @{}
    foreach ($k in $ClearVars) {
        $saved[$k] = [Environment]::GetEnvironmentVariable($k)
        [Environment]::SetEnvironmentVariable($k, $null)
    }
    foreach ($k in $SetVars.Keys) {
        if (-not $saved.ContainsKey($k)) { $saved[$k] = [Environment]::GetEnvironmentVariable($k) }
        [Environment]::SetEnvironmentVariable($k, [string]$SetVars[$k])
    }
    try {
        $ps = (Get-Command powershell.exe -ErrorAction Stop).Source
        & $ps @Arguments *>&1 | Tee-Object -FilePath $OutFile | Out-Null
        return $LASTEXITCODE
    } finally {
        foreach ($k in $saved.Keys) { [Environment]::SetEnvironmentVariable($k, $saved[$k]) }
    }
}

function Invoke-PythonChild([string]$OutFile, [string[]]$Arguments) {
    & $script:PythonExe @Arguments *>&1 | Tee-Object -FilePath $OutFile | Out-Null
    return $LASTEXITCODE
}

function Complete-CheckerRow {
    param($Row, [string]$QaPath, [string]$PrimaryArtifact, [int]$ExitCode, [string[]]$ExtraProblems)
    $Row.Ran = $true
    $Row.Artifact = $PrimaryArtifact
    $problems = @()
    if ($ExtraProblems) { $problems += $ExtraProblems }
    $result = Get-ResultLine $QaPath
    if (-not $result) {
        $problems += 'no RESULT line (the run ended before its checker ran)'
    } elseif ($result -notmatch '^RESULT:\s*PASS') {
        $problems += $result
    }
    if ($ExitCode -ne 0) { $problems += "child script exit code $ExitCode" }
    if ($result) { $Row.Result = $result }
    if ($problems.Count -eq 0) {
        $Row.Passed = $true
    } else {
        $Row.Passed = $false
        if (-not $result) { $Row.Result = 'FAIL: ' + ($problems -join '; ') }
        else { $Row.Result = $result + '  [gate failed: ' + ($problems -join '; ') + ']' }
        $Row.Problems = $problems
    }
}

$unset = @('SOSO_SCRIPT_FILE', 'SOSO_DEBUG_FORCE_ENCOUNTER', 'SOSO_DEBUG_ENCOUNTER',
           'SOSO_BATTLE_ROUTE', 'SOSO_DUMP_TRIGGERS')
$gateAScript = Join-Path $PSScriptRoot 'gate.ps1'
$gateCScript = Join-Path $PSScriptRoot 'gate-c.ps1'
$twoClient = Join-Path $PSScriptRoot 'two-client.ps1'
$qaBattle = Join-Path $PSScriptRoot 'qa-battle.py'
$qaStory = Join-Path $PSScriptRoot 'qa-story.py'
if (-not $StoryScenario) { $StoryScenario = Join-Path $PSScriptRoot 'bot-scenarios\archivist-talk.json' }

$hostLog = JP $HostDir 'BepInEx\config\seaofstars-online\plugin.log'
$guestLog = JP $GuestDir 'BepInEx\config\seaofstars-online\plugin.log'
$gateAQaDir = JP $GateRepo 'local\qa'
$gateCEvidenceDir = Join-Path $repo 'local\qa'
$slot0 = Get-Slot0LevelGuid
$vmStateAtStart = Get-VmState

Add-Log "acceptance $stamp repo=$repo host=$HostDir guest=$GuestDir"
Add-Log "python=$($script:PythonExe) vm=$Vm state=$vmStateAtStart slot0.level=$slot0"

$rows = New-Object System.Collections.Generic.List[object]

# ---------------------------------------------------------------------------------------------
# Gate A: pre-S6 mock pair, clean.
# ---------------------------------------------------------------------------------------------
$rowA = New-Row 'Gate A - 2-player mock, clean' 'mock pair'
if ($SkipGateA) {
    Set-Skipped $rowA '-SkipGateA'
} else {
    $problems = @(Get-GateAProblems)
    $saveProblem = Test-SaveLevel $MooncradleLevelGuid 'the Mooncradle training save'
    if ($saveProblem) { $problems += $saveProblem }
    if ($problems.Count -gt 0) {
        Set-PrereqFailed $rowA $problems
    } else {
        $gateDir = Join-Path $accDir 'gate-a'
        New-Item -ItemType Directory -Force -Path $gateDir | Out-Null
        $since = Get-Date
        $runOut = Join-Path $gateDir 'gate-a.run.out'
        Add-Log 'Gate A: running tools\gate.ps1 -Gate A'
        $code = Invoke-Child -OutFile $runOut -ClearVars $unset -Arguments @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $gateAScript,
            '-Gate', 'A', '-HostDir', $HostDir, '-ClientDir', $GuestDir,
            '-HostLog', $hostLog, '-ClientLog', $guestLog)
        $fresh = @(Get-FreshFiles -Directory $gateAQaDir -Prefixes @('A-') -Since $since)
        $shots = @()
        $shotA = JP $GateRepo 'local\two-client-host.png'
        $shotB = JP $GateRepo 'local\two-client-client.png'
        if ((Test-Path $shotA) -and (Get-Item $shotA).LastWriteTime -ge $since.AddSeconds(-2)) { $shots += $shotA }
        if ((Test-Path $shotB) -and (Get-Item $shotB).LastWriteTime -ge $since.AddSeconds(-2)) { $shots += $shotB }
        $names = @(Copy-Into -Files $fresh -Dest $gateDir -AlsoCopy $shots)
        if ($names.Count -eq 0) {
            $rowA.Ran = $true
            $rowA.Passed = $false
            $rowA.Result = "FAIL: no fresh A-* artifact under $gateAQaDir (gate exit $code); stale files were ignored"
            $rowA.Problems = @('no fresh artifact')
        } else {
            $qa = @($fresh | Where-Object { $_.Name -like '*.qa.out' } | Sort-Object LastWriteTime -Descending | Select-Object -First 1)
            $qaName = if ($qa.Count -gt 0) { "gate-a\$($qa[0].Name)" } else { "gate-a\$($names[0])" }
            $qaPath = if ($qa.Count -gt 0) { Join-Path $gateDir $qa[0].Name } else { $null }
            $logProblems = @()
            $hProblem = Get-LogProblem $fresh '*.host.log' 'host' $gateDir $since
            $gProblem = Get-LogProblem $fresh '*.guest.log' 'guest' $gateDir $since
            if ($hProblem) { $logProblems += $hProblem }
            if ($gProblem) { $logProblems += $gProblem }
            Complete-CheckerRow -Row $rowA -QaPath $qaPath -PrimaryArtifact $qaName -ExitCode $code -ExtraProblems $logProblems
        }
    }
}
$rows.Add($rowA)

# ---------------------------------------------------------------------------------------------
# Gate A loss: the same pair with 10% loss and 80 ms delay.
# ---------------------------------------------------------------------------------------------
$rowLoss = New-Row "Gate A loss - $LossPercent% loss, $($LossDelayMs) ms delay" "loss $LossPercent%/$($LossDelayMs) ms"
if ($SkipGateALoss) {
    Set-Skipped $rowLoss '-SkipGateALoss'
} else {
    $problems = @(Get-GateAProblems)
    $saveProblem = Test-SaveLevel $MooncradleLevelGuid 'the Mooncradle training save'
    if ($saveProblem) { $problems += $saveProblem }
    if ($problems.Count -gt 0) {
        Set-PrereqFailed $rowLoss $problems
    } else {
        $gateDir = Join-Path $accDir 'gate-a-loss'
        New-Item -ItemType Directory -Force -Path $gateDir | Out-Null
        $since = Get-Date
        $runOut = Join-Path $gateDir 'gate-a-loss.run.out'
        Add-Log "Gate A loss: running tools\gate.ps1 -Gate loss -Loss $LossPercent -DelayMs $LossDelayMs"
        $code = Invoke-Child -OutFile $runOut -ClearVars $unset -Arguments @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $gateAScript,
            '-Gate', 'loss', '-Loss', "$LossPercent", '-DelayMs', "$LossDelayMs",
            '-HostDir', $HostDir, '-ClientDir', $GuestDir,
            '-HostLog', $hostLog, '-ClientLog', $guestLog)
        $fresh = @(Get-FreshFiles -Directory $gateAQaDir -Prefixes @('loss-') -Since $since)
        $shots = @()
        $shotA = JP $GateRepo 'local\two-client-host.png'
        $shotB = JP $GateRepo 'local\two-client-client.png'
        if ((Test-Path $shotA) -and (Get-Item $shotA).LastWriteTime -ge $since.AddSeconds(-2)) { $shots += $shotA }
        if ((Test-Path $shotB) -and (Get-Item $shotB).LastWriteTime -ge $since.AddSeconds(-2)) { $shots += $shotB }
        $names = @(Copy-Into -Files $fresh -Dest $gateDir -AlsoCopy $shots)
        if ($names.Count -eq 0) {
            $rowLoss.Ran = $true
            $rowLoss.Passed = $false
            $rowLoss.Result = "FAIL: no fresh loss-* artifact under $gateAQaDir (gate exit $code); stale files were ignored"
            $rowLoss.Problems = @('no fresh artifact')
        } else {
            $qa = @($fresh | Where-Object { $_.Name -like '*.qa.out' } | Sort-Object LastWriteTime -Descending | Select-Object -First 1)
            $qaName = if ($qa.Count -gt 0) { "gate-a-loss\$($qa[0].Name)" } else { "gate-a-loss\$($names[0])" }
            $qaPath = if ($qa.Count -gt 0) { Join-Path $gateDir $qa[0].Name } else { $null }
            $logProblems = @()
            $hProblem = Get-LogProblem $fresh '*.host.log' 'host' $gateDir $since
            $gProblem = Get-LogProblem $fresh '*.guest.log' 'guest' $gateDir $since
            if ($hProblem) { $logProblems += $hProblem }
            if ($gProblem) { $logProblems += $gProblem }
            Complete-CheckerRow -Row $rowLoss -QaPath $qaPath -PrimaryArtifact $qaName -ExitCode $code -ExtraProblems $logProblems
        }
    }
}
$rows.Add($rowLoss)

# ---------------------------------------------------------------------------------------------
# Gate C2: real Steam, friends-only (no -PublicLobby), guest walks.
# ---------------------------------------------------------------------------------------------
$rowC = New-Row 'Gate C2 - real Steam, guest walks' 'real Steam friends-only'
if ($SkipGateC) {
    Set-Skipped $rowC '-SkipGateC'
} else {
    $problems = @(Get-GateCProblems)
    if ($problems.Count -gt 0) {
        Set-PrereqFailed $rowC $problems
    } else {
        $gateDir = Join-Path $accDir 'gate-c2'
        New-Item -ItemType Directory -Force -Path $gateDir | Out-Null
        $since = Get-Date
        $runOut = Join-Path $gateDir 'gate-c2.run.out'
        Add-Log 'Gate C2: running tools\gate-c.ps1 -Mover guest (friends-only)'
        $code = Invoke-Child -OutFile $runOut -ClearVars $unset -Arguments @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $gateCScript,
            '-Mover', 'guest', '-Repo', $repo, '-Vm', $Vm, '-VmUser', $VmUser,
            '-VmPassword', $VmPassword, '-VmGameDir', $VmGameDir, '-HostDir', $HostDir,
            '-SteamDir', $SteamDir, '-VmSteamDir', $VmSteamDir)
        $fresh = @(Get-FreshFiles -Directory $gateCEvidenceDir -Prefixes @('C2-guest-') -Since $since)
        $names = @(Copy-Into -Files $fresh -Dest $gateDir)
        if ($names.Count -eq 0) {
            $rowC.Ran = $true
            $rowC.Passed = $false
            $rowC.Result = "FAIL: no fresh C2-guest-* artifact under $gateCEvidenceDir (gate exit $code); stale files were ignored"
            $rowC.Problems = @('no fresh artifact')
        } else {
            $qa = @($fresh | Where-Object { $_.Name -like '*.qa.out' } | Sort-Object LastWriteTime -Descending | Select-Object -First 1)
            $qaName = if ($qa.Count -gt 0) { "gate-c2\$($qa[0].Name)" } else { "gate-c2\$($names[0])" }
            $qaPath = if ($qa.Count -gt 0) { Join-Path $gateDir $qa[0].Name } else { $null }
            # The guest log is pulled from the VM and re-written on the host, so its mtime cannot
            # prove the guest was live. gate-c's run.log does say so; treat its own "never reached
            # gameplay" / "log missing" lines as a failed gate rather than letting the checker
            # assert on a stale guest log.
            $cProblems = @()
            $runLog = @($fresh | Where-Object { $_.Name -like '*.run.log' } | Sort-Object LastWriteTime -Descending | Select-Object -First 1)
            if ($runLog.Count -gt 0) {
                $rl = Join-Path $gateDir $runLog[0].Name
                if (Select-String -Path $rl -Pattern 'guest never reached gameplay' -Quiet) {
                    $cProblems += "gate-c logged 'guest never reached gameplay'; the guest side is not live"
                }
                if (Select-String -Path $rl -Pattern 'guest log missing' -Quiet) {
                    $cProblems += "gate-c logged 'guest log missing'; no guest evidence"
                }
            }
            Complete-CheckerRow -Row $rowC -QaPath $qaPath -PrimaryArtifact $qaName -ExitCode $code -ExtraProblems $cProblems
            # gate-c.ps1 exits 0 even when its own QA says RESULT: FAIL; Complete-CheckerRow
            # already keys on the RESULT line, so the exit code cannot hide that.
        }

        if ($StopVmAfterGateC -and (Test-Path $vmFlag)) {
            $stopScript = JP $GateRepo 'local\stop-vm.ps1'
            if (Test-Path $stopScript) {
                Add-Log "Gate C2: -StopVmAfterGateC, running $stopScript"
                $stopOut = Join-Path $gateDir 'stop-vm.out'
                $stopCode = Invoke-Child -OutFile $stopOut -ClearVars $unset -Arguments @(
                    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $stopScript)
                Add-Log "Gate C2: stop-vm exit=$stopCode"
                $deadline = (Get-Date).AddMinutes(2)
                while ((Get-Date) -lt $deadline -and (Test-Path $vmFlag)) { Start-Sleep -Seconds 2 }
                if (Test-Path $vmFlag) {
                    Add-Log "Gate C2: VM flag still present after stop-vm: $vmFlag (Gate D/story will fail their prerequisite check)"
                } else {
                    Add-Log 'Gate C2: VM flag cleared; mock gates may run'
                }
            } else {
                Add-Log "Gate C2: -StopVmAfterGateC given but $stopScript does not exist"
            }
        }
    }
}
$rows.Add($rowC)

# ---------------------------------------------------------------------------------------------
# Gate D: forced encounter. The host forces the named encounter through the game's own
# InitiateEncounter path (SOSO_DEBUG_FORCE_ENCOUNTER), the guest inherits the variable but
# EncounterSync refuses it without a route/scenario, so only the host forces. qa-battle.py
# --forced stamps the caveat into RESULT.
# ---------------------------------------------------------------------------------------------
$rowD = New-Row 'Gate D - forced encounter' 'forced entry, forced participants'
if ($SkipGateD) {
    Set-Skipped $rowD '-SkipGateD'
} else {
    $problems = @(Get-MockProblems)
    $saveProblem = Test-SaveLevel $MooncradleLevelGuid 'the Mooncradle training save'
    if ($saveProblem) { $problems += $saveProblem }
    if (-not (Test-Path $twoClient)) { $problems += "tools\two-client.ps1 missing: $twoClient" }
    if (-not (Test-Path $qaBattle)) { $problems += "tools\qa-battle.py missing: $qaBattle" }
    if ($problems.Count -gt 0) {
        Set-PrereqFailed $rowD $problems
    } else {
        $gateDir = Join-Path $accDir 'gate-d'
        $evidence = Join-Path $gateDir 'harness'
        New-Item -ItemType Directory -Force -Path $evidence | Out-Null
        $since = Get-Date
        $runOut = Join-Path $gateDir 'gate-d.run.out'
        Add-Log "Gate D: running tools\two-client.ps1 -Clients 2 -BattleEntry with SOSO_DEBUG_FORCE_ENCOUNTER=$ForceEncounter"
        $code = Invoke-Child -OutFile $runOut -ClearVars @('SOSO_SCRIPT_FILE') -SetVars @{ SOSO_DEBUG_FORCE_ENCOUNTER = $ForceEncounter } -Arguments @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $twoClient,
            '-Clients', '2', '-BattleEntry', '-GameA', $HostDir, '-GameB', $GuestDir,
            '-Evidence', $evidence)
        $hostCopy = Join-Path $gateDir 'host.plugin.log'
        $guestCopy = Join-Path $gateDir 'guest.plugin.log'
        Copy-Item $hostLog $hostCopy -Force -ErrorAction SilentlyContinue
        Copy-Item $guestLog $guestCopy -Force -ErrorAction SilentlyContinue
        $logProblems = @()
        $hFresh = Test-FreshLog $hostCopy $since
        $gFresh = Test-FreshLog $guestCopy $since
        if ($hFresh) { $logProblems += "host plugin log $hFresh (the game may not have started; no checker was run)" }
        if ($gFresh) { $logProblems += "guest plugin log $gFresh (the game may not have started; no checker was run)" }
        if ($logProblems.Count -eq 0) {
            $forcedSeen = Select-String -Path $hostCopy -Pattern 'debug: encounter forced name=' -Quiet
            if (-not $forcedSeen) {
                $logProblems += "the forced path did not run (no 'debug: encounter forced' line); this run is not a forced-entry gate"
            }
            $qaOut = Join-Path $gateDir 'gate-d.qa.out'
            Add-Log 'Gate D: running tools\qa-battle.py --require-probe --forced'
            $qaCode = Invoke-PythonChild $qaOut @('-I', $qaBattle, '--host', $hostCopy, '--guest', $guestCopy, '--require-probe', '--forced')
            Complete-CheckerRow -Row $rowD -QaPath $qaOut -PrimaryArtifact 'gate-d\gate-d.qa.out' -ExitCode $qaCode -ExtraProblems $logProblems
        } else {
            $rowD.Ran = $true
            $rowD.Passed = $false
            $rowD.Result = 'FAIL: ' + ($logProblems -join '; ')
            $rowD.Problems = $logProblems
            $rowD.Artifact = 'gate-d\gate-d.run.out'
        }
    }
}
$rows.Add($rowD)

# ---------------------------------------------------------------------------------------------
# Story: mock pair with the host driving an archivist dialog, then qa-story.py --require-snapshot.
# ---------------------------------------------------------------------------------------------
$rowStory = New-Row 'Story checker - snapshot + dialogue' 'snapshot + dialogue'
if ($SkipStory) {
    Set-Skipped $rowStory '-SkipStory'
} else {
    $problems = @(Get-MockProblems)
    $saveProblem = Test-SaveLevel $ArchivistLevelGuid 'the ArchivistRoom story save'
    if ($saveProblem) { $problems += $saveProblem }
    if (-not (Test-Path $twoClient)) { $problems += "tools\two-client.ps1 missing: $twoClient" }
    if (-not (Test-Path $qaStory)) { $problems += "tools\qa-story.py missing: $qaStory" }
    if (-not (Test-Path $StoryScenario)) { $problems += "story scenario missing: $StoryScenario" }
    if ($problems.Count -gt 0) {
        Set-PrereqFailed $rowStory $problems
    } else {
        $gateDir = Join-Path $accDir 'story'
        $evidence = Join-Path $gateDir 'harness'
        New-Item -ItemType Directory -Force -Path $evidence | Out-Null
        $since = Get-Date
        $runOut = Join-Path $gateDir 'story.run.out'
        Add-Log "Story: running tools\two-client.ps1 -Clients 2 with SOSO_SCRIPT_FILE=$StoryScenario"
        $code = Invoke-Child -OutFile $runOut -ClearVars @('SOSO_DEBUG_FORCE_ENCOUNTER') -SetVars @{ SOSO_SCRIPT_FILE = $StoryScenario } -Arguments @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $twoClient,
            '-Clients', '2', '-SyncSeconds', "$StorySyncSeconds",
            '-GameA', $HostDir, '-GameB', $GuestDir, '-Evidence', $evidence)
        $hostCopy = Join-Path $gateDir 'host.plugin.log'
        $guestCopy = Join-Path $gateDir 'guest.plugin.log'
        Copy-Item $hostLog $hostCopy -Force -ErrorAction SilentlyContinue
        Copy-Item $guestLog $guestCopy -Force -ErrorAction SilentlyContinue
        $logProblems = @()
        $hFresh = Test-FreshLog $hostCopy $since
        $gFresh = Test-FreshLog $guestCopy $since
        if ($hFresh) { $logProblems += "host plugin log $hFresh (the game may not have started; no checker was run)" }
        if ($gFresh) { $logProblems += "guest plugin log $gFresh (the game may not have started; no checker was run)" }
        if ($logProblems.Count -eq 0) {
            $qaOut = Join-Path $gateDir 'gate-story.qa.out'
            Add-Log 'Story: running tools\qa-story.py --require-snapshot'
            $qaCode = Invoke-PythonChild $qaOut @('-I', $qaStory, '--host', $hostCopy, '--guest', $guestCopy, '--require-snapshot')
            Complete-CheckerRow -Row $rowStory -QaPath $qaOut -PrimaryArtifact 'story\gate-story.qa.out' -ExitCode $qaCode -ExtraProblems $logProblems
        } else {
            $rowStory.Ran = $true
            $rowStory.Passed = $false
            $rowStory.Result = 'FAIL: ' + ($logProblems -join '; ')
            $rowStory.Problems = $logProblems
            $rowStory.Artifact = 'story\story.run.out'
        }
    }
}
$rows.Add($rowStory)

# ---------------------------------------------------------------------------------------------
# Summary. The table is the contract; SUMMARY.md is the same text.
# ---------------------------------------------------------------------------------------------
$ran = @($rows | Where-Object { $_.Ran })
$failed = @($ran | Where-Object { -not $_.Passed })
$skipped = @($rows | Where-Object { -not $_.Ran })

if ($ran.Count -eq 0) {
    $overall = 'NOT RUN - all gates skipped; this proves the wiring only, not co-op readiness'
} elseif ($failed.Count -eq 0) {
    $overall = "PASS - $($ran.Count)/$($ran.Count) gates that ran passed"
} else {
    $overall = "FAIL - $($failed.Count)/$($ran.Count) gates that ran failed: " + (($failed | ForEach-Object { $_.Gate }) -join ', ')
}

$argParts = @()
foreach ($k in $PSBoundParameters.Keys) {
    $v = $PSBoundParameters[$k]
    if ($v -is [switch]) {
        if ($v.IsPresent) { $argParts += "-$k" }
    } else {
        $argParts += "-$k"
        $argParts += '"' + [string]$v + '"'
    }
}
$cmd = 'powershell -ExecutionPolicy Bypass -File ' + $PSCommandPath
if ($argParts.Count -gt 0) { $cmd += ' ' + ($argParts -join ' ') }

$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("# Co-op acceptance - $stamp")
$lines.Add('')
$lines.Add("Command: ``$($cmd.Trim())``")
$lines.Add("Repo: ``$repo``")
$lines.Add("Host: ``$HostDir``  Guest: ``$GuestDir``")
$lines.Add("Python: ``$($script:PythonExe)``  VM: ``$Vm`` state at start: ``$vmStateAtStart``  slot-0 level: ``$slot0``")
$lines.Add('')
$lines.Add('| Gate | Artifact | RESULT | Honesty note |')
$lines.Add('|---|---|---|---|')
foreach ($r in $rows) {
    $result = $r.Result -replace '\|', '\|'
    $lines.Add("| $($r.Gate) | $($r.Artifact) | ``$result`` | $($r.Note) |")
}
$lines.Add('')
$lines.Add("**Overall: $overall**")
$lines.Add('')
$lines.Add('How to read this table:')
$lines.Add('- Each RESULT cell is the checker''s own `RESULT:` line (or `FAIL:` with the exact reason when the gate never reached its checker).')
$lines.Add('- `SKIPPED` is not a pass. `acceptance.log` and `<gate>\*.run.out` record what actually happened.')
$lines.Add('- An artifact is only accepted when it was written by this run; older files with the same name are ignored.')
$lines.Add('- A missing prerequisite fails its gate (`FAIL: prerequisite missing - ...`); it never turns into a skip.')
$lines.Add('')
if ($failed.Count -gt 0) {
    $lines.Add('## Failures')
    foreach ($r in $failed) {
        $why = if ($r.Problems.Count -gt 0) { $r.Problems -join '; ' } else { $r.Result }
        $lines.Add("- **$($r.Gate)**: $why")
    }
    $lines.Add('')
}
if ($skipped.Count -gt 0) {
    $lines.Add('## Skipped (not passes)')
    foreach ($r in $skipped) {
        $lines.Add("- **$($r.Gate)**: $($r.Result) - $($r.Note)")
    }
    $lines.Add('')
}
$lines.Add('## Gate environment notes')
$lines.Add('- Gate A and Gate A loss call `tools\gate.ps1`, which hardcodes `D:\seaofstars-online` for the verbatim pre-S6 harness and for its `local\qa` artifacts; acceptance copies the fresh files out of there.')
$lines.Add('- Gate C2 needs the lab VM running and Steam logged in; Gates A/loss/D/story need the VM off. One invocation cannot satisfy both unless you skip one set (`-SkipGateA -SkipGateALoss` for the real pass, `-SkipGateC` for the mock pass) or pass `-StopVmAfterGateC` after a real pass.')
$lines.Add('- Gate D and the story gate use the same LocalLow save as slot 0 but different saves: Gate D needs the Mooncradle training save, the story gate needs the ArchivistRoom save. Acceptance never swaps saves; serve the right one first (docs\headless-lab.md).')
$lines.Add('- The story run inherits `SOSO_SCRIPT_FILE` in both copies (the documented parent-shell pattern); StorySync''s peer role is expected to suppress the guest''s local story effects.')
$lines.Add('')
$lines.Add('## Artifacts')
foreach ($r in $rows) {
    if ($r.Artifact -eq '-') { continue }
    $lines.Add("- $($r.Gate): ``$($r.Artifact)``")
}
$lines.Add("- Full transcript: ``acceptance.log``; per-run stdout: ``<gate>\*.run.out``")
$lines.Add('')

$summaryPath = Join-Path $accDir 'SUMMARY.md'
Set-Content -Path $summaryPath -Value ($lines -join [Environment]::NewLine) -Encoding UTF8

Add-Log "overall: $overall"
Write-Host ''
Write-Host ($lines -join [Environment]::NewLine)
Write-Host ''
Add-Log "summary: $summaryPath"

if ($failed.Count -gt 0) { exit 1 }
exit 0


