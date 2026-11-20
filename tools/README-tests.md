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
