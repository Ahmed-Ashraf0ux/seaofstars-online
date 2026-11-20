# Single-runner enforcement for the game machine.
#   . "$PSScriptRoot\game-lease.ps1"
#   $lease = Enter-GameLease -Holder 'gate.ps1 -Gate A' -Build (git rev-parse --short HEAD)
#   if (-not $lease) { exit 2 }        # never waits, never queues
#   ... launch copies ...
#   Exit-GameLease $lease              # stale leases (dead pid) are reclaimed on the next acquire
#
# JSON at local\game.lease: { holder, pid, started, build }. Holder = the gate/script and its
# arguments; build = the commit the DLL was built from, so an artifact traces to one holder.

$script:GameLeasePath = Join-Path (Split-Path $PSScriptRoot -Parent) 'local\game.lease'

function Enter-GameLease {
    param(
        [Parameter(Mandatory)][string]$Holder,
        [string]$Build = '',
        [string]$Path = $script:GameLeasePath
    )

    $full = [IO.Path]::GetFullPath($Path)
    $dir = Split-Path $full -Parent
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }

    if (Test-Path $full) {
        $old = $null
        try { $old = Get-Content $full -Raw -ErrorAction Stop | ConvertFrom-Json } catch { }
        $alive = $false
        if ($old -and $old.pid) {
            $proc = Get-Process -Id ([int]$old.pid) -ErrorAction SilentlyContinue
            $alive = $null -ne $proc
        }
        if ($alive) {
            Write-Host ("lease: held by {0} since {1} (pid {2}, build {3})" -f $old.holder, $old.started, $old.pid, $old.build)
            return $null
        }
        Write-Host ("lease: reclaimed stale lease held by {0} (pid {1} not running)" -f $old.holder, $old.pid)
        Remove-Item $full -Force -ErrorAction SilentlyContinue
    }

    $info = [ordered]@{
        holder  = $Holder
        pid     = $PID
        started = (Get-Date -Format o)
        build   = $Build
    }
    ($info | ConvertTo-Json -Compress) | Set-Content -Path $full -Encoding utf8
    Write-Host ("lease: acquired by {0} (pid {1}, build {2})" -f $Holder, $PID, $Build)
    return [pscustomobject]$info
}

function Exit-GameLease {
    param($Lease, [string]$Path = $script:GameLeasePath)

    if (-not $Lease) { return }
    $full = [IO.Path]::GetFullPath($Path)
    if (-not (Test-Path $full)) { return }
    try { $cur = Get-Content $full -Raw -ErrorAction Stop | ConvertFrom-Json } catch { return }
    if ([int]$cur.pid -eq [int]$Lease.pid) {
        Remove-Item $full -Force -ErrorAction SilentlyContinue
        Write-Host ("lease: released by {0}" -f $Lease.holder)
    }
}
