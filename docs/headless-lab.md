# Headless lab runs

One command brings up the host, every guest, waits until the plugin reports the co-op session on
all sides, runs the scripted bot, saves the logs and prints the QA summary. No game window is
shown, raised, restored or focused at any point.

## Prerequisites

| Piece | Requirement |
|---|---|
| Host PC | Windows 10/11, the game installed in `D:\sos-game` (override with `-HostDir`), plugin installed in that copy (`install.ps1` / `build.ps1`). |
| Mock runs | `D:\sos-game2`, `D:\sos-game3` for 3 players. Missing folders are created automatically from the host install: large files are hardlinked, `BepInEx\plugins`/`config` are real copies so each copy has its own plugin log. Same volume required for hardlinks. |
| Real-Steam runs | Run from an **elevated** PowerShell (Hyper-V/PowerShell Direct). Steam running and logged in on the host PC; one lab VM per extra player (see `tools\vm\create-vm.ps1`), guest account `coop / CoopLab!2026`, Steam running in the guest's console session (`ensure-login.ps1` types the password through `Msvm_Keyboard` if auto-logon is off). |
| Network | Mock runs use loopback UDP only (`47600+slot`). Real-Steam runs need the VM on a **bridged external switch** (`tools\vm\bridge-net.ps1` builds `SOS-LAN` on the physical NIC), not `Default Switch`: Steam must see two separate hosts, not two clients behind one NAT. |
| Python | `python` (or `py`) on `PATH` for `tools\qa-three-client.py`. |
| Scaling | `-Players` accepts 2 or 3 (the mod's lobby allows up to 4). |

The game itself must already contain a slot-0 save (the harness launches with `SOSO_LOAD_SLOT=0`).
`-Deploy` pushes the current `plugin\` package and the host's `LocalLow` saves into every VM before
the run.

## Commands

Mock, three local copies (fast, no Steam, no VM):

```powershell
powershell -ExecutionPolicy Bypass -File tools\run-lab.ps1 -Players 3 mock
```

Mock pair, two local copies, no bot:

```powershell
powershell -ExecutionPolicy Bypass -File tools\run-lab.ps1 -Players 2 mock -NoBot
```

Real Steam, host PC + one VM (2 players), pushing the current build and saves:

```powershell
powershell -ExecutionPolicy Bypass -File tools\run-lab.ps1 -Players 2 real -Deploy
```

Real Steam, 3 players (`SOS-CoOp-Peer` + `SOS-CoOp-Peer2`):

```powershell
powershell -ExecutionPolicy Bypass -File tools\run-lab.ps1 -Players 3 real -Deploy -VmNames SOS-CoOp-Peer,SOS-CoOp-Peer2
```

Useful switches:

| Switch | Default | Meaning |
|---|---|---|
| `-Players` | `3` | 2 or 3. Mock mode needs `Players-1` local game copies; real mode needs as many VMs. |
| `-Mode` (2nd positional) | `mock` | `mock` or `real`. |
| `-HostDir` | `D:\sos-game` | Host install; mock guest dirs default to `D:\sos-game2`, `D:\sos-game3`. |
| `-GuestDirs` | derived | Explicit local guest installs (mock). |
| `-VmNames` | `SOS-CoOp-Peer` | Guest VMs (real). |
| `-Deploy` | off | Push `plugin\` + `LocalLow` saves into each VM first. |
| `-NoBot` | off | Skip `SOSO_SCRIPT_MOVE` and the `bot: stopped` wait. |
| `-ReadySeconds` / `-BindSeconds` / `-BotSeconds` | 240 / 120 / 120 | Per-phase timeouts. |
| `-StopVm` | off | Shut the VM(s) down during teardown (guest tasks/games are always stopped). |
| `-NoRestoreSaves` | off | Leave the host's `LocalLow` saves as the run left them. |
| `-Scenario` | `trio-walk.json` for 3 players | Passed to `qa-three-client.py --scenario`. |

## What the run does

1. Kills leftover `SeaOfStars` processes; in mock mode clears `%TEMP%\seaofstars-online` so an old
   `MOCK1` lobby file cannot be joined.
2. Prepares guests: local installs get a fresh copy of the host's plugin folder; VMs get
   `start-steam.ps1 -StartVm` and, with `-Deploy`, `push-plugin.ps1` + `push-saves.ps1`
   (both use the chunked base64 push because `Copy-VMFile` fails with `0x80070015` here).
3. Starts the host with `tools\steam-host.ps1`: `SOSO_TEST_WINDOW=1 SOSO_LOAD_SLOT=0 SOSO_HOST=1
   SOSO_NO_OVERLAY=1 SOSO_LOBBY_PUBLIC=1 SOSO_PLAYER_INDEX=0`, minimized. The lobby id is parsed
   from **that run's** `plugin.log` (`steam: lobby created <id>`) after deleting the stale log and
   `endpoint.txt`; `endpoint.txt` is never read.
4. Starts guests with `SOSO_JOIN=<lobby> SOSO_PLAYER_INDEX=<i> SOSO_LOAD_SLOT=0
   SOSO_TEST_WINDOW=1`. Local copies use `Start-Process -WindowStyle Minimized`. VMs use a
   scheduled task with an **interactive token** (`/IT`, falling back to `/RP` if the image requires
   it) because PowerShell Direct runs in session 0; the game is started with `start "" /min`.
5. Waits on every side for `session: peers=N connected=N` (N = `Players-1`) and then for N
   `coop: remote player bound to` lines. Timeouts are reported but do not abort the run: the logs
   are still collected so the failure is inspectable.
6. Waits for `bot: stopped` on every side (the bot is the Rewired-level scripted walk, no keyboard),
   then `-SettleSeconds` for one final status line.
7. Copies `plugin.log` from every side into the run folder (VM logs via `pull-guest-log.ps1`).
8. Stops the guest scheduled tasks and game processes, optionally stops the VM, kills local game
   copies and restores the host saves.
9. Runs `tools\qa-three-client.py` with the collected logs in player-index order
   (`host.log guest-1.log guest-2.log`) plus `--scenario tools\bot-scenarios\trio-walk.json` for a
   3-player run (override with `-Scenario`), and prints the QA lines plus a `RESULT: PASS|FAIL`
   summary. Exit code 0 only when everything passed. If the QA script is missing, QA is skipped
   and the run exits 1.

## Where the evidence lands

```
local\run-<yyyyMMdd-HHmmss>\
  run.log                  full transcript of the orchestration
  lobby.txt                lobby id, mode, player count
  host.log                 host plugin.log
  guest-1.log, guest-2.log guest plugin.log copies (local and VM)
  vm-start-<vm>.log        VM boot + Steam start output
  vm-push-plugin-<vm>.log  plugin push/install output (-Deploy)
  vm-saves-<vm>.log        save push output (-Deploy)
  vm-launch-<vm>.log       scheduled-task launch output
  vm-pull-<vm>.log         guest log transfer
  teardown-<vm>.log        guest task/game cleanup
  qa.txt                   raw QA output
  save-backup\             the host saves as they were before the run
```

Individual helpers can still be run by hand for diagnosis:
`tools\vm\get-guest-status.ps1` (one JSON line), `tools\vm\tail-guest-log.ps1` (last lines),
`tools\vm\stop-all.ps1 -KeepVm` (stop without shutting the VM down).

## Reading a failure

Start with `run.log`, then the failing side's `plugin.log` copy.

| Symptom | Where to look | Typical cause |
|---|---|---|
| `no lobby id from the host plugin log` | `host.log` | Steam not running/logged in on the host, plugin missing, or the game exited during boot (`start pid=` is the last line). |
| `not all sides saw N peer(s)` | `session: peers=… connected=…` in each log | Guest never joined: wrong lobby id, Steam not running in the VM, VM not on the bridged switch, or mock mailbox/lobby file not visible to that copy. |
| Peers connected but `bound=0` | `coop: peer connected` but no `coop: remote player bound to` | Characters/scenes differ (`coop: peer is in '…' but we are in '…'`), the party has no free character, or the slot binder failed (see `coop: bind failed`). |
| `bot=false` at timeout | `bot: walk scheduled` / `bot: walking left` / `bot: no movement` | The game never reached a playable state (still loading/cutscene), the co-op slot is not bound, or the save did not load. |
| QA `RESULT: FAIL` | `qa.txt` and the marked lines in both logs | The first failing assertion names its observable; compare that status line on both sides. |
| VM task created but nothing runs | `vm-launch-<vm>.log` `guest.proc` | Not logged on to the guest console, scheduled task created without `/IT`, or the anti-virus/UAC prompt blocked it. Use `ensure-login.ps1`. |
| `guest unreachable` in status polls | `get-guest-status.ps1` output | VM off, PowerShell Direct not enabled/integration services down, or wrong `coop` credential. |
| Logs stop mid-run | last lines of a `guest-*.log` | The game crashed; BepInEx may still have a `BepInEx\LogOutput.log` in the guest install. |

Never debug by opening or focusing the VM console: take a `PrintWindow` screenshot
(`tools\vm\shot-vm.ps1`) or, better, add a `Diag.Log` line and read it from the collected
`plugin.log`.

## Gate artefacts (acceptance evidence)

Every gate writes its own artifact set under `local\qa\` (gitignored). A gate does not count until
its `.qa.out` contains a `RESULT:` line.

| Gate | Script | Artifacts |
|---|---|---|
| A (2-player mock, clean) | `tools\gate.ps1 -Gate A` | `A-<ts>.{qa.out,harness.log,host.log,guest.log}` |
| A loss (10% / 80 ms) | `tools\gate.ps1 -Gate loss -Loss 10 -DelayMs 80` | `loss-<ts>.*` |
| C guest walks (real Steam) | `tools\gate-c.ps1 -Mover guest` | `C-guest-<ts>.{qa.out,host.log,guest.log,run.log}` |
| C host walks (real Steam) | `tools\gate-c.ps1 -Mover host` | `C-host-<ts>.*` |

Gate A uses the verbatim pre-S6 harness in `local\pre-s6-original\`; `tools\gate.ps1` only tees its
stdout and the QA stdout, so the harness stays unedited and the comparison keeps its meaning.
Gate C/C2 runs one direction per invocation and names the mover in the artifact. `gate-c.ps1` now
defaults to a **friends-only** lobby (the shipping default, artifacts `C2-*`); `-PublicLobby` is the
explicit opt-out used only for lab runs when friendship cannot be relied on (artifacts `C-*`).

Correction (2026-11-20): the earlier claim that the accounts were not Steam friends was wrong — they
are friends, and both run Invisible. The public lobby was a lab deviation on a false premise.

## Mock gates need the VM off

Mock gates (`tools\gate.ps1`) refuse to run while the Hyper-V worker `vmwp` exists. Symptom if you
skip this: both game copies freeze immediately after `TitleScreen.OnContinue()` at the save load
(log ends at scene `Empty`), and the QA prints `RESULT: FAIL (0/8)` even though the same build passes
with the VM off. Stop the VM first with `local\stop-vm.ps1`; start it only for the real-Steam gates.
