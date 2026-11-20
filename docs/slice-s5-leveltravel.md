# S5 — map transitions: implementation

Status: **implemented, not yet proven in a two-client run**. The game was not launched, no save
under `D:\Games\Sea of Stars` or `%USERPROFILE%\AppData\LocalLow` was opened, and nothing was
committed. New files: `src/SeaOfStarsOnline/LevelTravel.cs`, `tools/LevelTravel.Tests/`, this
document. Edited: `Session.cs` (one dispatch branch), `Tick.cs` (one tick call), `Plugin.cs` (one
reset call).

This is the implementation of `docs/slice-s5-transitions.md` for **map transitions only**. Save
transfer (`SaveTransfer.cs`, message ids 56–58) is a separate worker's file and is not touched here.

Target: Sea of Stars **2.0.58728** (Unity 2021.3.25f1, IL2CPP), the build the repo is pinned to.

---

## 1. What shipped

| Piece | Where |
|---|---|
| Wire encoding (52–55), validation, commit ledger, ready tracker | `LevelTravelWire` (pure, `SOSO_TESTS`-clean) |
| Capture, commit emission, apply, suppression, request/reject | `LevelTravel` |
| Harmony hooks | `TravelDoorPatch`, `TravelSwitchPatch`, `TravelLoadPatch`, `TravelInLevelPatch`, `TravelLevelInitializedPatch` (all nested in `LevelTravel.cs`) |
| Unit tests | `tools/LevelTravel.Tests` (35 assertions, exit code 0 on pass) |

Decisions taken as given: host-authoritative, level identity = `LevelReference.levelDefinitionGuid`
+ `LevelEntranceIdReference.guid`, doors are press-to-use `Teleporter`s, in-level teleports
deferred, native door-wait behaviour kept.

## 2. Wire layout (control channel 1, reliable, `'S'` + protocol 2 + type)

`LevelTravelWire.Handles(type) => type >= 52 && type <= 55`. 56–58 stay with `SaveTransfer`.

### 52 `MsgTravelCommit` — host → peers

```
u32 commitSeq
u32 hostSceneHash          // Session.HashScene(active scene) at commit; debug only
u8  kind                   // 0 full load, 1 additive switch, 2 in-level
u8  flags                  // bit0 hasEntrance, bit1 hasSpawn, bit2 isBoat,
                           // bit3 warpParty, bit4 switchArgWasFalse
u16 levelGuidLen;  bytes levelGuid       // LevelReference.levelDefinitionGuid
u16 entranceLen;   bytes entranceGuid    // LevelEntranceIdReference.guid
u16 sceneNameLen;  bytes sceneName       // logs only
i32 savepointId            // ESavepointId; 0 = NONE
f32 sx, sy, sz             // spawn position
i32 orientation            // LevelEntrance.playerOrientation / params.playerOrientation
```

**Bit 4 is an addition to the contract's §4.1 flag list.** §6.2 requires the peer to pass the host's
captured third `ChangeCurrentLevel` argument, but §4.1 allocates no field for it. The bit is
`switchArg == false`, so an absent bit means `true` — the safe default for a door that shows a
transition. Receiver rules (contract §4.1) are enforced in `LevelTravelWire.Validate`: kind ≤ 2,
strings ≤ 512 bytes, non-empty level guid for kinds 0/1, entrance required for kind 1, spawn required
and level guid forbidden for kind 2, body ≤ 2 KiB.

### 53 `MsgTravelReady` — peer → host

```
u32 commitSeq
u8  status                 // 0 ok, 1 load failed, 2 timeout, 3 wrong level, 4 wrong spawn
u32 peerSceneHash
u16 levelGuidLen; bytes levelGuid        // measured LevelManager.CurrentLevel after apply
f32 x, y, z                // leader position after spawn
i32 orientation            // the committed spawn orientation (see §5)
u16 detailLen; bytes detail              // ≤ 240 bytes, truncated on write
```

### 54 `MsgTravelRequest` — peer → host

```
u32 requestSeq
u8  kind
u16 levelGuidLen; bytes levelGuid
u16 entranceLen;  bytes entranceGuid
u32 peerSceneHash
f32 x, y, z
```

### 55 `MsgTravelReject` — host → peer

```
u32 requestSeq
u8  reason                 // 0 not in that scene, 1 unknown level/entrance, 2 busy, 3 not host
u16 textLen; bytes text    // ≤ 240 bytes
```

Guids are normalised (trim + lowercase) on both sides, and door matching uses
`LevelTravelWire.SameId`, so a case difference can never make two ids that name the same door look
different.

## 3. Capture (host)

Nothing is sent from inside a game callback; the hooks only record, and `Tick` emits after the
host's own transition has actually completed.

| Patch | Role | Behaviour |
|---|---|---|
| `LevelLoadingZone.Teleport` prefix | host | `CaptureDoor`: kind = `AdditiveLevelLoaderController.IsLevelLoaded(zone.level) ? switch : load` (a switch with no entrance is downgraded to a load, because a switch is applied by entrance); spawn = `LevelManager.GetLevelEntrance(id).transform.position` + `playerOrientation`, else the leader position. Ignored when a capture is already armed. |
| `AdditiveLevelLoaderController.ChangeCurrentLevel` prefix | host | `CaptureSwitch` with the original third argument (`__2`) |
| `LevelManager.LoadLevel(LevelLoading)` prefix | host | `CaptureLoad`: level + `GameplayLevelInitializerParams` (entrance, `spawnPositionSet`/`spawnPosition`, `playerOrientation`, `SavepointId`). The door capture wins when both fire for one transition. |
| `GameplayLevelInitializer.FinishLevelInitialization` postfix | both | serial counter only |

`LevelTravel.Tick` (host): move the capture to the pending slot, wait for the landing signal
(`FinishLevelInitialization` ran, or the loading/switch flag went busy → idle), then

1. replace the armed level guid with the level the host **actually** landed on (logged
   `travel: host landed level=<actual> want=<armed>` when they differ),
2. fill the spawn from the leader position when the capture has none,
3. `commitSeq++`, send to every connected peer, arm a 30 s `ReadyTracker` entry per peer,
4. log `travel: landed …` and `travel: commit …`.

A pending commit that never lands is dropped after 60 s with
`travel: host load cancelled level=…`. Expired ready entries log
`travel: ready timeout seq=… peer=… waited=…`; a peer that disconnects is forgotten silently.

## 4. Apply (guest)

Deduplicate with `CommitLedger` (equal seq = duplicate, older = stale), then:

- `kind 0` — build the same `LevelLoading` struct the game builds for a Continue
  (`TitleSequenceManager.PrepareLoadingSaveFile`) with `GameplayLevelInitializerParams` carrying the
  entrance, spawn and orientation, and call `LevelManager.LoadLevel`.
- `kind 1` — `AdditiveLevelLoaderController.ChangeCurrentLevel(new LevelReference(level),
  new LevelEntranceIdReference(entrance), switchArg)`; no `LoadLevel`, no `Empty` scene.
- `kind 2` — **deferred**: logs `travel: deferred kind=inlevel seq=… pos=…` and answers Ready with
  status 1.

Landing is detected by three independent signals (measured level equals the committed level, the
busy flag fell, or `FinishLevelInitialization` ran). The Ready is sent after
`FinishLevelInitialization` (5 s grace), which is when the game has positioned the party; a 2 s
settle window lets `LevelManager.CurrentLevel` publish the new level before a mismatch is called a
failure (the initializer can run a frame before the manager catches up). Then:
`UpdateCheckpointData(savepointId, spawn, orientation)` only when the commit carried a savepoint id;
a spawn further than 1.5 m logs `travel: spawn mismatch seq=… d=…` and only warps when the commit set
`warpParty` **and** `SOSO_TRAVEL_WARP=1` on this machine; Ready + `travel: apply …` + `travel: landed
…`.

## 5. Suppression (guest)

`CanSuppress()` = not host, not applying a commit, connected, **the host reports the same scene**,
and **this client is already in a gameplay level**. The last two gates are deliberate additions to
contract §6.3:

- the scene gate matches how S4 gates suppression — a guest alone in another map keeps playing;
- the gameplay gate keeps the mod from cancelling the very load (`TitleScreen.OnContinue`) that puts
  a lab guest into the world while it is connected to a host. Without it the two-client harness
  would never leave the title screen on the guest.

Both the gameplay gate and the title-screen allowlist need `LevelReference.TitleScreen`'s guid. It is
read once and cached; if it cannot be read, suppression is skipped entirely (fail open) rather than
risking a guest that can never leave a map.

| Patch | Suppressed on a guest | Log |
|---|---|---|
| `LevelLoadingZone.Teleport` | yes, and queues `MsgTravelRequest` | `travel: suppressed door level=… entrance=… kind=… request=queued suppressed=true` |
| `AdditiveLevelLoaderController.ChangeCurrentLevel` | yes, queues a request | `travel: suppressed switch level=… entrance=… …` |
| `LevelManager.LoadLevel` | yes, except `LevelReference.TitleScreen` | `travel: suppressed load level=… origin=gameplay …` |
| `InLevelTeleporter.Teleport` | yes (kind 2 is deferred) | `travel: suppressed teleport pos=(x,y,z) …` |

Suppression logs are rate-limited per id to one per second; the tick's `suppressed=` counters are
monotonic, so QA can assert "at least one suppression for the door the bot used" without counting
duplicates.

## 6. Guest → host door request

A suppressed door (or switch) queues one request (same level+entrance does not re-arm). `Tick` sends
it to the peer whose `PeerInfo.Index == 0`. The host validates, in order: same scene hash; not
already transitioning (the same level+entrance is treated as "already running", anything else is
`busy`); a local `LevelLoadingZone` whose level **and** entrance match (`FindZone`, inactive objects
included). It then calls that zone's `Teleport()` itself — the host's world really changes and the
normal capture produces the commit. Refusals log both `travel: reject out …` and, on the guest,
`travel: reject seq=… reason=… text='…'`.

## 7. Log contract (prefix `travel:`)

```
travel: attached role=host|peer
travel: scene '<old>' -> '<new>' (hash=<n>)
travel: host transition kind=… level=… entrance=… scene='…'
travel: host landed level=<actual> want=<armed>          // only on a mismatch
travel: host load cancelled level=… waited=…
travel: landed level=… scene='…' party=(x,y,z) dir=n       // host and guest
travel: commit seq=… kind=… level=… entrance=… spawn=(x,y,z) dir=n peers=… suppressed=…
travel: commit in seq=… kind=… level=… entrance=… spawn=(x,y,z) dir=n
travel: apply seq=… kind=… level=… scene='…' party=(x,y,z) dt=… status=… suppressed=…
travel: landed wrong level=… want=… scene='…'
travel: deferred kind=inlevel seq=… pos=(x,y,z)
travel: duplicate commit seq=…
travel: dropped reason=nonhost|stale|applying|invalid|not-attached seq=…
travel: suppressed door level=… entrance=… kind=… request=queued suppressed=true
travel: suppressed switch level=… entrance=… …
travel: suppressed load level=… origin=gameplay …
travel: suppressed teleport pos=(x,y,z) …
travel: request seq=… kind=… level=… entrance=… scene=<hash>
travel: request run seq=… level=… entrance=… peer=…
travel: request already running seq=… level=… peer=…
travel: reject out seq=… reason=… text='…' peer=…
travel: reject seq=… reason=… text='…' peer=…
travel: ready seq=… peer=… status=… level=… scene=… party=(x,y,z) dir=n dt=… detail='…'
travel: ready timeout seq=… peer=… waited=…
travel: spawn mismatch seq=… d=…
travel: warp seq=… from=(x,y,z) to=(x,y,z) d=…
travel: status role=… seq=<commit>:<applied> commits=… applies=… requests=… ready=… rejects=…
               suppressed=… dropped=… applying=… pending=… diff=… scene='…'
```

`travel: status` every 5 s, no per-frame logging.

## 8. Tests

`tools/LevelTravel.Tests` compiles `LevelTravel.cs` with `SOSO_TESTS` and exercises the pure half:
message id ownership, guid normalisation and door matching, commit/ready/request/reject round-trips,
every validation rule, the 2 KiB and 240-byte caps, seq ordering across a uint wrap, the commit
ledger (apply / duplicate / stale / reset) and the ready tracker (dt, double ready, 30 s expiry,
forget).

```powershell
& "D:/New folder (2)/popcoop/tools/dotnet/dotnet.exe" run --project tools/LevelTravel.Tests -c Release
# PASS 35/35
```

## 9. What the two-client run must still prove

Nothing below is verified from files; each line is the observable that decides it.

1. **The patches bind.** `harmony PatchAll ok` with no `travel: … patch failed` line, and a door
   press on the host produces `travel: host transition` then `travel: commit`.
2. **The lab has a reachable door.** `SOSO_DUMP_DOORS=1` must list a `LevelLoadingZone`; if the
   pocket has none, assertion A cannot run (contract §10.4).
3. **`Ready` arrives.** `travel: ready … status=0` on the host per commit, within 30 s, both clients
   with the same `level=` guid.
4. **Spawn equality.** `travel: landed … party=` within 1.5 m on every axis, `dir=` equal.
5. **No double load.** Exactly one `travel: apply seq=…` per `commitSeq` on the guest, ≥ 1
   `travel: suppressed` line for the door the bot walked through, and no second `travel: landed`
   inside 5 s.
6. **`kind` is right.** In the lab the door should capture `kind=switch` (`IsLevelLoaded` true); a
   `kind=load` means the level was not resident and the `Empty`-scene path ran instead.
7. **`transitionScreenParams` can stay null.** `[INFERENCE]` from §2.2: the interop does not type
   `LoadingScreenParams` as `IViewParams`, so the guest's `LevelLoading` leaves the params null. If
   the guest's apply throws inside `ShowTransitionScreen`, the fix is to construct the params object
   reflectively; the log line to look for is `travel: apply failed seq=… error=…`.
8. **The host's own world changes on a request.** A guest-initiated door must produce
   `travel: request run` on the host and then a normal `travel: commit`; a `travel: reject … reason=busy`
   there means the host had already started the same transition from the guest body's replicated
   input (expected, and harmless).
9. **Door waits still work.** A host blocked at a door by a guest who is not there is native
   behaviour (decision 7) and must not be "fixed" by the mod.
10. **In-level teleporters diverge by design.** A guest that steps on one logs
    `travel: suppressed teleport` and stays; that is S5b's gap, not a regression to patch here.
11. **Return to title still works on a guest.** The `TitleScreen` allowlist must let
    `travel: suppressed load` be absent for a game-over/pause-menu return.

## 10. Not in this change

- `SaveTransfer.cs` (ids 56–58).
- `kind 2` apply (in-level teleports), boats/diving, world-map streaming, crypt elevators,
  `YeetTransitionController` — all still contract §10.6; only `InLevelTeleporter` is suppressed.
- Any change to `GameSync.cs`, `InputSync.cs`, `RewiredInput.cs`, `EncounterSync.cs`,
  `ActorSync.cs`, `StorySync.cs`, `BattleEntry.cs`, `ScriptedInput.cs`, `Scripted/`.
