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

## Real-Steam VM startup (2026-11-20 findings)

- **Give the VM dynamic memory, 1–6 GB.** A fixed 3–6 GB start fails with
  `0x800705AA insufficient resources` even with ~11.7 GB free. Dynamic memory starts small and grows
  under the software renderer without asking Hyper-V to reserve the whole range. For an existing VM:

  ```powershell
  Set-VMMemory -VMName SOS-CoOp-Peer -DynamicMemoryEnabled $true -MinimumBytes 1GB -StartupBytes 1GB -MaximumBytes 6GB
  ```

  `tools\vm\create-vm.ps1` currently passes a fixed `-MemoryStartupBytes`; a VM recreated from it
  needs the same adjustment.
- **Start guest Steam after boot and confirm it is running.** In the 19:44 C2 run the gate logged
  `steam running: False` after the 25 s wait and the run died; nothing can join without the client.
  Treat a false confirmation as a failed run, not a warning.
- **Do not fire `schtasks /IT` too early in the session.** The interactive-token task is flaky before
  the guest's console session and shell are up; wait for the boot confirmation (the gate's
  `guest up:` line) and the Steam process before creating the game task.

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

Public-lobby control arm (the default is friends-only; see `docs\lobby-friends.md`):

```powershell
powershell -ExecutionPolicy Bypass -File tools\run-lab.ps1 -Players 2 real -Deploy -PublicLobby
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
| `-PublicLobby` | off | Real mode only: host creates a **public** lobby (`SOSO_LOBBY_PUBLIC=1`). Unset is the shipping friends-only path. |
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
   SOSO_NO_OVERLAY=1 SOSO_PLAYER_INDEX=0`, minimized. **`SOSO_LOBBY_PUBLIC` is left unset** (the
   shipping friends-only path); pass `-PublicLobby` to set it to `1` for the control arm. The lobby
   id is parsed from **that run's** `plugin.log` (`steam: lobby created <id>`) after deleting the
   stale log and `endpoint.txt`; `endpoint.txt` is never read.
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
| C guest walks (real Steam) | `tools\gate-c.ps1 -Mover guest` | `C2-guest-<ts>.{qa.out,host.log,guest.log,run.log,lobby.txt}` |
| C host walks (real Steam) | `tools\gate-c.ps1 -Mover host` | `C2-host-<ts>.*` |
| C public control | `tools\gate-c.ps1 -Mover guest -PublicLobby` | `C-guest-<ts>.*` |

Gate A uses the verbatim pre-S6 harness in `local\pre-s6-original\`; `tools\gate.ps1` only tees its
stdout and the QA stdout, so the harness stays unedited and the comparison keeps its meaning.
Gate C/C2 runs one direction per invocation and names the mover in the artifact. `gate-c.ps1` now
defaults to a **friends-only** lobby (the shipping default, artifacts `C2-*`); `-PublicLobby` is the
explicit opt-out used only as the control arm (artifacts `C-*`). `run-lab.ps1` and
`steam-host.ps1` follow the same default: `SOSO_LOBBY_PUBLIC` stays unset unless `-PublicLobby` is
passed. Every run also writes
`<label>-<stamp>.lobby.txt`: the lobby type requested vs created, `SOSO_LOBBY_PUBLIC` presence,
`LobbyCreated_t`/`LobbyEnter_t` results, the join path/result, and both accounts' presence at
launch. See `docs\lobby-friends.md` for the run matrix and the "Invisible friend cannot join"
checklist.

Correction (2026-11-20): the earlier claim that the accounts were not Steam friends was wrong — they
are friends, and both run Invisible. The public lobby was a lab deviation on a false premise.

## Mock gates need the VM off

Mock gates (`tools\gate.ps1`) refuse to run while the Hyper-V worker `vmwp` exists. Symptom if you
skip this: both game copies freeze immediately after `TitleScreen.OnContinue()` at the save load
(log ends at scene `Empty`), and the QA prints `RESULT: FAIL (0/8)` even though the same build passes
with the VM off. Stop the VM first with `local\stop-vm.ps1`; start it only for the real-Steam gates.

## Loading a specific save slot

`SOSO_LOAD_SLOT` does **not** select a slot; it only gates the headless Continue press (0 = the
game's own last slot). Loading a chosen slot by number was tried and does not work:

- `SaveManager.LoadSaveSlot(n)` called from the plugin at the title screen (build `fba34c7`,
  2026-11-20): the call is issued (`auto: SaveManager.LoadSaveSlot(99) requested`) and the game stays
  on `TitleScreen`; the branch has been removed.
- Rewriting `SOS_SaveDataIndex.sos` to list only the wanted slot: still `TitleScreen`.

Working technique — serve the save as slot 0 (data swap), backup and verify first:

```powershell
$saves = "$env:USERPROFILE\AppData\LocalLow\Sabotage Studio\Sea of Stars"
$backup = "local\save-backup-$(Get-Date -Format yyyyMMdd-HHmmss)"
New-Item -ItemType Directory -Force $backup | Out-Null
Copy-Item "$saves\*" $backup -Recurse -Force
Copy-Item "$save\SOS_SaveSlot$Wanted.sos" "$save\SOS_SaveSlot0.sos" -Force   # e.g. Wanted=99
```

Run the lab normally (`SOSO_LOAD_SLOT=0`, Continue loads the served file). Afterwards restore and
**prove the restore**:

```powershell
Copy-Item "$backup\*" $saves -Recurse -Force
Get-FileHash "$saves\*.sos" | Format-Table   # must equal the hashes taken before the swap
```

Record the pre/post hashes in the run report. The swap is a lab technique, never a shipped path; the
save identity inside the file keeps its original `saveId`/`slotIndex` and the game loads it anyway.

## Crafting a lab save (lab-only)

A party-formed save may be **synthesised from a copy, never taken from a player**. Copy the slot into
`local/save-lab/`, record md5s, edit only the copy, serve it as slot 0 for the run, and restore the
player folder afterwards with md5 verification. Never ship a crafted save, never place it in the repo
outside `local/`.

Format (Sea of Stars 2.0.58728): **2 header bytes + compact JSON**, no whitespace, no checksum field.

Measured behaviour (2026-11-20, slot 0 / slot 99 as bases):

| Edit | Result |
|---|---|
| byte-identical copy served as slot 0 | loads normally (`Mooncradle_Art`) |
| insert one space after `{` (file +1 byte, values unchanged) | **rejected**: the game silently loads another slot (`ArchivistRoom_Art`) |
| rewrite the checkpoint position with different-length numbers | **rejected**, same silent fallback |
| same-length numeric edit (`-74.5` → `-74.6`) | **accepted** (`Mooncradle_Art`), but the spawn still snaps to the savepoint anchor, so a position edit alone does not move the party |
| slot 99 copy with level GUID swapped to Mooncradle + equal-length position at WYRD, entrance id left | **rejected**: fell back to slot 99 |

So the 2 header bytes are **length-bound**: any edit that changes the file length is refused, and a
refused slot-0 file makes Continue load the other slot without an error log. Same-length edits pass
integrity. Cross-level repointing was not made to work inside this budget (the stale `lastUsedEntranceId`
from the other level is the prime suspect; an empty entrance changes the length and therefore needs a
length-preserving encoding). Repointing across levels is therefore unproven, and a crafted save has
**not** produced a party-formed battle entry.

The Gate D forced-encounter attempt remains unproven at the game API: `Encounter.InitiateEncounter
(PlayerPartyCharacter)` throws `ArgumentOutOfRangeException` (empty party/enemy lists) for the
Mooncradle tutorial encounter, and the encounter that does start reports `players=1 participants=[]`.

## Harmony patch guard (2026-11-21)

`harmony: applied <n> patches` is logged after PatchAll; a failure is one greppable line,
`harmony: PATCHALL FAILED <ExceptionType>: <message>`. `tools/gate.ps1`, `tools/gate-c.ps1` and
`tools/two-client.ps1` scan the run's logs for `PATCHALL FAILED` and `INPUT PATCHES MISSING` and
**exit 3 without printing a RESULT** — a gate that ran with zero patches proves nothing.

`HarmonyTypeGuards.Verify()` runs before PatchAll and compares the game's reflected return type with
the type the save-blocking prefix declares (it caught the System/Il2Cpp `Task<bool>` mismatch class
from 2026-11-20). `InputPatchesPresent()` then asserts at least five input-targeting methods were
patched, logging `harmony: INPUT PATCHES MISSING` otherwise.

Lesson: a Harmony prefix must speak the game's own types, and a patch set must fail loudly when it
does not.

One accident from 2026-11-21, recorded because the guard now prevents its consequence: Gate A was run
while the crafted Elder Mist save was still served as slot 0, so the gate executed inside a battle and
failed its walk assertions (17/19). The save a gate expects must be served before it starts; the
harmony/log guard and the lease make the *reason* visible, not the mistake impossible.

Third instance of the same lesson (2026-11-21): "the game ignores our input" was again "we press a
path the game does not read". The combat command popup is Unity UI — `BattleCommandSelectorItem`
implements `ISubmitHandler`/`ISelectHandler`, driven by the `EventSystem`, not `PlayerInputs`. The
read probe showed every named getter false during presses; the fix is to drive the selector through
`EventSystem.SetSelectedGameObject` and the UI event handlers (env-gated `SOSO_UI_PROBE` /
`SOSO_UI_SUBMIT`, logged as `ui: …`), never through the gameplay input path.

## Save slots are disposable

The two save slots on this machine are **throwaway test saves** (owner decision, 2026-11-21). Serve a
crafted save straight over slot 0, overwrite it as often as you like, and do not back up or restore.
`tools/two-client.ps1` and `tools/visible-pair.ps1` no longer do. The previous habit of backing up
before every run also produced a real trap: successive backups captured crafted saves, so a later
"restore" put a crafted save back in place.

## Level transition zones by level (2026-11-21, door probe)

A door test is only possible in a level whose zone is **active**. Measured with `SOSO_DUMP_DOORS=1`:

| Level | Zone | Position | Active | requireInput | Level/entrance |
|---|---|---|---|---|---|
| Elder Mist Trials `11810c46…` | `LOADING_STUFF/LevelLoadingZone_Evermist_B/LoadingZone` | (49.51, 1.24, -13.32) | **No** | yes | 72e9f269… / 1af99c16… |
| Moorlands `77a7111e…` | `LevelLoadingZone_Entrance/LoadingZone` | (14.21, 3.00, 22.48) | **Yes** | no | 4776b2f6… / fef6912b… |
| Moorlands | `LevelLoadingZone_ExitLake/LoadingZone` | (270.03, 1.00, -22.90) | **Yes** | no | 4776b2f6… / ba9783cd… |
| Moorlands | `LevelLoadingZone_Exit/LoadingZone` | (512.88, 1.60, -20.20) | **Yes** | no | 4776b2f6… / fbdf38f5… |

So Elder Mist cannot test a door (inactive zone, presses do nothing); Moorlands can, and its Entrance
zone is the one that produced the passing travel artifact. Craft with `--checkpoint 0` at the zone
position; the engine places the party at the entrance landing, so a door commit carries no spawn.

## `SOSO_SAVE_DIR` — partial (parked)

Env-gated redirect in `SaveFileRedirect.cs`: `SaveLoadStandalone.SaveFile/LoadFile/DeleteFile` rewrite
names into `SOSO_SAVE_DIR`. Proven: `SOS_SaveDataIndex` and `SOS_Options` redirect. **Not proven:** the
slot files — no redirect line is logged for `SOS_SaveSlotN`, and a run with the override set stalls on
`TitleScreen`, so the slot listing/read uses another path. Do not call it a per-copy save root. The
VM guest's own LocalLow is the supported isolated root for the save-transfer acceptance.

## Two traps that will bite the next person

**Guest index on a TitleScreen save transfer.** The guest must start with `SOSO_PLAYER_INDEX=1`. Without
it it announces index 0, the host's save-transfer guard reads the request as host-authored and drops it
(`save: dropped reason=nonhost type=56`), and nothing happens. With it, the host logs `save: request …
reason=join`, sends, and the guest applies in memory (`save: applied … save=mem-only`).

**"Run acceptance" is two commands, not one.** The gates need different slot-0 saves and acceptance never
swaps saves. Pass 1 (Mooncradle training save) runs Gate A, Gate A loss and Gate D
(`-SkipGateC -SkipStory`); pass 2 (ArchivistRoom save) runs the story checker
(`-SkipGateA -SkipGateALoss -SkipGateC -SkipGateD -StoryScenario …archivist-talk3.json`). The VM arm
needs its own pass with the VM running. Quote the pass, not just "acceptance".
