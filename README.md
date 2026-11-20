# Sea of Stars Online

Online co-op for **Sea of Stars** (Sabotage Studio), built on the game's own local co-op. Two
players, two PCs, Steam or a direct lobby — no port forwarding, no streaming.

## What it does

Sea of Stars ships local co-op ("Single Player+"): a second player picks up a controller and takes
over another party member on the same screen. This mod puts that second controller on the internet:

- the host keeps the party leader; the joining player switches to a different party member;
- on each machine the **other player's character is a real co-op player**: the game gets a normal
  `SinglePlayerPlusPlayer` slot, the character is assigned to it, and its input comes from the
  peer's stream (axes + buttons at 30 Hz) instead of a gamepad;
- nothing is cloned, drawn or teleported by the mod — movement, animation, shadows, followers,
  interaction and combat turns are the game's own code for both bodies;
- traffic goes through **Steam AppID 480 ("Spacewar")** lobbies and `ISteamNetworkingMessages`, so
  players appear as Spacewar to Steam, need no extra purchase, and need no IP address or router
  change. A localhost mock transport runs the same session and input code for two-client tests on
  one PC.

## Status

Early, and this table says exactly what was proven:

| Milestone | State |
|---|---|
| Hook: BepInEx 6 loads in the Unity 2021.3.25f1 IL2CPP build | verified (log + interop generation) |
| Read game state: scene, leader, position, sprite, party | verified in a loaded save |
| Native co-op slot created and bound to the peer's character | verified (both copies, `joins=1`) |
| Peer input drives that character on the other machine | verified (two-client runs, minimized: clean and 10% loss + 80 ms delay) |
| Transport: mock lobby + sessions over localhost | verified (two-client run) |
| Transport: real Steam flat API loaded from a plugin path, graceful when Steam is off | verified (`InitFlat` rc=2, "Steam is probably not running") |
| Transport: real Steam **host** — init with a real account, friends-only lobby, lobby tag, id published | verified (real account, lobby created, `steam: lobby tag soso=soso1 set=True`) |
| Transport: real Steam join + relayed P2P between two accounts | **not tested** (one account cannot P2P to itself; needs a second account or PC) |
| Enemies, encounters, story, dialogue, items, map transitions | **not synced** — each copy simulates its own world |

Do not expect a finished co-op campaign. What is here is the transport, session, native slot and
input layer, tested with two real game clients on one PC.

## Requirements

- Sea of Stars **build 2.0.58728** (Unity 2021.3.25f1, IL2CPP), both players on the same build.
  The exe this was built against: SHA-256 `8009b8c8f842e02c12f8576f3b3aefcaddfc76048fe4d5233f5b5055bf08e427`.
- Windows 10/11 x64, the game installed for both players.
- Steam running and logged in on both machines (for the Steam path). No Spacewar ownership needed.

## Install

```
powershell -ExecutionPolicy Bypass -File install.ps1 -GameDir "<game dir>"
```

Installs BepInEx 6 (pre.2, hash-pinned), this plugin, the real `steam_api64.dll` from Steamworks.NET
standalone 2025.164.1 inside the plugin folder, writes `steam_appid.txt` = 480, and sets the one
BepInEx logging option this IL2CPP build needs. No game file is modified or redistributed.
Uninstall: `-Uninstall`.

Check an install (or a folder before installing) without writing anything:

```
powershell -ExecutionPolicy Bypass -File install.ps1 -Verify -GameDir "D:\Games\Sea of Stars"
```

It checks the exe SHA-256 against the pinned build, the Unity version string, BepInEx, the plugin,
the native `steam_api64.dll` and `steam_appid.txt`, and prints `RESULT: PASS` or `RESULT: FAIL`.

## Package (one-file install)

```
powershell -ExecutionPolicy Bypass -File tools/package.ps1                 # out\SeaOfStarsOnline-0.1.0.zip
powershell -ExecutionPolicy Bypass -File tools/package.ps1 -Version 0.2.0
```

The zip contains the Release plugin, the pinned BepInEx zip from `tools\`, `plugin\native\steam_api64.dll`,
`install.ps1`, `Install.cmd`, `Uninstall.cmd`, `Play Host.cmd`, `Play Join.cmd`, `README.txt` and
`KNOWN-ISSUES.md`. The build refuses to package when the SHA-256 pins in `install.ps1` do not match
the files being shipped. A friend extracts the zip and double-clicks `Install.cmd`; it finds
`steamapps\common\Sea of Stars` through Steam or asks for the game folder. The Play shortcuts start
`SeaOfStars.exe` directly (AppID 480 from `steam_appid.txt`), with no lab environment variables.

## Play

1. Both players load the **same save** and stand in the same area.
2. Host: press **F9** (lobby is created; the lobby id is in the log and in
   `BepInEx/config/seaofstars-online/endpoint.txt`).
3. Guest: press **F10**. The lobby id comes from `%TEMP%\seaofstars-online\join.txt` or the clipboard.
4. **F11** leaves the session.

Once both copies are in the same map, each machine binds the peer's character to a co-op slot and
the two players control different party members. `Application.runInBackground` is forced on, so the
session keeps running when the window is not focused.

Environment switches (used by the test harness):

| Variable | Meaning |
|---|---|
| `SOSO_TRANSPORT=mock` | localhost UDP instead of Steam |
| `SOSO_SLOT=1\|2` | mock player slot (fake SteamID 900000000 + slot) |
| `SOSO_HOST=1` | create the lobby at startup |
| `SOSO_JOIN=<id>` | join that lobby at startup |
| `SOSO_PROBE_COOP=1` | log co-op slot reconnaissance once connected |

Log: `BepInEx/config/seaofstars-online/plugin.log`.

## How it is built

See `docs/architecture.md`. Short version: BepInEx 6 IL2CPP plugin; transport behind a small
interface (`SteamTransport` / `MockTransport`); symmetric session (`Hello` with character id and map
hash, 30 Hz `Input`, `Bye`); the game's own co-op slot is filled by `ReInput.players.GetPlayer(1)`
→ `SetPlayer` → `Join` → `AssignCharacter`, and `PlayerInputs` reads for that slot are answered by
Harmony prefixes from the received stream.

Reverse-engineering notes (from `Il2CppDumper`): co-op is `SinglePlayerPlusManager` with one
`SinglePlayerPlusPlayer` per Rewired player; the party is `PlayerPartyManager` with
`SetLeader(CharacterDefinitionId)`; there is no network code anywhere in the assembly.

## Testing

```
powershell -ExecutionPolicy Bypass -File tools/two-client.ps1       # two copies, mock transport
python -I tools/qa-two-client.py --host <host plugin.log> --client <client plugin.log>
```

`two-client.ps1` backs up the owner's saves, then runs two copies **minimized**, with no keyboard
input and no window focus:

- `SOSO_TEST_WINDOW=1` forces a 1024x576 windowed surface (the game's saved state is native
  1920x1080, which looks fullscreen), and the harness re-minimizes both windows for the first seconds;
- `SOSO_LOAD_SLOT=0` presses Continue through `TitleScreen.OnContinue()` from inside the plugin, so
  no key has to be sent to a background window;
- `-ScriptMove` drives a scripted stick as the guest (a test double for a human), and the harness
  keeps both windows minimized throughout.

`qa-two-client.py` then asserts on the logs: both copies in gameplay, same map, different characters,
each machine's co-op slot holds the peer's character, input frames both ways, one join per copy, the
guest body walked under the bot, and the host's copy ends exactly on the guest's body.
`RESULT: PASS|FAIL`.

Last results (2026-11-20, both windows minimized):
- clean run: **19/19 PASS** (guest body -1.55 x, host copy identical);
- 10% loss + 80 ms delay: **19/19 PASS** on the same assertions.

## Credits / licenses

- BepInEx 6 (LGPL-2.1), bundled unmodified.
- `steam_api64.dll` from Steamworks.NET standalone 2025.164.1 (Valve's redistributable Steamworks SDK).
- This plugin's source: MIT. No game files or assets are included.
