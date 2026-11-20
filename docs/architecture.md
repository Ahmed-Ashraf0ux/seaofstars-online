# Architecture

```
BepInEx 6 (IL2CPP)
  └─ SeaOfStarsOnline.dll
       ├─ Tick          injected MonoBehaviour Update (Harmony postfixes as fallback)
       ├─ Session       Hello (character + map) / Input (30 Hz) / Bye
       ├─ GameSync      own character identity, map gate, guest leader swap
       ├─ RemoteSlot    fills a native SinglePlayerPlusPlayer slot with the peer's character
       ├─ InputSync     streams local input out; answers the remote slot's PlayerInputs from it
       └─ Net
            ├─ SteamTransport   lobbies + ISteamNetworkingMessages through the flat C API
            └─ MockTransport    localhost UDP, fake SteamIDs, shared lobby file (lab)
```

The mod never creates, moves or draws a character. The game's own co-op runs both bodies; the mod
only decides **who feeds the second controller**.

## Transport contract

`ITransport` is the only place that knows about Steam or sockets: `Host(lobbyKey)`,
`Join(lobbyId)`, `Poll()`, `Send(peer, channel, reliable, bytes)`, `Members`, `IsOwner`,
`Received(Envelope)`. Session and input layers are transport-agnostic, so the two-client lab run
exercises the same code a real Steam session uses.

### Steam path (Spacewar, AppID 480)

- The real `steam_api64.dll` (Steamworks.NET standalone 2025.164.1, SHA-256 pinned in the
  coop-anything Spacewar playbook) ships inside the plugin folder and is loaded **by absolute path**
  with `LoadLibraryW`. The install's own `steam_api64.dll` may be an emulator with a fake SteamID;
  binding by name would silently use it.
- No SDK headers and no import library: every entry point is a raw function pointer
  (`delegate* unmanaged<...>`) resolved by `GetProcAddress`.
- **Polling, not callbacks.** An IL2CPP Unity game runs its own Steamworks dispatcher on `Update`,
  so a plugin cannot register `CCallback`s without stealing its messages. Therefore:
  `ISteamUtils::IsAPICallCompleted` + `GetAPICallResult` for `CreateLobby` (513) and `JoinLobby`
  (504); `GetNumLobbyMembers` / `GetLobbyMemberByIndex` / `GetLobbyOwner` for membership every 0.5 s;
  `AcceptSessionWithUser` for each lobby member instead of waiting for
  `SteamNetworkingMessagesSessionRequest_t`.
- Message layout per the playbook: on x64 `SteamNetworkingMessage_t` has `data` at 0, `size` at 8 and
  the sender `SteamNetworkingIdentity` at 16; the id comes from
  `SteamNetworkingIdentity_GetSteamID64`, never from the raw identity bytes. Every message is
  released with `SteamNetworkingMessage_t_Release`.
- Send buffers raised to 32 MB; sends use `NoNagle`, reliable uses the Reliable flag, input on
  channel 0 and control/keep-alive on channel 1. A reliable send that hits the buffer limit is
  re-queued and retried.
- Only lobby members are accepted: a datagram from an unknown SteamID is dropped after one
  membership refresh.

### Lab path (mock)

Same interface, no Steam account needed: fake SteamIDs `900000000 + slot`, a UDP socket per slot on
127.0.0.1, a lobby file both copies share (`%TEMP%\seaofstars-online\lobby-<id>.txt`) that lists
members and ports, and duplicate suppression by sequence number. "Reliable" is sent three times,
which is enough for idempotent Hello/Bye. Like Steam, traffic from an ID that is not in the lobby is
dropped. `Join` waits for the lobby file when the two copies start within a second of each other.

## Session

Symmetric; the lobby owner is simply "host".

| Message | Content | Rate |
|---|---|---|
| `Hello` (control, reliable) | protocol, name, owned character id, map hash + name | 1 s until connected, then 2 s |
| `Input` (data, unreliable) | axes x/y, held buttons, pressed-this-frame buttons | 30 Hz |
| `Bye` (control, reliable) | leave | on exit |

A peer silent for 8 s is dropped. Map hashes gate the co-op binding: while the two copies are on
different maps the peer's slot is not filled, because a character cannot be handed over across maps.

## Character ownership

The game already models "one human per party character", so the mod reuses it:

1. Host keeps the leader (e.g. `ZALE`).
2. The guest, once it has seen the host's character id, calls
   `PlayerPartyManager.SetLeader(CharacterDefinitionId)` to take another party member (e.g.
   `VALERE`), so both machines start from the same save without driving the same body.
3. Each machine reports its own character id in `Hello`. The peer's id is the character this machine
   must hand to the remote slot.

## The remote co-op slot

`RemoteSlot` does what a second controller would do, without hardware:

```
ReInput.players.GetPlayer(1)              // the slot's Rewired player (Player1 exists by default)
slot.SetPlayer(rewired)                   // no-op when the slot already has it
slot.Join()                               // slot becomes active immediately
slot.UnassignCharacter()                  // Join assigns a default character on a later frame
slot.AssignCharacter(peerCharacter)       // the body the peer plays
slot.EnterPlayableState(true)             // otherwise it stays a follower: no movement input
```

Observed on build 2.0.58728: `Join()` sets `Playing=true` and `Index=1` synchronously but
`AssignedCharacter` is still null; a frame or two later the game assigns a character of its own
choice (in the probe, `GARL`). Hence the explicit unassign/assign. `EnterPlayableState(true)` is
mandatory as well: without it the body stays in `FollowerCopyTargetState` and the game never reads
movement input for it, even though every input call the mod makes arrives. A slot is joined once
(`joins=1` in the status line); if the game drops it on a map change, the next tick re-binds.

## Headless test load

`SOSO_LOAD_SLOT=<n>` makes the plugin call `TitleScreen.OnContinue()` as soon as the title screen
exists. That is the same entry point the Continue button uses, so lab copies reach gameplay with the
window minimized and no keyboard focus. `SOSO_TEST_WINDOW=1` forces a 1024x576 windowed surface first,
because the game's saved screen state is native 1920x1080 and fills the screen.

## Input override

The override lives at the controller source: `Rewired.Player.GetAxis/GetButton/GetButtonDown/
GetButtonUp` (both the `string` and the `int` action overloads, with ids resolved through
`ReInput.mapping.GetAction`) answer for the remote player id, plus `PlayerInputs` category methods
for the game-level reads. Patching only `PlayerInputs` was not enough: the character controller
reads Rewired directly on some paths, so the body accepted the value and never moved. The remote
slot is deliberately given a Rewired player id different from the local human's; with the same id the
two overrides mask each other.

Movement reads `Rewired.Player.GetAxis(int)` on this build (the `string` overloads and
`GetXZDirectionalInput` counters stayed at zero), which is why the id-based patches matter.


`InputSync` streams the local player's own input, read through the game's own mapping
(`PlayerInputs.GetHorizontalInput()` etc., so remapped controls keep working) at 30 Hz: two axes plus
a button mask. Press edges (`interact down`, `cancel down`, menu, directional taps) are sent
separately and **latched on the receiver until consumed**, so a 30 Hz stream cannot swallow a
single-frame tap.

On the receiving machine, Harmony prefixes on `PlayerInputs` answer from the last frame when
`__instance` is the remote slot's input object (compared by native pointer):

| Read | Source |
|---|---|
| `GetDirectionalInput`, `GetHorizontalInput`, `GetVerticalInput`, `GetMovementInputLength` | remote axes |
| `GetInteract`, `GetHighFive`, `GetCancel`, `GetDeployParty`, `GetInputModifier` | remote held buttons |
| `GetInteractDown`, `GetCancelDown`, `GetGameMenuDown`, `GetUpDown`/`DownDown`/`LeftDown`/`RightDown` | latched edges |

Combat timing input (`GetAdvanceTime`, `GetRewindTime`) is not overridden yet: a remote player cannot
yet hit timed attack/block windows. That is the next input-layer task.

## Game access

Everything is read through the interop assemblies BepInEx generates from `GameAssembly.dll`:
`Manager<PlayerPartyManager>.Instance.Leader`, `PlayerPartyCharacter.Transform`,
`playerSpriteRenderer`, `playerInputs`, `characterDefinitionId.characterId`,
`SceneManager.GetActiveScene().name`, `Manager<SinglePlayerPlusManager>.Instance.allPlayers`.

`Application.runInBackground = true` is set at load: Unity otherwise stops calling `Update` when the
window loses focus, which froze one copy during the first two-client run.

## Not done yet

Enemies and encounters, combat authority, dialogue and story flags, chests/levers, items and
currency, map transitions, late join and save transfer. Each copy currently simulates its own world;
input replication keeps the two player bodies together, not the world around them.
