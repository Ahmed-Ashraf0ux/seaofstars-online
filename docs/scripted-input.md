# Scripted input program (travel + buttons)

The bot used by the lab can hold one stick direction for 4 s (`SOSO_SCRIPT_MOVE`), and nothing else.
That is enough to prove the two bodies are wired together, and not enough for any remaining gate:
one enemy is in range, the plaza with several actors is ~80 m away, no attack can be issued, and no
`Confirm` can be pressed. This program replaces that one hard-coded walk with a scenario file.

## How it works

The program answers **Rewired** reads for the local player — the same layer the peer's streamed
input is applied to (`RewiredInput.cs`). It patches nothing in the game's own input classes and
never sends OS input: no `SendInput`, no `keybd_event`, no `SetForegroundWindow`. The window can stay
minimized. Because the game's `PlayerInputs` reads Rewired, a scenario can move the body and press
movement, interact, confirm or menu actions exactly as a controller would.

The scenario is evaluated analytically: every frame the plugin asks the timeline for the current
stick and held actions, and for the press/release edges that happened since the last frame. Edges are
computed from step boundaries, so a tap that starts and ends between two frames is still delivered
to `GetButtonDown` — a slow frame cannot swallow a press.

## Choosing a scenario file

| Environment variable | Meaning |
|---|---|
| `SOSO_SCRIPT_FILE=<path>` | Scenario JSON to run. Without it nothing is driven. |
| `SOSO_SCRIPT_START_DELAY=<seconds>` | Overrides the file's `startDelay` (default 8). Use a larger value if the save loads slowly. |
| `SOSO_SCRIPT_PLAYER=<id>` | Pins the Rewired player id. Only needed if the co-op manager lookup does not find the local player (the log says `waiting for a local player`). |
| `SOSO_LOG_ACTIONS=1` | Dumps every Rewired action id/name the game exposes, then starts normally. Use it once per build to write scenarios without guessing names. |
| `SOSO_SCRIPT_MOVE=1` | Keeps the old 4 s walk. **When set, `SOSO_SCRIPT_FILE` is ignored** and this program never overrides an input. |

The clock starts when the local Rewired player exists (`SinglePlayerPlusManager.allActivePlayers[0]`)
and `startDelay` seconds have passed. Before that the game reads real hardware; after that the
program owns the stick axes and the action names the scenario mentions, including after the last
step, where it holds everything neutral. Restart the copy to hand control back.

## Scenario schema

```json
{
  "name": "optional label",
  "description": "optional one-line note",
  "startDelay": 8,
  "steps": [
    { "move": { "x": -1, "y": 0 }, "seconds": 12 },
    { "hold": ["Interact"], "seconds": 0.5 },
    { "tap": ["Confirm"] },
    { "wait": 3 }
  ]
}
```

Top level:

| Key | Required | Meaning |
|---|---|---|
| `steps` | yes | 1–1024 step objects, run in order. |
| `name` | no | Label used in the log. |
| `description` | no | Written to the log when the file loads. |
| `startDelay` | no | Seconds between "local player exists" and the first step. Default `8`. |

Each step has exactly **one** action key, plus an optional `seconds`:

| Step | Shape | `seconds` | Meaning |
|---|---|---|---|
| move | `{ "move": { "x": -1, "y": 0 }, "seconds": 12 }` | required, > 0 | Holds the stick. `x`/`y` are clamped into `[-1, 1]`; there is no upper duration cap (120 s and more are fine). `x` drives Rewired actions whose name contains `Horizontal`, `y` the ones containing `Vertical`. |
| hold | `{ "hold": ["Interact"], "seconds": 0.5 }` | required, > 0 | Holds the named actions down. A single string is accepted instead of an array. |
| tap | `{ "tap": ["Confirm"] }` | optional, default `0.15` | A short hold: `GetButtonDown` fires at the step start, `GetButtonUp` at its end. |
| wait | `{ "wait": 3 }` or `{ "wait": { "seconds": 3 } }` | in the value | Does nothing. Stick neutral, no actions held. |

Rules the parser enforces before the game is touched (so a typo cannot silently change a test):

* strict JSON — no comments, no trailing commas, no unquoted keys, no leading zeros;
* unknown keys anywhere are errors;
* `seconds` must be finite, greater than zero and at most 86400;
* at most 32 distinct action names per scenario (the timeline carries them in a `uint` mask);
* action names are matched to the game case-insensitively; names that do not exist on the build are
  logged as warnings and simply do nothing.

Step intervals are half-open: a step starting at `t` owns `t`, and elapsed time equal to the total
duration means "finished".

## Discovering action names

Run any scenario once with `SOSO_LOG_ACTIONS=1`. Near the start of the run the log contains:

```
actions: local rewired player id=0 name='Player0'; 47 actions in ReInput.mapping
actions: id=0 name=Horizontal type=Axis
actions: id=1 name=Vertical type=Axis
actions: id=12 name=Interact type=Button
actions: id=13 name=Confirm type=Button
...
actions: end (use these names verbatim in a scenario's hold/tap lists)
```

Use those names in `hold`/`tap`. Case does not matter, spelling does. The table is ReInput's action
mapping — the same actions the local Rewired player reads; the dump prints that player's id and name
next to it. A scenario that was written before the dump is still safe: the load line reports
`resolved N/M action names`, and each name the build does not have produces a
`script: WARNING unknown action '...'` line.

## Example 1 — walk 80 m to the plaza

`tools/bot-scenarios/script-walk-80m.json`:

```json
{
  "name": "script-walk-80m",
  "startDelay": 8,
  "steps": [
    { "move": { "x": -1, "y": 0 }, "seconds": 40 },
    { "wait": 2 }
  ]
}
```

40 s of a held stick is roughly 80 m at the game's walking speed. The log's `sync:` lines carry
`pos=(x,y,z)` every 3 s (10 s when `SOSO_SCRIPT_MOVE` is off), so adjust `seconds` to the scene rather
than trusting the estimate. The walk is bracketed by the existing QA markers:

```
script: step 1/2 move x=-1.00 y=0.00 for 40.00s (t=...)
bot: walking left (t=...)
bot: stopped (t=...)
```

## Example 2 — walk to a chest and press Interact

`tools/bot-scenarios/script-chest-interact.json`:

```json
{
  "name": "script-chest-interact",
  "startDelay": 8,
  "steps": [
    { "move": { "x": 0, "y": -1 }, "seconds": 6 },
    { "wait": 0.5 },
    { "tap": ["Interact"] },
    { "wait": 1.5 },
    { "tap": ["Confirm"] },
    { "wait": 3 }
  ]
}
```

The direction and duration depend on the chest's position; use `sync: pos=` to aim it. The
`Confirm` tap is there for chests that open a dialog. Every press is also logged with the marker the
trio QA already understands:

```
bot: action Interact (t=...)
bot: action Confirm (t=...)
```

## Running it

One local copy, scenario only (no session, no Steam):

```powershell
powershell -ExecutionPolicy Bypass -File tools/scripted-input.ps1 `
    -Scenario tools/bot-scenarios/script-walk-80m.json
```

That is the exact command a runner uses. The script starts the copy minimized with
`SOSO_TEST_WINDOW=1`, `SOSO_LOAD_SLOT=0` and `SOSO_SCRIPT_FILE=<absolute path>`, waits for
`script: finished`, prints the `script:`, `bot:`, `actions:` and `sync:` lines, then kills only the
process it started. It refuses to start if the same game directory is already running and never
kills another copy.

Useful switches: `-GameDir D:\sos-game2`, `-StartDelay 15`, `-Player 0`, `-LogActions`,
`-Transport mock -Slot 1` (host a mock session), `-TimeoutSeconds 600`, `-KeepRunning`.

During a co-op run, set `SOSO_SCRIPT_FILE` in the parent shell and let the existing harness launch the
copies; each copy drives its own local player:

```powershell
$env:SOSO_SCRIPT_FILE = (Resolve-Path tools/bot-scenarios/script-walk-80m.json).Path
powershell -ExecutionPolicy Bypass -File tools/two-client.ps1 -Clients 2 -Qa `
    -Scenario tools/bot-scenarios/trio-walk.json -SyncSeconds 120
Remove-Item Env:SOSO_SCRIPT_FILE
```

## Tests

The parser, validator, action-name resolver and timeline are pure .NET; the tests load the same
source files the plugin builds and need no game, Unity or BepInEx:

```powershell
& "D:/New folder (2)/popcoop/tools/dotnet/dotnet.exe" run --project tools/ScriptedInput.Tests -c Release
```

Expected tail: `RESULT: PASS (42/42)`, exit code 0. The suite covers the JSON reader (including
trailing commas, escapes, leading zeros), the scenario schema and clamping, unknown/duplicate action
names, half-open boundaries, a 120 s move, tap windows, press/release edges across a long frame gap,
and release at the program end.

A scenario file can be checked before launching a copy (same build, no game):

```powershell
& "D:/New folder (2)/popcoop/tools/dotnet/dotnet.exe" run --project tools/ScriptedInput.Tests -c Release `
    -- --validate tools/bot-scenarios/script-walk-80m.json
# OK   tools/bot-scenarios/script-walk-80m.json: 'script-walk-80m' 2 steps, 0 actions, 42.00s, startDelay=8.0s
```

## `SOSO_SCRIPT_MOVE` compatibility

The 19/19 gate must not change. When `SOSO_SCRIPT_MOVE=1`:

* `ScriptedInput.EnsureInitialised` returns before reading `SOSO_SCRIPT_FILE`; no file is opened and
  no timeline exists.
* `RewiredInput.Axis` takes its original local branch first: `InputSync.Scripted` is true, and the
  method returns `InputSync.ScriptAxisNow()` for `Horizontal` actions and `0f` for `Vertical` —
  exactly the values it returned before this change.
* `RewiredInput.Button` returns `null` for the local player, exactly as before ("the bot only
  moves; real buttons stay on hardware").
* The remote branches of both methods are unchanged, and the new `playerId` argument is ignored on
  every `SOSO_SCRIPT_MOVE` path.
* The only addition to the gate environment is `ScriptedInput.Tick(...)` in the tick, which logs and
  returns; it does not touch input state.

If both variables are set, the log records `SOSO_SCRIPT_MOVE=1 owns the local input; SOSO_SCRIPT_FILE is ignored`.

## Limits

* Only the Rewired getters the plugin already patches are driven: `GetAxis`, `GetAxisRaw`,
  `GetButton`, `GetButtonDown`, `GetButtonUp` (int action id and string action name). A read through
  a different Rewired API (for example a long-press variant the game does not use here) would not be
  redirected.
* Legacy `UnityEngine.Input` reads (an `EventSystem` UI widget listening to the keyboard directly)
  are outside this layer and are not driven. The game's own `PlayerInputs` reads Rewired, which is
  why movement, interact and menu actions work.
* Movement is expressed as `x`/`y` stick values, mapped to actions containing `Horizontal` /
  `Vertical`. Button steps must name a Rewired action that exists on the build.
* The scenario does not watch the game: it does not loop, branch on state, or retry a blocked walk.
  Each run is one fixed timeline; use `sync:` lines to choose the numbers for the next run.
