# The wall at x≈−58.5 in `Mooncradle_Art` — static recon

Status: **read-only**. No game launch, no `D:\Games\Sea of Stars` read, no save touched, no `src/`
edit, no commit. One new file: this document. Everything below is either a measured log line, an
instruction read from `GameAssembly.dll`, or a literal read through `local/dump/stringliteral.json`.
Anything that is reasoning on top of those is tagged **[INFERENCE]**.

Target: Sea of Stars **2.0.58728**. Lab entry `SOSO_LOAD_SLOT=0`, scene `Mooncradle_Art`,
`sceneHash=1407330037`.

---

## 0. The short version

1. The party is not stopped by a trigger; it is stopped by **collision**. It slides along two walls
   and never changes scene, level, or `y`.
2. **Every `Teleporter` in this build — doors included — needs a button press.** `Teleporter.Update`
   registers characters on trigger enter and then waits for `GetButtonDown` / `GetInteractDown`
   before it calls `Teleport()`. Walking into a `LevelLoadingZone` does nothing. So the chest-r3 run
   **cannot** have disproved a door at the wall: it never pressed anything there.
3. The prologue's own entry into this pocket is a **straight 60.5 m line** from
   `(-14.17, -12.00, 35.89)` to the savepoint `(-74.50, -11.00, 31.70)`. That line crosses
   `x = -58.5` at **`z ≈ 32.8`, `y ≈ -11.3`** — the exact corner where the two measured walls meet.
   **[INFERENCE]** the way out is that corner, and a binary-axis walker slides past it.
4. The component enumeration the task asks for (which `LevelLoadingZone`, which
   `LevelEntranceIdReference`, which `AdditiveLevelLoader`, with guids) **cannot be produced from the
   interop assemblies**: it lives in scene/prefab serialized data. Section 5 gives the exact 50-line
   dump that produces it in one launch, in the same shape as `TriggerDump`.
5. Two guids are knowable statically anyway (the four generic entrance ids, and the save's own
   `lastUsedEntranceId`), and they are in §4. The second one proves entrance ids are per-scene data.

---

## 1. What the logs prove about the wall

From `local/qa/story-chest-r3-20261120-223200.host.log` (scenario `chest-r3`, binary-axis walker,
1 Hz `sync:` samples). Party position, `y` constant at `-11.00` throughout:

| time | position | input held | what happened |
|---|---|---|---|
| 20:28:27 | `(-67.13, -11, 31.72)` | right | passed the Garl dummy at `(-66.08, -11, 30.78)` with no battle |
| 20:28:28–39 | `(-61.30 … -58.48, -11, 31.95 → 29.72)` | right | stops advancing at `x ≈ -58.5`, slides **south** (z 31.9 → 29.7) |
| 20:28:40–46 | `(-60.34, -11, 32.90)` | up | moves 3.2 m north, then stops dead for 6 samples |
| 20:28:47–59 | `(-59.86 … -58.53, -11, 32.57 → 30.15)` | right | slides south again along the same east wall |
| 20:29:00–10 | `(-59.90 … -58.52, -11, 32.75 → 30.07)` | right | same wall, third attempt |
| 20:29:11–17 | `(-58.76, -11, 26.16)` | down | moves 4 m south, stops dead for the rest of the run |

Union of every blocked sample in all logs (deduplicated positions):

```
east wall:   x ∈ [-58.50, -58.53]   z ∈ [29.72, 32.90]
north wall:  z ≈ 32.90              x ≈ -60.34
south wall:  z ≈ 26.16              x ∈ [-58.76, -64.07]   (also -58.18, 27.18)
```

So the party is in a pocket open to the **west and south-west**, walled on the east at `x≈-58.5`
(for `z` 29.7–32.9) and on the north at `z≈32.9` (at least near `x≈-60`), with the south run blocked
at `z≈26.2`.

What this rules out and what it does not:

- **Rules out** a passive (walk-in) transition at that wall: a `Teleporter` that fires without input
  would have fired during four separate passes, and no `coop: entered map`, no scene change and no
  `y` change occurred.
- **Does not rule out** a press-to-use door, a solid gate that opens on a flag, or plain terrain.
  The run never pressed Interact at the wall.

The Garl dummy pass is itself evidence for the press rule: `EnemyEncounterTrigger` with
`manualTrigger=1` (already recorded in `D:\coop-anything\games\sea-of-stars\NOTES.md`) sits 8.5 m
from spawn on the walked line and did not start a battle when the body passed through it.

---

## 2. The prologue path is a straight line — and it crosses the wall's corner

Two positions bracket the intro auto-walk (same log family, first two `sync:` lines of every run):

```
after load   (-14.17, -12.00, 35.89)
after walk   (-74.50, -11.00, 31.70)
```

Distance: `sqrt(60.33² + 1.00² + 4.19²) = 60.49 m`. The recorded walk covered **60.3 m in ≤10 s**
(`NOTES.md`, Gate A note: 60.3 m between two 10 s samples). A straight line accounts for the whole
distance to within 0.2 m, so **[INFERENCE]** the intro is a scripted straight walk along that
segment.

That segment, parameterised by x:

```
z(x) = 31.70 + (74.50 - x) * 0.06946
y(x) = -11.00 - (74.50 - x) * 0.01658
```

At `x = -58.5`: `z = 32.81`, `y = -11.27`. **That is 0.1 m south of the measured north wall
(`z = 32.90` at `x = -60.34`) and 0.3 m below the flat `y = -11.00` the walker stayed on.** The
pocket's two walls meet at exactly the point where a known-walkable line passes through.

**[INFERENCE]** the exit is a gap/step at the corner `(-58.5, -11.3, 32.8)`, and the bot missed it
because binary-axis movement slides along the east wall southward (z 32.6 → 29.7) at exactly the
`z` band where the gap would be. The approach that should thread it is **diagonal into the corner**
(`x = +1, y = +1`), not `x = +1` alone.

Alternative explanations for the same numbers, both testable in the same run:

- **H-A (terrain):** the intro is played in a cinematic state with collision disabled or along a
  scripted path, and the corner is not walkable for player input. Discriminator: the diagonal still
  fails and the body wedges at the north wall for 10 s without `x` advancing past −58.5.
- **H-B (press-to-use door):** a `LevelLoadingZone` sits at the corner and needs Interact.
  Discriminator: a tap at the corner produces a level/scene change (§6, T1).
- **H-C (story gate):** the gap is a solid gate object that opens on a flag (the prologue's training
  with Garl), and the door/trigger behind it does not exist yet. Discriminator: the corner never
  opens in any of T0–T2, but pressing Interact at the dummy (`x≈-66.1, z≈30.8`) starts the training
  encounter and the corner opens afterwards.

---

## 3. Door semantics, read from the IL (this is what a runner must know)

`Teleporter.Update` (0xEAF670, 1264 bytes) call order:

```
OnTriggerEnter(...)                      // registers the collider's character
InputCategory.GetButtonDown(...)         // press path 1
  └─ AddCharacterToTeleport(character)
SinglePlayerPlusManager.IsPlayerControlledCharacter(...)
PlayerInputs.GetInteractDown()           // press path 2 (per co-op player)
  └─ AddCharacterToTeleport(character)
AreAllCharactersReadyForTeleport()
  └─ virtual Teleport()                  // via vtable slot [rax+0x1d8]
```

There is **no path from trigger-enter to `Teleport()` that skips the input reads**. Both paths are
guarded by a button, and `AddCharacterToTeleport` itself re-checks
`AreAllCharactersReadyForTeleport()`.

`LevelLoadingZone.Teleport` (0x981340, 832 bytes, override of slot 10):

```
guard: a bool field at [this+0x2B] → return            [INFERENCE: "teleport already running"]
guard: a LevelReference compare against a static → return  [INFERENCE: "already on that level"]
Manager<LevelManager>.Instance.onLevelLoaded += OnLevelLoaded
base Teleporter.Teleport()                       // the native walk-into-cinematic / move step
if (beforeLoadTreeController != null)            // [this+0x70]
     GraphControllerBase.add_onDone(...); run the tree   // vtable [rax+0x2D8]
else
     jmp TeleportOrLoadLevel()
```

`LevelLoadingZone.TeleportOrLoadLevel` (0x9818A0):

```
AdditiveLevelLoaderController.IsLevelLoaded(level)
  ├─ true  → AdditiveLevelLoaderController.ChangeCurrentLevel(level, levelEntrance, bool)
  └─ false → LevelManager.LoadLevel(LevelLoading)
```

`Teleporter.ValidateTriggerEnter(ISinglePlayerPlusCharacter)` (0xEAECB0) does two type checks
(rejects two non-player character classes) and returns `!IsCharacterInTeleporterTrigger(character)`.
**It reads no blackboard value, no GPI state and no story condition.** A `LevelLoadingZone` has
exactly three fields of its own — `level`, `levelEntrance`, `beforeLoadTreeController` — so a door
cannot be "locked by a flag" in its own code. A closed exit is therefore one of:

- the zone object is **inactive or absent** (and `FindObjectsOfType` never sees it — this is why no
  scan has ever logged one), or
- a **separate solid object** (gate/barrier/collider) blocks the way, or
- the `beforeLoadTreeController` tree itself refuses and never reaches `TeleportOrLoadLevel`.

Fields to read to tell these apart: `gameObject.activeInHierarchy`, `enabled`,
`beforeLoadTreeController != null`, and the object's layer/collider (solid vs trigger). §5's dump
prints all of them.

Consequence for S5 (already in `docs/slice-s5-transitions.md` §2.3): because the press is read from
`PlayerInputs`, and the mod already routes a guest's press edges into the host's copy of the guest
body, **a guest pressing at the host's door is already a transition request** — no extra input
plumbing is needed for a door that exists on the host.

---

## 4. The identifiers that *are* static

Read from the type initialisers in `GameAssembly.dll` and resolved through `stringliteral.json`.

`LevelEntranceIdReference` statics — four guid literals, declaration order
`Empty, GenericEntranceA, B, C, D` (`Empty` is `default`, so the four literals map to A–D in order
**[INFERENCE: field order from `dump.cs`]**):

| Field | Guid |
|---|---|
| `GenericEntranceA` | `8b68658246dff8d449d2f7b904115811` |
| `GenericEntranceB` | `e4a9a0b6aebf9ee42aa528763c260532` |
| `GenericEntranceC` | `c8b9d80bbcccdbc40b9544703fb047b3` |
| `GenericEntranceD` | `a847056cb6fcba24f83aea8d1134cfb4` |

`LevelReference` statics — four literals for `TitleScreen, ArchivistRoom, WorldMap2, EditModeScenes`
(`None` is `default`), loaded in that order:

| Field | Guid / id |
|---|---|
| `TitleScreen` | `87f3c0b8e8e6cb34daf39ec5cfdeae70` |
| `ArchivistRoom` | `bfe9060167f8f0b42ac1c56a554f16a5` |
| `WorldMap2` | `44a416e48c8d7d345b5e4507eb27e4de` |
| `EditModeScenes` | `EditModeScenes` (a literal **id**, not a hex guid) |

The four literals are certain; the literal→field pairing is **[INFERENCE]** (source order in the
`.cctor`, which the optimiser interleaved with stores). One cross-check exists: `bfe9060167f8f0b4…`
is the `levelDefinitionGuid` of **save slot 99** (`local/save-backup-pre-two-client/SOS_SaveSlot99.sos`,
checkpoint `(13.98, 0.00, 3.61)`). Under this mapping slot 99 is `ArchivistRoom`, not the anonymous
"editor level" `docs/lab-map.md` §7 guessed — a small interior room, which is a plausible place for a
chest and a lever in arm's reach and worth one probe run of its own. If the mapping is inverted
(`bfe9…` belongs to `EditModeScenes`), the run is still worth it for the same reason; only the name
in the log changes.

The lab save (slot 0), which is what every run loads:

```
checkpointData.level.levelDefinitionGuid = 304315e8f18ddf149a746e9ecb9db201   (Mooncradle)
lastUsedEntranceId                       = 0fb0a3c24d6c6454a9cdd2b8c597d4db
```

**Neither string occurs anywhere in the 16 032 string literals.** Both are serialized scene data.
`lastUsedEntranceId` is written from `GameplayLevelInitializerParams.levelEntrance` when the prologue
entered Mooncradle, so it names a real `LevelEntrance` component in a scene — and it is not one of
the four generic ids, which settles that **named entrances are per-scene assets, not constants**.
No static read can enumerate them.

---

## 5. The enumeration the task asks for, and why it needs one launch

Wanted: every `LevelLoadingZone` / `WorldMapLevelLoadingZone` / `InLevelTeleporter` /
`LevelEntrance` / `AdditiveLevelLoader` in `Mooncradle_Art` and in the additively loaded
`Mooncradle_Gameplay`, with `level.levelDefinitionGuid`, `levelEntrance.guid`, position, active
state, `requireInput`, and `AdditiveLevelLoaderController.IsLevelLoaded(level)`.

Why it is not in the assemblies:

- `LevelLoadingZone.level` / `levelEntrance` are serialized Unity fields. They exist only in the
  scene/prefab assets.
- The only copy of the assets is behind `D:\Games\Sea of Stars` (both test installs symlink
  `SeaOfStars_Data` there), which the standing rule puts off-limits. There is no asset dump in the
  workspace (checked `local/`, `D:\coop-anything`), and no extractor is installed.
- The scene scan the mod already runs (`ActorSync`) only enumerates `NPCController` and
  `InteractiveObject`; `Teleporter`/`LevelEntrance` are neither, and inactive objects are invisible
  to `FindObjectsOfType` anyway.

The probe that produces it, in the established shape (`src/SeaOfStarsOnline/TriggerDump.cs`), ~50
lines, off by default, read-only:

```csharp
// DoorDump.cs — SOSO_DUMP_DOORS=1, once per scene + every 10 s
var zones = UnityEngine.Object.FindObjectsOfType<LevelLoadingZone>();            // active only
var all   = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<LevelLoadingZone>());
for each zone (both lists, ≤60 lines):
    Diag.Log($"doors: path='{Path(t)}' pos=({x:F1},{y:F1},{z:F1}) active={go.activeInHierarchy} " +
             $"enabled={zone.enabled} requireInput={zone.requireInput} " +
             $"level='{zone.level.levelDefinitionGuid}' entrance='{zone.levelEntrance.guid}' " +
             $"tree={(zone.beforeLoadTreeController is not null)} " +
             $"resident={Manager<AdditiveLevelLoaderController>.Instance.IsLevelLoaded(zone.level)}");
var entrances = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<LevelEntrance>());
    Diag.Log($"doors: entrance path='{Path(t)}' pos=... id='{e.levelEntranceId.guid}' orient={e.playerOrientation}");
var loaders = Manager<AdditiveLevelLoaderController>.Instance;   // + GameplayLevelInitializer.additiveLevelLoaders
    Diag.Log($"doors: levels current='{loaders.CurrentLevel.levelDefinitionGuid}' " +
             $"main='{loaders.MainLevel.levelDefinitionGuid}' " +
             $"managerCurrent='{Manager<LevelManager>.Instance.CurrentLevel.levelDefinitionGuid}'");
```

What each line decides:

- a zone within 3 m of `(-58.5, -11, 32.8)` → H-B; its `entrance` guid is the transition identity for
  the S5 contract, and `requireInput` tells the runner to press.
- no zone there but a solid object appears in the `Resources` listing near that point → H-C, and the
  object's type names the gate.
- nothing at all in either list → H-A (terrain), and the route work in §6 is the only way forward.
- the `resident=` flag tells whether the eventual transition will be a `LoadLevel` or a
  `ChangeCurrentLevel` — the exact branch `docs/slice-s5-transitions.md` §2.2 depends on.

---

## 6. Runner plan (scenario JSON, existing schema)

`tools/bot-scenarios/*.json` takes `move {x,y}`, `hold`, `tap`, `wait` (`Scripted/Scenario.cs:172-230`);
axes are not normalised, so a diagonal is a true diagonal. All steps below start from the savepoint
`(-74.50, -11, 31.70)` after `startDelay` 8 s, and all are ≤ 25 s.

**T0 — thread the corner (the cheap test, do this first).**

```json
{ "move": { "x": 1, "y": 0 }, "seconds": 2.2 },
{ "move": { "x": 1, "y": 1 }, "seconds": 3.0 },
{ "move": { "x": 1, "y": 0 }, "seconds": 1.5 },
{ "wait": 2 }
```

Expected on success: `x` passes −58.5 and keeps going. If the body wedges at `(-58.5, ~32.8)`, the
diagonal was not enough — go to T1.

**T1 — press at the corner.**

```json
{ "move": { "x": 1, "y": 0 }, "seconds": 2.2 },
{ "move": { "x": 1, "y": 1 }, "seconds": 2.0 },
{ "wait": 0.5 },
{ "tap": ["Interact"] },
{ "wait": 2.0 },
{ "tap": ["Interact"] },
{ "wait": 1.0 },
{ "tap": ["Confirm"] },
{ "wait": 4 }
```

Success = a `coop: entered map '<other scene>'` line, or the S5 `travel:`/level guid changing, or a
dialog appearing (`story: dialog`). Failure = nothing but a continued wedge (H-A or H-C).

**T2 — press at the dummy (H-C's other half, and Gate D's battle entry).**

```json
{ "move": { "x": 1, "y": 0 }, "seconds": 1.4 },
{ "wait": 0.4 },
{ "tap": ["Interact"] },
{ "wait": 1.5 },
{ "tap": ["Confirm"] },
{ "wait": 8 }
```

Success = `encounter: start` / a battle. The dummy is `manualTrigger=1` at `(-66.08, -11, 30.78)`,
8.4 m east of spawn. If this starts a fight and the corner later opens, H-C is confirmed and the
order is: **fight first, then walk east.**

**T3 — sweep the wall (only if T0–T2 are all silent).** From `(-59.5, -11, 30)`, walk north 1 m at a
time and tap Interact at each stop:

```json
{ "move": { "x": 1, "y": 0 }, "seconds": 2.5 },
{ "move": { "x": 0, "y": 1 }, "seconds": 0.6 }, { "tap": ["Interact"] }, { "wait": 0.6 },
{ "move": { "x": 0, "y": -1 }, "seconds": 1.2 }, { "tap": ["Interact"] }, { "wait": 0.6 },
{ "move": { "x": 0, "y": 1 }, "seconds": 1.8 }, { "tap": ["Interact"] }, { "wait": 0.6 },
{ "move": { "x": 0, "y": -1 }, "seconds": 2.4 }, { "tap": ["Interact"] }, { "wait": 0.6 }
```

Every position the bot reaches in T0–T3 should be logged at 1 Hz already (`sync:`), so the runner
does not need new logging to evaluate these — only the `tap` lines need the local bot to have the
`Interact` action, which `script-chest-interact.json` already assumes.

**After the corner is open**, the two blocked objectives resume their existing plans:

- plaza `(66.80, 1.00, 79.90)`: the intro line points at `(-14.17, -12, 35.89)` first; walk the
  corridor east to `x≈-14`, then north and east toward the village-level NPCs at
  `(-8.55, 1.00, 73.72)` and `(18.00, 1.00, 80.00)`.
- chest candidate `98940bbb…` at `(25.00, -2.94, -295.28)`: unchanged from `docs/lab-map.md` R3, but
  the first leg is now "corner, then east to `x≈-14`", not "east 10 s" (which is the wall).

---

## 7. What would change the answer

| Claim | Confidence | What breaks it |
|---|---|---|
| Doors need a press in this build | **High** — IL call order in `Teleporter.Update`, both branches | a `requireInput=false` fast path I mis-attributed; one T1 run settles it |
| The wall is collision, not a trigger | **High** — four passes, no scene/level change, `y` flat | a door whose trigger is offset from the collider (T1/T3 still find it) |
| The intro path is the straight line above | **Medium** — 60.49 m computed vs 60.3 m logged | the intro is a multi-segment scripted path that happens to match the chord |
| The exit is the corner at `(-58.5, -11.3, 32.8)` | **Low-medium** — geometry inference from two walls + the intro chord | T0 passes elsewhere, or the corner is a dead end (H-A) |
| `ArchivistRoom = bfe9060167f8f0b42ac1c56a554f16a5` | **Medium** — literal order + slot 99's level guid | the `.cctor` store order differs from declaration order (one runtime print of `LevelReference.ArchivistRoom.levelDefinitionGuid` settles it) |
| GenericEntranceA–D guids | **High** for the four values, **medium** for the letter mapping | same `.cctor` ordering caveat |

The one thing that would replace every inference above with a fact is §5's dump — one launch, no
gameplay needed (it runs on the title-screen-to-Mooncradle load the lab already performs).
