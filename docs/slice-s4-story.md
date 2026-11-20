# S4 — story by effects: implementation contract

Status: **contract / read-only recon**. No game launch, no `src/` edits. This document is the
input for the S4 implementer; the only new production file is
`src/SeaOfStarsOnline/StorySync.cs`.

Target: Sea of Stars build **2.0.58728** (Unity 2021.3.25f1, IL2CPP), the build the repo is pinned
to. All type and member names below were read from the generated interop assemblies in
`D:\sos-game\BepInEx\interop` (`Assembly-CSharp.dll`, `Sabotage.Graph.dll`,
`Sabotage.Blackboard.dll`) with Cecil. Native method bodies are not inspectable from the interop
stubs; statements about their semantics are tagged **[INFERENCE]** and must be proven by the
acceptance run, not assumed.

## 1. What S4 owns

Host-authoritative story state and story presentation:

- GPI state (`GPIStateManager`): chest/lever/puzzle/story-object state saved through
  `IGPIStateOwner`.
- Blackboard flags (`Sabotage.Blackboard.BlackboardManager`): bool/int quest flags.
- Dialogue presentation (`NewDialogManager` / `NewDialogBox`): show, next line, close, choice.
- Suppression of guest-side story interactions so one event does not happen twice.

Not S4: encounters/combat (S2), enemy/NPC transforms and animation (S3), map transitions and save
transfer (S5), inventory/currency contents, cutscene cameras, and full graph replay.

## 2. Verified game surface

Conventions in the tables: `Dictionary`, `List`, and `object` are the IL2CPP interop collections
`Il2CppSystem.Collections.Generic.Dictionary<…>`, `Il2CppSystem.Collections.Generic.List<…>`, and
`Il2CppSystem.Object`, not BCL types. Construct them as Il2Cpp collections; passing a
`System.Collections.Generic.List` to an interop method will not bind.

### 2.1 Interaction

| Type | Members S4 uses |
|---|---|
| `InteractiveObject` | `TriggerInteraction(InteractiveObjectUser)` (private), `OnInteract(InteractiveObjectUser)`, `OnInteractionDone()`, `CurrentUser`, `CanInteract`, `coopInteractionHandler`, `allowAdditionalPlayers` |
| `InteractiveObjectUser` | `PlayerInputs`, `characterDefinitionId`, `interactiveObjectInUse` |
| `CoopInteractionHandler` | `OnUserInteraction(InteractiveObjectUser)`, `OnAllUsersInteracting()`, `InteractionObject`, `UsersInteracting`, `IsCoopInteraction()` |
| `PlayerInteractionTrigger` | `OnInteract`, `onPlayerInteraction`, `canInteractConditions` |
| `LootTrigger` / `Chest` | `OnInteract`, `OnLootSuccess`, `OnLootFailed`, `OnInteractionDone`, `isLooted`, `saveOpenState`, `uniqueID` (`Chest`), `chestVisual`, `animator` |
| `Lever` | `OnInteract`, `OnInteractionDone`, `UseLever`, `ForceState(bool)`, `LoadToggleState(bool)`, `LoadLockState(LockState)`, `toggledOn`, `lockState`, `allowGPISaving` |
| `MultiKeyLock`, `PressurePlate`, `Savepoint`, `BoatDock`, `DivingZone`, `CookingInteractiveObject`, `FishingPanel`, `FishingTrigger` | present; S4 treats only the story subset as host-authoritative (see §6) |

`InteractiveObject` subtypes that exist in this build and matter for suppression:
`LootTrigger` → `Chest`; `PlayerInteractiveObject` → `Lever`; `PlayerInteractionTrigger` →
`PocketDroneActivator`, `WheelsTableInteractionTrigger`, `ZenithDiplomaStand`,
`LostWoods*InterestPoint`, `CryptMemorialTrigger`; plus `MultiKeyLock`.

### 2.2 Persistent state

| Type | Members S4 uses |
|---|---|
| `GPIStateManager : Manager<GPIStateManager>` | `UpdateState(string gpiId, Dictionary<string, object>)`, `GetState(string gpiId)`, `GetGPIStateSaveDatas()`, `SetGPIStateSaveDatas(string)`, `gpiStateSaveDatas` |
| `GPIStateSaveData` | `gpiState` (`Dictionary<string, object>`) |
| `GPIState` | `UniqueID` (`UniqueID`), `uniqueId`, `LoadGPIState(bool triggerEvent)`, `SaveGPIState()`, `gpiStateOwner` |
| `IGPIStateOwner` | `InitializeGPIState`, `OnSaveGPIState`, `OnLoadGPIState` (all with `ref Dictionary<string, object>`) |
| `GPIStateExtensions` | `SaveGPIState(IGPIStateOwner)` |
| `UniqueID` | `guid` (string) |
| `BlackboardManager : Manager<BlackboardManager>` | `SetBlackboardValue(string guid, int value)`, `SetBlackboardValue(BlackboardVariable, int)`, `GetBlackboardValue(BlackboardVariable)`, `blackboardValues` (`Dictionary<string,int>`) |
| `BlackboardVariable : ScriptableObjectWithId` | `type` (`BlackboardVariableType`: `Bool`, `Int`), `variableDefaultValue` |

The roadmap's "`BlackboardVariable`-backed flags" are real, but the values do **not** live on the
`ScriptableObject`: `ProgressionManager.garlIsDead` is a `Sabotage.Blackboard.BlackboardVariable`,
while the mutable store is `BlackboardManager.blackboardValues` keyed by the variable's `guid`.
Replicating the asset is wrong; replicate the manager map.

`ProgressionSaveData.openedChests` (`List<string>`) also exists, but it is save-side data used by
map-completion UI (`MapLocationRegionManager.GetChestInfos`); it is not the live chest state. The
live state is `LootTrigger`/GPI, which is what S4 replicates. Do not append to `openedChests` on
peers as a substitute for applying GPI state.

### 2.3 Dialogue

| Type | Members S4 uses |
|---|---|
| `NewDialogManager : Manager<NewDialogManager>` | `ShowDialog(int, DialogBoxData, DialogBoxSettings, IDialogCharacter, List<DialogTokenReplaceData>)`, the `NewDialogBox` overload, `CloseDialog(int)`, `IsDialogBoxOpened(int)`, `GetDialogBoxById(int)` |
| `NewDialogBox : View` | `DialogBoxId`, `DialogBoxData`, `CurrentCharacterDefinitionId`, `PlayDialog(...)`, `CloseDialogBox()`, `SelectChoice(int)`, `HasChoice`, `ChoiceCount` |
| `DialogBoxData : ScriptableObject` | `uniqueId` (string), `index`, `characterDefinitionId`, `dialogChoices`, `ContainsChoice()` |
| `DialogBoxSettings` (struct) | `Default` static property |
| `DialogTokenReplaceData` (struct) | `token`, `newString` |
| `PlayDialogNode` | `dialogBoxData` (`GraphVariable<DialogBoxData>`), `dialogBoxId`, `dialogBox`, `dialogCompleted`, `requestClose`, `OnDialogCompleted`, `OnDialogClosed` |

`DialogBoxData.uniqueId` is the only stable line identity across machines; do not send the asset
reference or the Unity instance id.

### 2.4 Recon observation that affects the test plan

The saved session used by the lab is `Mooncradle_Art`. The 2026-11-20 plugin log shows the actor
scan found exactly one **active** interactable there:
`kind=Interactable label='PlayerInteractionTrigger'`. No active chest or lever was discovered.
(Inactive objects are not enumerated by `FindObjectsOfType`, so this does not prove the map contains
none.) A chest/lever acceptance run needs a save/map where one is active, or an approved debug
entry; see §9 decision 1. Do not claim a chest test from the current Mooncradle log.

## 3. Authority model

### 3.1 One authority

- The lobby owner (`session.Transport.IsOwner`, or `LocalPlayerIndex == 0`) is the **story
  authority**.
- Only the host mutates GPI/blackboard state and runs story interactions.
- A guest never executes `InteractiveObject.TriggerInteraction` for a story object while
  connected to a host. It still sends its input; the host's native co-op copy of the guest body
  receives that input through the existing `InputSync` path and performs the interaction there.
  This is the same mechanism that already drives the guest body; no interaction-request message is
  needed. Dependency: this requires S1's per-peer input/slot routing; with the pre-S1 single-remote
  path only the first peer's interact reliably reaches the host.
- Guests receive effects from the host only. An effect from a peer whose `PeerInfo.Index != 0` is
  dropped (`story: dropped reason=nonhost`).

### 3.2 Effects, not scripts

Two effect classes:

1. **State effects** (persistent): the host's GPI save blob plus the blackboard map. They are
   snapshots, not deltas of intent. Applying them does not run graph nodes, interaction callbacks,
   loot rolls, or dialogue scripts.
2. **Presentation effects** (transient): the dialogue show/line/close/choice commands. Applying
   them only updates the dialog UI; it does not advance a graph.

A guest's own story graphs may therefore stop or wait forever. That is accepted by this contract:
the guest is not a second simulation. It must not be "fixed" by replaying cutscene graphs.

### 3.3 Ordering and idempotence

- Host owns two independent monotonic counters: `snapshotSeq` and `effectSeq` (both `uint`, wrap
  tolerated by versioned snapshots; do not compare with `<` across a wrap in practice).
- Snapshot application is idempotent per `(seq, wireHash)`: apply only when `seq > appliedSeq` and
  the reassembled payload hash matches. Re-sending the same snapshot is a no-op.
- Dialogue effects are idempotent per `(hostBoxId, op, effectSeq)`. A peer keeps the last
  `effectSeq` per host box and drops duplicates/older lines.
- Applying any host effect sets `_applyingRemote = true` for the whole native call, and every
  capture hook returns immediately while it is set. This prevents echo loops and duplicate
  broadcasts.

## 4. Wire contract

Frames remain `'S'`, `Session.ProtocolVersion` (2), `type`, body. **Do not bump
`ProtocolVersion`.** Unknown types are already ignored by older builds. All S4 messages use the
existing **control channel 1, reliable**. `Session.Frame` is private; build the 3-byte header in
`StorySync` exactly as `ActorSync` does.

| Type | Name | Direction | Purpose |
|---|---|---|---|
| 48 | `MsgStorySnapshot` | host → peers | chunk of a GPI + blackboard snapshot |
| 49 | `MsgStoryDialog` | host → peers | show / line / close / choice |
| 50 | `MsgStoryRequest` | peer → host | ask for a snapshot after join or scene change |
| 51 | `MsgStoryLoot` | host → peers | mirrored loot grant (owner decision: the peer's character receives the same items) |
| 52–58 | S5 | — | claimed by `docs/slice-s5-transitions.md`, not by S4 |

Dispatcher: `StorySync.Handles(type)` is `type >= 48 && type <= 51` (51 added for mirrored loot after this contract was written). `Session.OnEnvelope` calls
`StorySync.TryHandle(type, r, envelope.Peer)`.

### 4.1 Snapshot message (48)

Header, 32 bytes:

```
u32 snapshotSeq
u32 sceneHash
u64 wireHash        // FNV-1a 64 over the complete payload
u64 stateHash       // host canonical GPI+blackboard hash (§7)
u32 totalBytes
u16 part            // 0-based
u16 parts           // 1-based total
bytes payloadChunk  // at most 59868 bytes
```

`MaxFrameBody = 59900` (mock datagram cap 60000 minus the 3-byte session frame), so
`chunkSize = 59900 - 32 = 59868`, `parts = ceil(totalBytes / chunkSize)`. A single-part snapshot is
the normal case.

Payload:

```
u32 gpiLen
bytes gpiSave        // UTF-8 ASCII, exactly GPIStateManager.GetGPIStateSaveDatas()
u16 blackboardCount
repeat blackboardCount:
  u16 keyLen
  bytes key          // UTF-8, BlackboardVariable guid
  i32 value
```

The blackboard list is sorted by key before encoding so the payload is deterministic. The GPI
string is opaque (the game's serializer currently emits base64): the host and peer do not
parse it on the wire path; verification uses the canonical hash in §7. Do not assume it is stable
JSON and do not decode/re-encode it.

Peer reassembly:

- Buffer per `snapshotSeq`; reject mixed `totalBytes/wireHash` for the same seq.
- Fail and log if any part is missing after 10 s or `parts > 4096`.
- Verify `wireHash` and exact `totalBytes` before applying.
- `wireHash` is FNV-1a 64 over the payload only (not the header).

### 4.2 Dialogue message (49)

```
u32 effectSeq
u32 sceneHash
u8  op              // 0 show, 1 line, 2 close, 3 choice
u8  flags           // bit0 hasData, bit1 hasChar, bit2 hasTokens
u32 hostBoxId
i32 choiceIndex
u16 dataLen;  bytes dataUniqueId   // DialogBoxData.uniqueId
u16 charLen;  bytes charId         // CharacterDefinitionId.characterId
u16 tokenCount
repeat tokenCount:
  u16 tokenLen; bytes token
  u16 valueLen; bytes newString
```

Strings are UTF-8; reject lengths over 4096. `op=2` (close) ignores data/tokens. `op=3` uses
`choiceIndex` only.

### 4.3 Request message (50)

```
u32 sceneHash
u32 knownSnapshotSeq
```

Host replies with a snapshot to that peer (same chunking). A guest sends this on first connect and
on every scene-name change.

## 5. Host capture rules

All patches live in `StorySync.cs` as nested Harmony patch classes. Every callback is wrapped in
`try/catch` and rate-limits its own errors; a story failure must never break the game tick.

### 5.1 State

| Patch | When | Action |
|---|---|---|
| `GPIStateManager.UpdateState(string, Dictionary)` postfix | after any game write | `_gpiDirty = true`; log `story: gpi changed id='…'` at most once per id per 2 s |
| `GPIState.SaveGPIState()` postfix | after a GPI owner saves | `_gpiDirty = true` |
| `InteractiveObject.OnInteractionDone()` postfix | end of any interaction | if host: find `GPIState` on the object; if present and `gpiStateOwner != null`, call `GPIStateExtensions.SaveGPIState(gpiStateOwner)`; otherwise, if the object itself casts to `IGPIStateOwner`, call `GPIStateExtensions.SaveGPIState(owner)` (**[INFERENCE]**: forces chest/lever state into the manager even when the game would defer it to a savepoint); `_gpiDirty = true`; log `story: interaction done obj=<Type>:<key> user='<char>'` |
| `BlackboardManager.SetBlackboardValue(string, int)` postfix | after any flag write | `_bbDirty = true`; log at most once per key per 2 s |

`OnInteractionDone` is virtual and both `LootTrigger` and `Lever` override it. Patch the
`InteractiveObject` base **and** the `LootTrigger` and `Lever` overrides; a base patch alone does
not intercept virtual dispatch to an override. `Chest` inherits the `LootTrigger` override.
`TriggerInteraction` is private and non-virtual, so the single prefix on `InteractiveObject` is
enough for suppression.

Tick (host), at most 5 Hz:

1. If neither dirty and the 5 s heartbeat is not due, return.
2. `gpi = Manager<GPIStateManager>.Instance.GetGPIStateSaveDatas()`; read the blackboard map.
3. Compute the canonical state hash (§7). If it equals `_lastCanonicalHash` and this is a
   heartbeat, still send (recovery), but log `story: snapshot resend`.
4. Build the payload, chunk it, send to every connected peer. Increment `snapshotSeq`.
5. After building the payload (so the values are post-interaction, not mid-callback), scan
   `Chest`/`LootTrigger` and `Lever` and log `story: chest id=<guid> looted=<bool>` /
   `story: lever id=<guid> on=<bool> lock=<state>` on the host. Peers log the same lines after
   applying the snapshot.
6. Clear the dirty flags only after building the payload.

On a new connected peer (track `PeerInfo.Id` + `Connected`) and on every `MsgStoryRequest`, force
one snapshot even if clean.

### 5.2 Dialogue

Patch both `NewDialogManager.ShowDialog` overloads (prefix sets `_inShowDialog`, postfix captures
`__result` and clears it), plus `NewDialogBox.PlayDialog`, `NewDialogBox.CloseDialogBox`,
`NewDialogBox.SelectChoice(int)`, and `NewDialogManager.CloseDialog(int)`. Capture only when
`_isHost && !_applyingRemote`.

- `show`: `hostBoxId = __result.DialogBoxId`, `data = __result.DialogBoxData?.uniqueId`,
  `char = __result.CurrentCharacterDefinitionId.characterId`, tokens copied from the argument.
  `ShowDialog` calls `PlayDialog` internally for the first line; the `PlayDialog` hook must ignore
  calls while `_inShowDialog` is set, so the first line is carried by `show` exactly once. Clear
  `_inShowDialog` in a Harmony **finalizer** as well as the postfix, so an exception cannot wedge
  the flag.
- `line`: same identity from `__instance`; each captured line takes the next `effectSeq` when the
  effect queue is flushed (there is no separate ordinal on the wire).
- `close`: capture `__instance.DialogBoxId` in a **prefix** (the box may be pooled in the
  postfix), enqueue close once per box. `NewDialogManager.CloseDialog` and
  `NewDialogBox.CloseDialogBox` can both fire for one close; coalesce by box id until a new
  `show` for that id.
- `choice`: `__instance.DialogBoxId`, `index`.
- Skip empty `uniqueId` (system dialogs) and log once per unique id: `story: dialog ignored
  system`.
- Coalesce consecutive identical `(op, hostBoxId, data, token hash)`; do not emit duplicates.
- Flush one message per effect in Tick; do not send from inside the game callback.

## 6. Peer apply and suppression

### 6.1 Snapshot

1. Reassemble and verify (§4.1).
2. Compute the local canonical hash. If `seq <= _appliedSnapshotSeq`, or the payload has the same
   `wireHash` as the last applied snapshot and the same `stateHash` as the local canonical hash,
   log `story: snapshot skip seq=…` and return. A same-wire snapshot with a different `stateHash`
   is applied: that is drift correction.
3. Set `_applyingRemote = true`.
4. `Manager<GPIStateManager>.Instance.SetGPIStateSaveDatas(gpiSave)` (**[INFERENCE]**: replaces
   the manager's `gpiStateSaveDatas`).
5. Enumerate `FindObjectsOfType<GPIState>()` (cache per scene; refresh on scene change). For each,
   call `LoadGPIState(false)` (**[INFERENCE]**: owner's `OnLoadGPIState` applies chest/lever/puzzle
   state without running the interaction script).
6. Apply every blackboard pair with `SetBlackboardValue(guid, value)`.
7. Verify the local canonical hash against the payload's canonical state hash. On mismatch log
   `story: verify fail seq=… want=… got=…` and keep `diff=1` until the next good snapshot.
8. `_applyingRemote = false`; `_appliedSnapshotSeq = seq`; log
   `story: snapshot apply seq=… gpi=<count> bb=<count> changed=<n> wire=… state=…`.
9. After GPI apply, scan `Chest`/`LootTrigger` and `Lever` and log
   `story: chest id=<guid> looted=<bool>` / `story: lever id=<guid> on=<bool> lock=<state>`.
   `isLooted`/`toggledOn` must match the host; if `Chest`/`Lever` does not refresh through
   `OnLoadGPIState`, that is an implementation failure, not a reason to add a second authority.

If `SetGPIStateSaveDatas` throws or the canonical hash does not round-trip, fall back to:
`foreach (var id in gpiStateSaveDatas.Keys) UpdateState(id, GetState(id));` then step 5 again. Log
`story: snapshot fallback` once per session. Do not silently accept a partial apply.

### 6.2 Dialogue

- Resolve `DialogBoxData` by `uniqueId`: lazily build a dictionary from
  `Resources.FindObjectsOfTypeAll<DialogBoxData>()`; refresh on a miss and on scene change. A miss
  logs `story: dialog miss data='…'`, increments `misses`, and drops the effect (never throws).
- Gate presentation by scene: if `sceneHash != Session.HashScene(local scene name)` and the op is
  `show`/`line`/`choice`, log `story: dialog stale scene` and drop it. `close` is always applied by
  `peerBoxId` so a transition cannot leave a mirrored box stuck open. Snapshots are not scene-gated
  (GPI/blackboard state is save-global).
- `show`: if a box for this `uniqueId` is already open locally, coalesce
  (`story: dialog coalesced op=show …`) and reuse it as the mirror. Otherwise call
  `ShowDialog(hostBoxId, data, DialogBoxSettings.Default, null, tokens)`; pass an empty Il2Cpp
  `List<DialogTokenReplaceData>`, never `null`. `null` for `IDialogCharacter` is expected to mean
  "use `DialogBoxData.characterDefinitionId`" (**[INFERENCE]**); if this build rejects it, the
  effect fails with `story: dialog apply failed`, which the acceptance run must surface.
  If `hostBoxId == 0` or `IsDialogBoxOpened(hostBoxId)` is already true and is not our mirror,
  remap to `mirrorId = 0x40000000 | (hostBoxId & 0x3FFFFFFF)` (or the next free id in that range)
  and log `story: dialog remap host=… peer=…`.
- `line`: if the mirror box still exists, call `box.PlayDialog(data, null,
  DialogBoxSettings.Default, tokens)`; otherwise fall back to `show`.
- `close`: `NewDialogManager.CloseDialog(peerBoxId)`; remove the mapping whether or not a box was
  returned.
- `choice`: `box.SelectChoice(index)`; if `!box.HasChoice`, log `story: dialog choice miss` and
  close the mirror.
- Keep a per-host-box `lastEffectSeq` map for dedupe. A mirror is never captured as a host effect
  because `_applyingRemote` is set.
- **Do not suppress local `ShowDialog`.** If the guest's own graph happens to show the same line,
  coalescing by `uniqueId` prevents a duplicate box; if it shows a different line, the next host
  effect replaces the text. This preserves system dialogs (loot/save/error) and avoids trapping
  the guest UI.

### 6.3 Interaction suppression

Guest only, while connected, in the host's scene, and `!_applyingRemote`:

```csharp
static bool ShouldSuppress(InteractiveObject obj) =>
    !_isHost && SameSceneAsHost() && !_applyingRemote && IsStoryObject(obj);

static bool IsStoryObject(InteractiveObject obj) =>
    obj.TryCast<LootTrigger>() != null ||
    obj.TryCast<Lever>() != null ||
    obj.TryCast<PlayerInteractionTrigger>() != null ||
    obj.TryCast<MultiKeyLock>() != null ||
    obj.GetComponent<GPIState>() != null;
```

`SameSceneAsHost()` finds the peer with `Index == 0` and compares its `SceneHash` with
`Session.HashScene(SceneManager.GetActiveScene().name)`. When the host is in another map, do not
suppress: log `story: suppression off scene mismatch` once and let the guest play locally until the
maps match (the existing co-op binding is gated the same way).

Patch `InteractiveObject.TriggerInteraction` with a Harmony prefix returning `false` when
`ShouldSuppress(__instance)`; log `story: suppressed interact obj=<Type>:<key> user='<char>'`
(rate-limited per key). The guest's input still reaches the host's copy of its body; the host runs
the interaction and broadcasts the state effect.

Do **not** suppress `CookingInteractiveObject`, `FishingPanel`, `FishingTrigger`, `Savepoint`,
`BoatDock`, `BoatInteractionTrigger`, or `DivingZone`. Those are UI/transition paths; `BoatDock` and
`DivingZone` belong to S5.

Co-op objects: patch `CoopInteractionHandler.OnUserInteraction` (prefix) and
`PressurePlate.TriggerMultiplayerInteraction` (prefix). Suppress on guests only when the handler's
GameObject also has `GPIState`, `PressurePlate`, `Lever`, or `LootTrigger`. Leave ordinary
high-five/social interactions alone. The host's handler sees the host body and every remote-slot
body, so a two-player plate completes once, on the host.

### 6.4 Reset and scene changes

- `StorySync.Reset()`: clear session, dirty flags, seq counters, reassembly buffers, dialog
  mirrors, resolved-asset cache, suppression counters; leave `_applyingRemote` false. Call it from
  `GameSync.Unbind()` and `Plugin.StopSession()` beside `ActorSync.Reset()`.
- On scene name change: close mirrored boxes under `_applyingRemote` (best effort), clear the
  `GPIState`/`DialogBoxData` caches, keep `_appliedSnapshotSeq` (state is global), and send
  `MsgStoryRequest`.
- On peer lost: host only forgets the peer's snapshot bookkeeping; do not reset game state.

## 7. Canonical state hash and QA contract

The raw GPI save string is opaque and may reserialize in a different order. Define a canonical
hash for equality and for `story: state`:

- GPI: iterate `gpiStateSaveDatas` sorted by key; for each, iterate `gpiState.gpiState` sorted by
  key; append `id \0 key \0 typeTag value` in invariant culture. Supported tags: `b` bool, `i` int,
  `l` long, `f` float, `d` double, `s` string. Unknown value type: append `?<TypeName>` and
  increment `unsupported` (must stay 0 for the acceptance sequence).
- Blackboard: iterate `blackboardValues` sorted by guid; append `guid=value`.
- FNV-1a 64 over UTF-8; print as 16 lowercase hex chars. Log GPI and blackboard hashes separately:
  `state=<gpiHash>:<bbHash>`.

Required log lines (prefix `story:`; `Diag.Log` adds the timestamp):

```
story: attached role=host localIndex=0
story: attached role=peer localIndex=1
story: dialog out seq=… op=show box=… data='…' char='…' tokens=…
story: dialog out seq=… op=line box=… data='…'
story: dialog out seq=… op=close box=…
story: dialog in seq=… op=show box=… peerBox=… data='…'
story: dialog coalesced op=line box=… data='…'
story: dialog remap host=… peer=…
story: dialog ignored system data='…'
story: dialog stale scene seq=… scene=…
story: dialog apply failed op=… data='…' error=…
story: dialog miss data='…'
story: dropped reason=nonhost type=… peer=…
story: snapshot send seq=… bytes=… wire=… state=… peers=…
story: snapshot resend seq=… wire=… state=…
story: snapshot recv seq=… parts=… bytes=… wire=…
story: snapshot apply seq=… gpi=… bb=… changed=… wire=… state=…
story: snapshot skip seq=… wire=… state=…
story: snapshot fallback
story: gpi changed id='…'
story: interaction done obj=<Type>:<key> user='…'
story: suppressed interact obj=<Type>:<key> user='…'
story: chest id=… looted=true
story: lever id=… on=true lock=…
story: verify fail seq=… want=… got=…
story: status role=… seq=… snapshots=… effects=… applied=… dropped=… suppressed=… misses=… unsupported=… diff=… state=…:…
```

`story: status` every 5 s. No per-frame logging.

QA reads the three logs and asserts:

1. **Dialog**: every host `dialog out op=show|line` has a matching guest `dialog in` (same `data=`)
   or `dialog coalesced`, in order, within 2 s.
2. **Chest/lever once**: one host `interaction done` per object key, and every client ends with the
   same `chest … looted=`/GPI state; no client logs a second `interaction done` for the same key.
3. **Guest interaction**: a guest-initiated press produces `story: suppressed interact` on the
   guest and `story: interaction done` on the host, then applies on all.
4. **Flags**: final `state=<gpi>:<bb>` is identical on all three clients, `diff=0`,
   `misses=0`, `unsupported=0`.
5. **Loss/delay**: same assertions with 10 % loss + 80 ms; reliable control messages make this a
   timing test, not a lossy-state test.

## 8. Integration (integrator-owned lines, not S4)

The S4 agent creates only `StorySync.cs`. The integrator adds:

```csharp
// Session.OnEnvelope default:
else if (StorySync.Handles(type)) StorySync.TryHandle(type, r, envelope.Peer);

// Tick.Run, after ActorSync.Tick:
StorySync.Tick(session, now);

// GameSync.Unbind / Plugin.StopSession, beside ActorSync.Reset:
StorySync.Reset();
```

No `ProtocolVersion` change, no new transport, no `Tick` patch, no edits to `Session.cs` beyond the
one dispatch line.

Optional debug entry for a map without a chest/lever (if decision 1 approves it):
`SOSO_DEBUG_STORY=1` applies a synthetic host-side effect once per scene, e.g. set one known
blackboard guid and `GPIStateExtensions.SaveGPIState` on the nearest `GPIState`, and log
`story: debug effect …`. It must be off by default and must be reported as debug-driven, the same
way Gate D reports `SOSO_DEBUG_ENCOUNTER`.

## 9. Decisions a human must confirm

1. **Test map / sequence.** The current lab save/scan (`Mooncradle_Art`) exposes only one active
   `PlayerInteractionTrigger`; no active chest or lever was found. Pick a save/map with an active
   chest and lever for the acceptance run, or approve `SOSO_DEBUG_STORY`. Without this, the
   chest/lever acceptance clause cannot be proven.
2. **Dialogue policy.** Proposed: mirror presentation only (show/line/close/choice) and accept that
   guest graphs do not advance. The alternative — lockstep graph execution on guests — is script
   replay and is rejected by the "never replay the script" rule. Confirm the proposed tradeoff.
3. **Suppression set.** Proposed host-authoritative: `LootTrigger`/`Chest`, `Lever`,
   `PlayerInteractionTrigger` subclasses, `MultiKeyLock`, and story coop plates. Left local:
   cooking, fishing, savepoint, boat/dive (S5). Confirm, especially `Savepoint` (a guest saving is
   a local UI action but writes a save).
4. **Peer state-write policy.** Proposed: allow peer-local GPI/blackboard writes but overwrite them
   with the host snapshot (5 s heartbeat + on change); log drift, do not hard-block. Hard-blocking
   `UpdateState`/`SetBlackboardValue` on guests is stricter but can break scene load. Choose.
5. **Snapshot transport.** Proposed: opaque `GetGPIStateSaveDatas()` base64 plus blackboard map,
   chunked. It avoids typed-dictionary reconstruction and is idempotent. If the blob is regularly
   >500 KB, switch to per-GPI typed deltas before shipping. Confirm the size budget.
6. **Chest loot / inventory parity.** S4 as specified syncs the chest **open state** (GPI), not the
   items/currency granted by `LootTrigger.OnLootSuccess`; those would need inventory APIs that were
   not part of this recon. Decide whether S4 must also grant the same items, or whether item sync
   is a separate slice.
7. **Dialog box id policy and asset misses.** Proposed: reuse the host box id, remap on collision,
   resolve `DialogBoxData` via `Resources.FindObjectsOfTypeAll`. If acceptance sees any
   `dialog miss`, an asset catalog is required instead. Confirm the 0-miss requirement.
8. **QA ownership.** S4 emits the `story:` log contract; `tools/qa-story.py` + a
   `tools/bot-scenarios/trio-story.json` scenario belong to S6. Confirm S6 owns those files.
