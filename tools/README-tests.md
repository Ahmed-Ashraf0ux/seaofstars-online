# Test harness: pair, trio, bot scenarios

All runs are **minimized and headless of input**: games start with `-WindowStyle Minimized`,
`SOSO_TEST_WINDOW=1`, `SOSO_LOAD_SLOT=0`; the save is entered by the plugin itself and movement comes
from the Rewired-level bot (`SOSO_SCRIPT_MOVE`). No script here calls `SetForegroundWindow`,
`BringWindowToTop` or `keybd_event`, and screenshots use `PrintWindow` on a minimized window.

## Files

| Path | Purpose |
|---|---|
| `tools/two-client.ps1` | starts 2 or 3 mock-transport copies (host + guests), waits, optional bot, optional QA, restores saves |
| `tools/bot-scenarios/*.json` | per-player step list + expectations for the trio runs |
| `tools/qa-three-client.py` | 2–3 client log assertions (`RESULT: PASS (n/m)`) |
| `tools/qa-two-client.py` | original pair assertions, kept for the apples-to-apples gate |
| `tools/qa-actor-kill.py` | multi-actor streaming + one death from the plugin logs (scene/position and the attack gap: `docs/actor-kill.md`) |
| `tools/qa-battle.py` | Gate D: one real battle — host start, peer apply, participants, turn order, one damage application |

## Pair gate (regression comparison)

This is the gate used to compare the harness change against the pre-S6 script: pair, mock
transport, guest-only walk exactly like the old script, then the original pair assertions.

```powershell
powershell -ExecutionPolicy Bypass -File tools/two-client.ps1 -Clients 2 -ScriptMove -Qa
```

Equivalent manual form:

```powershell
powershell -ExecutionPolicy Bypass -File tools/two-client.ps1 -Clients 2 -ScriptMove
python tools/qa-two-client.py --host <host plugin.log> --client <guest plugin.log>
```

`-Clients 2` keeps `SOSO_SCRIPT_MOVE=0` on the host and `1` on the guest, so only the guest walks —
the same observable the old script produced. Logs default to
`<game dir>\BepInEx\config\seaofstars-online\plugin.log`. `-Qa` exits with the QA exit code.

Three copies must exist on disk: `D:\sos-game`, `D:\sos-game2`, `D:\sos-game3` (override with
`-GameA/-GameB/-GameC`). The script copies the plugin from A to the other installs.

## Trio on the mock transport

```powershell
powershell -ExecutionPolicy Bypass -File tools/two-client.ps1 -Clients 3 -ScriptMove -Qa
# explicit scenario / lossy run:
powershell -ExecutionPolicy Bypass -File tools/two-client.ps1 -Clients 3 -ScriptMove -Qa `
    -Scenario tools\bot-scenarios\trio-interact.json -Loss 10 -DelayMs 80
```

Without `-Qa` the script only collects logs; then:

```powershell
python tools/qa-three-client.py --scenario tools/bot-scenarios/trio-walk.json `
    --log host=<host plugin.log> --log guest1=<guest2 plugin.log> --log guest2=<guest3 plugin.log>
```

Log order is player-index order (host = 0, then guests). `--log NAME=PATH` is optional; positional
paths work too. Exit code is non-zero on any failed check.

### Scenarios

`trio-walk.json` — everyone walks left, then waits. `trio-interact.json` — host interacts, one guest
high-fives the host, the other interacts. `trio-battle.json` — everyone approaches an encounter and
waits for the battle. The schema (also documented at the top of `qa-three-client.py`) is:

```json
{
  "name": "trio-walk", "clients": 3, "transport": "mock", "strictCharacters": true,
  "players": [{ "index": 0, "character": "ZALE", "steps": [
    { "action": "walk", "direction": "left", "seconds": 4,
      "expect": { "ownMoved": true, "peersSee": true } },
    { "action": "interact", "target": "interactable", "expect": { "actionLogged": true } },
    { "action": "highfive", "target": 0, "expect": { "actionLogged": true } },
    { "action": "wait", "seconds": 8, "expect": { "connected": true, "sameScene": true } }
  ] }]
}
```

* `walk` is driven by `SOSO_SCRIPT_MOVE` (the bot walks left). `direction` selects the axis/sign the
  runner checks against the position delta.
* `interact` / `highfive` are enforced only when a build logs `bot: action <name>`; until then the
  runner prints `SKIP` for them instead of inventing a pass. Everything else in the scenario is
  checked from the `sync:` status lines.
* `strictCharacters` asserts log *i* owns `players[i].character`. Turn it off for exploratory runs
  where any distinct assignment is acceptable (distinctness is always asserted).
* Unknown actions or expectation keys fail the schema check, so a typo cannot pass silently.

## Real Steam (host + VM guests)

1. Build/deploy the plugin, then start the host minimized; it prints the lobby id:

   ```powershell
   powershell -ExecutionPolicy Bypass -File tools/steam-host.ps1
   # LOBBY_ID=1097752...
   ```

2. Start each guest in its VM (interactive-token scheduled task, window starts minimized and is never
   raised):

   ```powershell
   powershell -ExecutionPolicy Bypass -File tools/vm/launch-game-guest.ps1 -Lobby <id> -PlayerIndex 1 -ScriptMove
   powershell -ExecutionPolicy Bypass -File tools/vm/launch-game-guest.ps1 -Lobby <id> -PlayerIndex 2 -ScriptMove -Name <second-vm>
   ```

   A guest on a second PC runs the game with `SOSO_TEST_WINDOW=1`, `SOSO_LOAD_SLOT=0`,
   `SOSO_NO_OVERLAY=1`, `SOSO_JOIN=<id>`, `SOSO_PLAYER_INDEX=2`, `SOSO_SCRIPT_MOVE=1`, started
   `-WindowStyle Minimized`.

3. Run the scenario, pull the three logs, and assert:

   ```powershell
   powershell -ExecutionPolicy Bypass -File tools/vm/pull-guest-log.ps1 -Name <vm1> -Dest local\trio\guest1.log
   powershell -ExecutionPolicy Bypass -File tools/vm/pull-guest-log.ps1 -Name <vm2> -Dest local\trio\guest2.log
   python tools/qa-three-client.py --scenario tools/bot-scenarios/trio-walk.json `
       --log host=D:\sos-game\BepInEx\config\seaofstars-online\plugin.log `
       --log guest1=local\trio\guest1.log --log guest2=local\trio\guest2.log
   ```

The same assertion set runs on mock and Steam: only the `transport:` line differs.

## What each trio assertion means

| Assertion | Observable |
|---|---|
| reached gameplay | a `sync:` line exists and `state=` is a real player state (not `none`/`?`) |
| is connected / sees N peers / no down peer | `connected=True`, `players=N-1`, `peers=[idx:char:up]` all `up` |
| transport membership | `members=` equals the number of clients and `lobby=` is not `-` |
| binds every remote character | per-peer `slots=[idx:char]` covers every other player (falls back to `remoteSlot` + `joins>=N-1` on builds that log one slot) |
| sees guestN as CHAR | peer list contains that player's index, the right character id and `up`; every ordered pair is checked |
| renders a peer body | `peerPos=[idx:(x,y,z)]` (or the single `remotePos`) matches the owner's own `pos` within `--tolerance` |
| shares one lobby / same scene | all `lobby=` values equal; all `scene=` values equal |
| distinct characters | the three local `char=` ids are distinct (and match the scenario map when `strictCharacters`) |
| body moved during the walk | position delta across that client's own `bot: walking left`…`bot: stopped` window has the scenario direction and length |
| copy moved with peer | the tracked remote body's delta across the walk window matches the owner's delta |
| exchanged input frames | `inputIn>0` and `inputOut>0` on each client (traffic is broadcast, so a per-pair breakdown is not logged yet) |
| step checks | walk `peersSee`, wait `connected`/`sameScene`, and `bot: action` markers for interact/high-five when the build logs them |

`RESULT: PASS (n/m)` counts only executed checks; `SKIPPED` lines list observables the current build
does not emit yet and are excluded from `m`. Exit code 0 means every executed check passed.

## Battle entry gate (D)

`-BattleEntry` starts the pair with `SOSO_DUMP_TRIGGERS=1` on both copies and
`SOSO_BATTLE_ROUTE=1` on the host only: the host walks to the nearest `EncounterTrigger`, presses
Interact if contact did not start the fight, then issues a basic-attack input sequence. Both copies
log every loaded trigger (inactive ones included) and every `Encounter`. QA is `qa-battle.py
--require-probe`.

```powershell
powershell -ExecutionPolicy Bypass -File tools/two-client.ps1 -Clients 2 -BattleEntry -Qa
```

The trigger map, waypoints, log lines and failure table are in `docs/battle-entry.md`. A pass ends
with `route: battle started`, `encounter: start … participants=[P:…,E:…]`, a `combat: hit` on the
host whose `seq` appears as `combat: hp` on the guest, and `RESULT: PASS (n/m)`.


## Single-runner lease (required by every launcher)

`tools/game-lease.ps1` enforces one game runner per machine. Dot-source it, acquire before any game
launch, release at the end:

```powershell
. (Join-Path $PSScriptRoot 'game-lease.ps1')
$lease = Enter-GameLease -Holder 'acceptance.ps1 <gate>' -Build (& git rev-parse --short HEAD)
if (-not $lease) { exit 2 }        # prints "lease: held by <holder> since <time>" and fails at once
try { ... run one gate ... } finally { Exit-GameLease $lease }
```

Rules: never wait, never queue, never launch without it. A lease whose pid is dead is reclaimed and
logged (`lease: reclaimed stale lease ...`). `local\game.lease` is JSON (holder, pid, started, build)
so every artifact traces to one holder and one commit.

## Unit tests (no game, no Unity)

Two console projects compile one production file each with `SOSO_TESTS` and assert the pure half of a subsystem.
Exit code 0 means every test passed.

```powershell
& "D:/New folder (2)/popcoop/tools/dotnet/dotnet.exe" run --project tools/StorySync.Tests -c Release    # S4 wire, hashing, assembler
& "D:/New folder (2)/popcoop/tools/dotnet/dotnet.exe" run --project tools/LevelTravel.Tests -c Release  # S5 wire, ledger, ready tracker
& "D:/New folder (2)/popcoop/tools/dotnet/dotnet.exe" run --project tools/ScriptedInput.Tests -c Release # scenario parser and timeline
```

## Acceptance: one command, one verdict

`tools/acceptance.ps1` runs the gates that exist, in a fixed order, and prints one table with each
gate's artifact, its own `RESULT:` line and a one-line honesty note. It **never launches the game
itself** — every row calls an existing script, so that script's semantics and artifact names stay
the source of truth.

```powershell
powershell -ExecutionPolicy Bypass -File tools\acceptance.ps1
# prove the wiring without launching anything:
powershell -ExecutionPolicy Bypass -File tools\acceptance.ps1 `
    -SkipGateA -SkipGateALoss -SkipGateC -SkipGateD -SkipStory
```

| Row | Skip switch | What it calls | Honesty note |
|---|---|---|---|
| Gate A — 2-player mock, clean | `-SkipGateA` | `tools\gate.ps1 -Gate A` | `mock pair` |
| Gate A loss | `-SkipGateALoss` | `tools\gate.ps1 -Gate loss -Loss 10 -DelayMs 80` | `loss 10%/80 ms` |
| Gate C2 — real Steam, friends-only | `-SkipGateC` | `tools\gate-c.ps1 -Mover guest` (no `-PublicLobby`) | `real Steam friends-only` |
| Gate D — forced encounter | `-SkipGateD` | `tools\two-client.ps1 -Clients 2 -BattleEntry` with parent `SOSO_DEBUG_FORCE_ENCOUNTER`, then `qa-battle.py --require-probe --forced` | `forced entry, forced participants` |
| Story checker | `-SkipStory` | `tools\two-client.ps1 -Clients 2` with `SOSO_SCRIPT_FILE=bot-scenarios\archivist-talk.json`, then `qa-story.py --require-snapshot` | `snapshot + dialogue` |

The table (also written as `SUMMARY.md`):

```
| Gate | Artifact | RESULT | Honesty note |
|---|---|---|---|
| Gate A - 2-player mock, clean | gate-a\A-<stamp>.qa.out | `RESULT: PASS (19/19)` | mock pair |
| Gate C2 - real Steam, guest walks | - | `SKIPPED (-SkipGateC)` | real Steam friends-only; SKIPPED is not a pass |
| Gate D - forced encounter | - | `FAIL: prerequisite missing - ...` | forced entry, forced participants |
```

`FAIL:` is used when a gate never reached its checker (missing prerequisite, no fresh artifact,
stale log); otherwise the cell is the checker's exact `RESULT:` line. The overall line is `PASS`,
`FAIL k/n`, or `NOT RUN` when every gate was skipped.

### Artifacts

```
local\qa\acceptance-<yyyyMMdd-HHmmss>\
  SUMMARY.md                 the table plus failures/skips/environment notes
  acceptance.log             what ran, in order
  gate-a\                    the fresh A-* files (qa.out, harness.log, host/guest logs, screenshots)
  gate-a-loss\               the fresh loss-* files
  gate-c2\                   the fresh C2-guest-* files (qa.out, logs, run.log, lobby.txt)
  gate-d\                    host/guest plugin logs, gate-d.qa.out, harness\ (screenshots, save backup)
  story\                     host/guest plugin logs, gate-story.qa.out, harness\
```

Each gate's `<gate>.run.out` is that child script's stdout/stderr. Artifact file names are left
exactly as the gate wrote them.

### Where the summary refuses to lie

* **Stale artifact.** Only files written after the gate started (and in its expected prefix) are
  copied. If an old `A-*.qa.out` exists, it is ignored; if no fresh artifact appeared, the row is
  `FAIL: no fresh A-* artifact ...`.
* **Stale log.** Gate A/loss/D/story only count a pass when the plugin logs they assert on were
  written by this run. A missing or old `plugin.log` fails the row even if the checker would pass on
  last night's log.
* **Gate C2's exit code.** `gate-c.ps1` exits 0 even when its own QA printed `RESULT: FAIL`.
  Acceptance keys on the `qa.out` `RESULT:` line, so the exit code cannot hide a red C2.
* **Gate D's label.** The row fails if the host log has no `debug: encounter forced name=` line,
  even when `qa-battle.py` passes — a walked-in battle is not the forced-entry gate the row claims.
* **Skips.** `SKIPPED` prints with the switch and `SKIPPED is not a pass`; the overall line says
  `NOT RUN` when nothing ran.
* **Missing prerequisites.** No built DLL, no game folder, no Python, VM not running (C2), VM
  flagged running (mock gates), the gate-c lock, or the wrong save level fails that gate with a
  `prerequisite missing:` list. It never becomes a silent skip.

### Two environments, two passes

Gate C2 needs the lab VM running; Gates A/loss/D/story need it off (the mock copies freeze with the
VM up). Acceptance does not start the VM — that is a deliberate prerequisite failure. It can stop
it after C2 with `-StopVmAfterGateC` (runs `local\stop-vm.ps1`), but it will never start it.

The mock gates and the story gate also need different saves served as slot 0:

* Gates A/loss/D: the Mooncradle training save (level GUID `304315e8…`).
* Story: the ArchivistRoom save (level GUID `bfe90601…`, normally `SOS_SaveSlot99.sos`).

Acceptance reads `checkpointData.level.levelDefinitionGuid` from `SOS_SaveSlot0.sos` and fails the
gate with the swap instruction in `docs/headless-lab.md` instead of swapping the save itself. So a
full verdict is normally two invocations: `-SkipGateC` with the Mooncradle save, and
`-SkipGateA -SkipGateALoss -SkipGateD` (plus `-SkipGateC` if the VM is off) with the ArchivistRoom
save.

`tools\gate.ps1` hardcodes `D:\seaofstars-online` for the verbatim pre-S6 harness and its
`local\qa` output, and that harness always launches `D:\sos-game` / `D:\sos-game2`. Acceptance
checks those paths and rejects a redirected `-HostDir`/`-GateRepo` for Gate A/loss rather than
running a different install than the one it validated.

## Travel sync checker (S5)

`tools/qa-travel.py` asserts the `travel:` log contract from `LevelTravel.cs`
(`docs/slice-s5-leveltravel.md`) across a host and a guest log. It is strict: a missing line is a
FAIL, never a skip, so a run that never crossed a door cannot look like a pass.

```powershell
python -I tools/qa-travel.py --host <host plugin.log> --guest <guest plugin.log> [--require-apply]
# RESULT: PASS (29/29) default, RESULT: PASS (33/33) with --require-apply
```

What a pass proves, per commit: the host captured a door and its probe listed a `LevelLoadingZone`;
exactly one `travel: commit` per `commitSeq` and one host landing per commit; the peer logged
`travel: commit in` and exactly one `travel: apply … status=0` with the committed level and entrance;
peer spawn within `--tolerance` (1.5 m) of the committed spawn and both clients' `party=` within the
same tolerance with equal `dir=`; two landings on the same level at least `--settle` seconds apart
(5 s, the contract's double-load window) on both sides; a `travel: ready … status=0` per commit, no
ready timeout, no `travel: dropped`, and no reject other than `busy` and no `kind=inlevel` commit; final `travel: status` clean
(`applying=false`, `dropped=0`, host `pending=false diff=0`).

`--require-apply` adds four explicit evidence assertions (a transition, an apply, a host landing, a
peer landing). `--host-artifact` / `--guest-artifact` append extra run artifacts (a log pulled from a
VM) to that side before parsing — they never substitute for a missing line.

Preconditions the checker enforces instead of assuming: the host ran the read-only door probe, so
the acceptance run needs `SOSO_DUMP_DOORS=1` on the host, and the loaded map must actually contain a
`LevelLoadingZone`. Until a save with a reachable door exists, that pair of rows is red by design —
do not delete them to get green.

Synthetic fixtures prove the checker itself, without a game:

```powershell
# green: the two fixtures are a three-transition run (switch to ArchivistRoom, back, and back again)
python -I tools/qa-travel.py --host tools/fixtures/travel-host.log --guest tools/fixtures/travel-guest.log
# RESULT: PASS (29/29); add --require-apply for PASS (33/33)

# red: drop the peer's second apply and the same run fails
python -I tools/qa-travel.py --host tools/fixtures/travel-host.log --guest <copy without the seq=2 apply>
# FAIL  every commit was applied exactly once … RESULT: FAIL (28/29)
```

## Save transfer acceptance checker (S5)

`tools/qa-save.py` asserts acceptance D (a fresh guest reaches the host's save) and E5 (the guest's
own save folder is untouched) from the two plugin logs plus two md5 manifests the runner captured
before and after the run. The checker only reads: it never hashes or writes a save file, so it
cannot manufacture E5. Missing lines are FAIL, never a skip.

```powershell
# D + E5, strict
python -I tools/qa-save.py --host <host plugin.log> --guest <guest plugin.log> `
    --guest-saves-before local/qa/saves-before.md5 --guest-saves-after local/qa/saves-after.md5 `
    --require-applied
```

Manifests are one `<md5>  <path>` line per file (`md5sum` output, `md5sum -b`'s `*` marker, a
`path,<md5>` CSV, or `Get-FileHash -Algorithm MD5 | Format-Table` all parse). Paths are compared
after stripping the directory both manifests share, so capture both from the same save root.

Default mode also accepts the mid-session negative: a guest request refused with
`save: rejected reason=notitle` / ack 5 and no blob moved is a PASS. `--require-applied` is the
strict D arm — that refusal-only run then FAILs. The synthetic proof lives in `tools/fixtures/`:

```powershell
python -I tools/qa-save.py --host tools/fixtures/save-host.log --guest tools/fixtures/save-guest.log `
    --guest-saves-before tools/fixtures/save-hashes-before.md5 `
    --guest-saves-after tools/fixtures/save-hashes-after.md5 --require-applied
# RESULT: PASS (17/17)

python -I tools/qa-save.py --host tools/fixtures/save-host.log --guest tools/fixtures/save-guest-bad.log `
    --guest-saves-before tools/fixtures/save-hashes-before.md5 `
    --guest-saves-after tools/fixtures/save-hashes-after-bad.md5
# RESULT: FAIL (8/17)  (chunk/wire/level/party/GPI/reject/drop/E5 all fail)
```
