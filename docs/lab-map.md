# Lab route map — `Mooncradle_Art` from save slot 0

Read-only recon for the four blocked slices. Everything here was derived from files: the interop
assemblies, the repo's own plugin logs, and the lab save copy in `local/save-backup-pre-two-client`.
The game was **not** launched, `src/` was not edited, and nothing was committed. Anything that is not
a direct read of a file is tagged **[INFERENCE]**.

Pinned build: Sea of Stars **2.0.58728**. Lab entry: `SOSO_LOAD_SLOT=0`.

---

## 0. The four routes, in one table

| # | Target | World position (x, y, z) | Straight-line from spawn | Route | Unblocks | Confidence |
|---|---|---|---|---|---|---|
| **R1** | Field enemy (= the only encounter trigger candidate) | `(-66.08, -11.00, 30.78)` | **8.5 m**, almost due east | hold Right ~1.4 s | S2/Gate D battle entry, S3 kill | **High** on position; **medium** that its trigger is enabled |
| **R2** | Crowded area — village plaza | `(66.80, 1.00, 79.90)` | 149 m | Right 11 s, Up 7 s, Right 12.6 s, Up 1 s | S3 multi-actor streaming + kill assertions | Medium-low (height +12 m, path unknown) |
| **R3** | Nearest *known* chest candidate (`98940bbb…`) | `(25.00, -2.94, -295.28)` | 342 m | landmark chain, ~93 s | S4 chest acceptance **if** it is a `Chest` | Low (long, height changes, class unproven) |
| **R4** | Nearest *known* lever candidate (`6d61df74…`) | `(37.50, -8.00, -334.00)` | 382 m | landmark chain, ~98 s | S4 lever acceptance **if** it is a `Lever` | Low (same, plus 4 m from a trigger) |

Two more landmarks matter:

| Target | Position | Distance | Note |
|---|---|---|---|
| Savepoint `894AF8E07FF9FAEC` | `(-74.50, -11.00, 33.70)` | 2.0 m (+z) from spawn | respawn anchor; S5 reference point |
| Second savepoint `49A59CCE19C54DEF` | `(88.30, -15.00, -132.50)` | 231 m | mid-route landmark for R3/R4 |

**Read this first:** R1 is the cheap win and should be run before anything else. R3/R4 are honest
dead-reckoning ladders across a map whose geometry we cannot see; treat them as a search plan, not a
guaranteed path. No chest or lever has been *proven* to exist within reach — see §7.

---

## 1. What was read, and what could not be read

| Source | Used for | Result |
|---|---|---|
| `D:\sos-game\BepInEx\interop\*.dll` (Cecil) | component types, fields, inheritance | `Chest`, `Lever`, `EncounterTrigger`, `EnemyEncounterTrigger`, `InteractiveObject` subtypes, `Enemy : NPCController : Character` |
| `local/dump/dump.cs`, `stringliteral.json`, `script.json` (Il2CppDumper) | type surface, string literals | three story GUIDs used in §3.2 |
| `local/qa/*.{host,guest}.log` (21 map entries, 2026-11-20) | scene name, spawn, actor and interactable positions | the whole position map below |
| `local/save-backup-pre-two-client/SOS_SaveSlot0.sos` | spawn checkpoint, level id, chest/GPI state | position `(-74.5, -11.0, 31.7)`, `openedChests: []`, empty GPI dictionary |
| **`SeaOfStars_Data` / scene assets** | scene→object inventory | **not read** — the only copy is `D:\Games\Sea of Stars` (symlinked as `D:\sos-game\SeaOfStars_Data`), which the task puts off-limits. No asset dump exists under `local/dump` (Il2CppDumper only). |

Consequence: **there is no static scene inventory.** The assemblies carry no scene list
(`LevelDefinition.sceneList` is a `ScriptableObject` field, not a constant), and `Mooncradle` does not
appear anywhere in `dump.cs`, `script.json` or `stringliteral.json`. §3 therefore gives what the
assemblies *register* plus what the logs actually saw, and marks the difference.

---

## 2. Frame, conventions, and how to read a route

- World is Unity XZ, y up. Units behave like metres.
- `Horizontal = +1` moves **+x** (east). Verified: `SOSO_SCRIPT_MOVE` holds `Horizontal = -1`
  (`InputSync.cs:131`) and the body moved from `x=-74.50` to `x=-76.05`
  (`local/qa/A-20261120-193651.guest.log`, 17:37:40 → 17:37:44).
- `Vertical = +1` moves **+z**. This is the project's own convention
  (`tools/qa-three-client.py:73-78`: `up -> ("z", 1)`, `down -> ("z", -1)`), but no run has ever
  driven the vertical axis, so the sign is **[INFERENCE]**. One 1 s `Up` press settles it: z must
  rise by the same distance as a 1 s `Right` press raises x.
- Segments are axis-pure (`H` or `V`), because the mod's bot only has binary axes. A route is a
  list of `(direction, seconds)` steps; the per-second tables are the dead-reckoning checkpoints.
- **Speed used in every table: `V = 6.0 u/s`.** Evidence: the intro auto-walk covered 60.3 m between
  two 10 s-apart samples (`local/qa/C-guest-20261120-190636.guest.log:97` and `:101`), so the walk
  was **at least** 6.0 u/s. The only scripted player walk ever recorded moved 1.85 m in 4 s
  (`A-20261120-193651.guest.log`, 17:37:40–17:37:44), but **[INFERENCE]** that walk hit something
  after <1 s — it is a lower bound of a *blocked* walk, not a speed. **[INFERENCE]** Calibrate on R1's
  first second: `V = |x(1s) - x(0)|`, then scale every duration by `6.0 / V`.

CSV columns: `t` = whole seconds from the start of the move; `H`/`V` = the input to hold **during
the next second**; `x,z` = where the party should be at `t` if nothing blocks it. `y` is not in the
table because the game owns the floor; the per-waypoint height is in §5.3.

Every CSV ends with the expected end time and position. If a checkpoint is off by more than ~2 m on
the perpendicular axis, or the position has not advanced for a whole second, **stop**: the route is
blocked and the plan must be re-derived from the new position, not pushed through.

---

## 3. The scene as the files show it

### 3.1 Static: components the assemblies register

Read with Mono.Cecil from `D:\sos-game\BepInEx\interop\Assembly-CSharp.dll`.

| Type | Base | What matters here |
|---|---|---|
| `InteractiveObject` | `MonoBehaviour` | base of every interactable; `OnInteract`, `OnInteractionDone`, `CoopInteractionHandler` |
| `LootTrigger` | `InteractiveObject` | `isLooted`, `saveOpenState`; no `uniqueID` field of its own |
| `Chest` | `LootTrigger` | `uniqueID : UniqueID`, `chestVisual`, `animator`, `visualContainer` — carries a `UniqueID` |
| `PlayerInteractiveObject` | `InteractiveObject` | abstract; `interactTime`, `changeLeaderState` |
| `Lever` | `PlayerInteractiveObject` | `toggledOn`, `lockState`, `allowGPISaving`, `ForceState(bool)`, `UseLever()` |
| `EncounterTrigger` | `MonoBehaviour` | `active : bool`, `encounter : Encounter`, `triggerer : PlayerPartyCharacter`; `OnTriggerEnter` |
| `EnemyEncounterTrigger` | `EncounterTrigger` | the only subclass; private `Enemy triggerEnemy`, `StartEncounter()` |
| `Enemy` | `NPCController` | `uniqueID`, `enemyId`, `onlyUsedInCutscene`, `permaDeath` |
| `NPCController` | `Character` | `playerInteractionTrigger`, dialog trees |
| `Character` | `MonoBehaviour` | `characterDefinitionId`, `pathFinderAgent`, `animator` |
| `PlayerPartyCharacter` | `Character` | the player bodies |
| `UniqueID` | `MonoBehaviour` | `guid : string` — the only stable object id |
| `GPIState` | `MonoBehaviour` | `uniqueId : UniqueID`, `state`, `IGPIStateOwner` |
| `Savepoint` | `InteractiveObject` | respawn anchor |

There is **no `Actor` type** in this build. "Actors" in the roadmap means `NPCController` / `Enemy`
(and `PlayerPartyCharacter`); `ActorSync` scans `NPCController` and `InteractiveObject`
(`ActorSync.cs:464`, `:496`).

### 3.2 Runtime: what is actually active in `Mooncradle_Art`

Scene name and hash: `Mooncradle_Art`, `sceneHash=1407330037`
(`local/qa/C-guest-20261120-190636.guest.log:68`). Every other scene ever seen in lab logs is
`InitialScene`, `Empty`, `TitleScreen`; no other map has ever been entered.

The full union of objects the plugin logged by name, from all 21 runs (deduplicated):

**Interactables (8 objects, 5 distinct labels — all active):**

| Label | Type evidence | Position | Distance from spawn |
|---|---|---|---|
| `894AF8E07FF9FAEC` | `Savepoint` (no UniqueID → label is the type) | `(-74.50, -11.00, 33.70)` | **2.0 m** |
| `73AE144BE7A392DA` | `PlayerInteractionTrigger` | `(82.00, -9.50, -196.61)` | 277 m |
| `49A59CCE19C54DEF` | `Savepoint` | `(88.30, -15.00, -132.50)` | 231 m |
| `E7FD18782BE1A35F` | `PlayerInteractionTrigger` | `(41.50, -2.72, -295.80)` | 347 m |
| `C16CCF1ED9D9A57B` | `PlayerInteractionTrigger` | `(41.50, -7.50, -334.20)` | 384 m |
| `6d61df74-95da-415f-ab62-20feb03136b7` | InteractiveObject **with UniqueID** | `(37.50, -8.00, -334.00)` | 382 m |
| `98940bbb-ced8-4cd8-93d5-0d38921f798d` | InteractiveObject **with UniqueID** | `(25.00, -2.94, -295.28)` | 342 m |
| `e5da03bc-c282-4599-bb25-2f12f698aaa2` | InteractiveObject **with UniqueID** | `(24.71, -7.94, -333.83)` | 379 m |

The three dashed GUIDs are `UniqueID.guid` values (`ActorSync.ComputeKey` labels an interactable by
`root.GetComponent<UniqueID>().guid`, `ActorSync.cs:701-703`). **A `UniqueID` proves the object is
GPI-capable (`Chest`, `Lever` or another story object); it does not prove which class.** The log
prints no type name for these three.

Two static facts about those three, from Il2CppDumper's string-literal table:

- All three are **string literals in `GameAssembly.dll`** — `6d61df74…` @ `0x38291E0`, `98940bbb…` @
  `0x3829200`, `e5da03bc…` @ `0x38292A8` — i.e. the game's own C# code names them by id **[INFERENCE:
  code refers to these objects]**. Plain chests are data-driven; puzzle levers and story objects are
  the ones usually hard-coded. This is weak evidence that at least one of them is a lever, not proof.
- The two blackboard keys this save carries (`84534192…`, `06606364…`) are literals in the **same
  block**, so the block is a story-id table rather than an unrelated asset list.

**Enemy (1, active, streamed):**

| Key | Label | Position | Distance |
|---|---|---|---|
| `B49A037DA2999B74` | Enemy `289b27e2-4254-481b-89a4-e9c261f33063` | `(-66.08, -11.00, 30.78)` | **8.5 m**, bearing +x |

`ActorSync` skips `onlyUsedInCutscene` enemies (`ActorSync.cs:481`), so this one is a real field
enemy.

**NPCs logged (23 distinct keys; the useful anchors):**

| Character | Position | Height |
|---|---|---|
| VILLAGER | `(-8.55, 1.00, 73.72)` | village level |
| VILLAGER | `(18.00, 1.00, 80.00)` | village level |
| VILLAGER | `(67.39, 1.00, 60.92)` | village level |
| VILLAGER | `(80.33, 1.00, 76.22)` | village level |
| VILLAGER | `(53.32, 1.00, 83.63)` | village level |
| KID | `(2.33, 5.00, 96.56)` | village level |
| VILLAGER | `(45.42, -9.00, -134.11)` | south corridor |
| VILLAGER | `(-17.25, -14.00, -136.06)` | south corridor |
| VILLAGER | `(110.73, -8.00, -132.79)` | south corridor |
| VILLAGER | `(-61.00, -15.00, 134.17)` | west low ground |
| VILLAGER pair | `(-24.00, -15.00, 190.00)`, `(-29.02, -15.00, 183.78)` | northwest low ground |
| VILLAGER pair | `(78.79, -14.34, 168.12)`, `(92.83, -15.00, 176.39)` | southeast low ground |
| MORAINE / BRUGAVES / ERLINA / MASTER_MORAINE | all `(273.50, 5.00, 60.00)` | stacked cutscene actors, 349 m east |

The four named NPCs stacked at one point are almost certainly cutscene-only placements; `ActorSync`
only skips cutscene enemies, not cutscene NPCs, which is why they appear.

### 3.3 Why this is not a complete inventory

Three ceilings, all visible in the code:

1. **The name log is capped at 20 new actors per process** (`ActorSync.cs:640-643`). The union across
   all runs is exactly 20 names — the cap was hit. The same run's status lines report `local=46`
   tracked objects on the host and `local=72` on the guest (`C-guest-20261120-190636.{host,guest}.log`,
   last `actorsync: role=` line), so **dozens of tracked objects were never named in any log.** A
   closer chest/lever may be among them.
2. **Interactables only stream after they move** (`ActorSync.cs:549-557`), and only active objects
   are enumerated (`FindObjectsOfType`), so inactive/story-gated objects are invisible by design
   (this is the same limitation recorded in `docs/slice-s4-story.md` §2.4).
3. **No asset read** (§1), so scene contents cannot be enumerated from files at all.

Treat "nearest known chest" as *nearest known*, not *nearest existing*.

---

## 4. Where the spawn is

Two positions, both evidence-backed:

| Moment | Position | Source |
|---|---|---|
| Party appears on map load | `(-14.17, -12.00, 35.89)` | `C-guest-20261120-190636.guest.log:97` |
| After the intro auto-walk (where every run then stands) | `(-74.50, -11.00, 31.70)` | same log `:101` |

The save agrees exactly: `checkpointData.position = (-74.5, -11.0, 31.700000762939453)`,
`savepointId = 1`, `levelDefinitionGuid = 304315e8f18ddf149a746e9ecb9db201`
(`local/save-backup-pre-two-client/SOS_SaveSlot0.sos`). The party stops 2.0 m south of the
`Savepoint` object at `(-74.5, -11, 33.7)`.

The save has **never opened a chest**: `progressionSaveData.openedChests = []`, and
`gpiStateSaveDatas` decodes to a 405-byte empty `Dictionary<string, GPIStateSaveData>`. The two
blackboard keys it does carry (`84534192…`, `06606364…`, both `1`) are also hard-coded string
literals in `GameAssembly.dll` — the same literal block that contains the three dashed GUIDs
(§3.2), which is why those three read as story objects rather than scenery.

**All routes below start at `P0 = (-74.50, -11.00, 31.70)`.**

---

## 5. Routes

### 5.1 R1 — the encounter (the cheap win)

**Target:** the field `Enemy` at `(-66.08, -11.00, 30.78)`. There is no live `Encounter` object in
the scene (the actor-kill recon note `docs/actor-kill.md` in the main checkout — untracked there;
`EncounterSync` logs `debug: active Encounter objects=0`), and
`EncounterTrigger` itself was never enumerated because `SOSO_DUMP_TRIGGERS` has never been run. But
`EnemyEncounterTrigger` is the enemy-side trigger class (private `Enemy triggerEnemy`), so the
standard Sea of Stars entry — walk into the enemy — is the candidate.

**Route:** from `P0`, the enemy is 8.42 m east and 0.92 m south. Hold `Horizontal = +1`; the
0.92 m z-offset is inside any plausible collision radius.

```csv
t,H,V,x,z
0,+1,0,-74.50,31.70
1,+1,0,-68.50,31.70
# 1.4s, ends (-66.08, 31.70)
```

Runner form (existing scenario schema, `tools/bot-scenarios/*.json`):

```json
{ "action": "walk", "direction": "right", "seconds": 2, "expect": { "ownMoved": true } }
```

Stop at the first sign of a battle (scene keeps its name; look for `encounter: start` or the game
freezing input) — do not keep walking. If 2 s of `+x` produces no battle, the trigger is disabled
and the fallback is §7, not a different walk.

> Note: the historical bot always walked **left**, away from the enemy. Every previous run started
> 8.5 m from the only encounter in the scene and walked the other way.

**Unblocks:** S2 combat authority, Gate D battle entry without `SOSO_DEBUG_ENCOUNTER` (which cannot
work anyway: it needs a live `Encounter`, and the scan finds zero), S3 kill (kill after the battle).

---

### 5.2 R2 — an area with several actors

**Target:** the village plaza at `(66.80, 1.00, 79.90)`. Three NPCs are inside the 32 m streaming
radius and two are 14.0 m away:

- `(80.33, 1.00, 76.22)` — 14.0 m
- `(53.32, 1.00, 83.63)` — 14.0 m
- `(67.39, 1.00, 60.92)` — 19.0 m

Alternatives, if the plaza leg is blocked (from the actor-kill recon): `(-26.5, -15.0, 186.9)`
(2 NPCs at 4.0 m, 162 m from spawn) and `(85.8, -14.7, 172.3)` (2 NPCs at 8.1 m, 213 m).

**Route:** the straight line is 149 m at bearing ~19° north of east, and it has to climb from y=-11
to y=+1. The ramp/stairs are not in the evidence; the route uses the village-level villager at
`(-8.55, 1.00, 73.72)` as the first anchor.

```csv
t,H,V,x,z
0,+1,0,-74.50,31.70
1,+1,0,-68.50,31.70
2,+1,0,-62.50,31.70
3,+1,0,-56.50,31.70
4,+1,0,-50.50,31.70
5,+1,0,-44.50,31.70
6,+1,0,-38.50,31.70
7,+1,0,-32.50,31.70
8,+1,0,-26.50,31.70
9,+1,0,-20.50,31.70
10,+1,0,-14.50,31.70
11,0,+1,-8.55,31.75
12,0,+1,-8.55,37.75
13,0,+1,-8.55,43.75
14,0,+1,-8.55,49.75
15,0,+1,-8.55,55.75
16,0,+1,-8.55,61.75
17,0,+1,-8.55,67.75
18,+1,0,-8.52,73.72
19,+1,0,-2.52,73.72
20,+1,0,3.48,73.72
21,+1,0,9.48,73.72
22,+1,0,15.48,73.72
23,+1,0,21.48,73.72
24,+1,0,27.48,73.72
25,+1,0,33.48,73.72
26,+1,0,39.48,73.72
27,+1,0,45.48,73.72
28,+1,0,51.48,73.72
29,+1,0,57.48,73.72
30,+1,0,63.48,73.72
31,0,+1,66.80,76.40
# 31.6s, ends (66.80, 79.90)
```

Runner form:

```json
{ "action": "walk", "direction": "right", "seconds": 11 },
{ "action": "walk", "direction": "up",    "seconds": 7  },
{ "action": "walk", "direction": "right", "seconds": 12.6 },
{ "action": "walk", "direction": "up",    "seconds": 1  }
```

The first leg is the risky one: the height change of +12 m has to happen somewhere between x=-74.5
and x=-8.55, and the table assumes it does not bend the path. If `y` is still -11 at `t=10`, stop at
x≈-14.5 and search north/south for the ramp.

**Unblocks:** S3 `actors>1` on both sides and the kill assertions, which today fail because the
party never leaves the spawn (best recorded run: `max actors=1`).

---

### 5.3 R3 — nearest known chest candidate

**Target:** interactable `98940bbb-ced8-4cd8-93d5-0d38921f798d` at `(25.00, -2.94, -295.28)`,
342 m from spawn. **This is a candidate, not a proven chest.** It is the nearest of the three
`UniqueID`-bearing interactables and the only one at the higher (-2.94) level.

**Route:** a landmark chain so every leg ends on something the logs have seen:

```
P0 (-74.50,-11.00, 31.70)
 → N1 villager  (-17.25,-14.00,-136.06)   177 m
 → N2 villager  ( 45.42, -9.00,-134.11)    63 m
 → S2 savepoint ( 88.30,-15.00,-132.50)    43 m
 → T1 trigger   ( 82.00, -9.50,-196.61)    64 m
 → C1 98940bbb  ( 25.00, -2.94,-295.28)   114 m
                          straight-line total 461 m
                          axis-travel total   560 m ≈ 93 s at 6 u/s
```

Straight-line distance under-states the timed route: a binary-axis bot walks Manhattan distance, not
Euclidean. The CSV below is Manhattan, which is why it ends at 93.4 s and not 77 s.

```csv
t,H,V,x,z
0,+1,0,-74.50,31.70
1,+1,0,-68.50,31.70
2,+1,0,-62.50,31.70
3,+1,0,-56.50,31.70
4,+1,0,-50.50,31.70
5,+1,0,-44.50,31.70
6,+1,0,-38.50,31.70
7,+1,0,-32.50,31.70
8,+1,0,-26.50,31.70
9,+1,0,-20.50,31.70
10,0,-1,-17.25,28.95
11,0,-1,-17.25,22.95
12,0,-1,-17.25,16.95
13,0,-1,-17.25,10.95
14,0,-1,-17.25,4.95
15,0,-1,-17.25,-1.05
16,0,-1,-17.25,-7.05
17,0,-1,-17.25,-13.05
18,0,-1,-17.25,-19.05
19,0,-1,-17.25,-25.05
20,0,-1,-17.25,-31.05
21,0,-1,-17.25,-37.05
22,0,-1,-17.25,-43.05
23,0,-1,-17.25,-49.05
24,0,-1,-17.25,-55.05
25,0,-1,-17.25,-61.05
26,0,-1,-17.25,-67.05
27,0,-1,-17.25,-73.05
28,0,-1,-17.25,-79.05
29,0,-1,-17.25,-85.05
30,0,-1,-17.25,-91.05
31,0,-1,-17.25,-97.05
32,0,-1,-17.25,-103.05
33,0,-1,-17.25,-109.05
34,0,-1,-17.25,-115.05
35,0,-1,-17.25,-121.05
36,0,-1,-17.25,-127.05
37,0,-1,-17.25,-133.05
38,+1,0,-14.26,-136.06
39,+1,0,-8.26,-136.06
40,+1,0,-2.26,-136.06
41,+1,0,3.74,-136.06
42,+1,0,9.74,-136.06
43,+1,0,15.74,-136.06
44,+1,0,21.74,-136.06
45,+1,0,27.74,-136.06
46,+1,0,33.74,-136.06
47,+1,0,39.74,-136.06
48,0,+1,45.42,-135.74
49,+1,0,49.79,-134.11
50,+1,0,55.79,-134.11
51,+1,0,61.79,-134.11
52,+1,0,67.79,-134.11
53,+1,0,73.79,-134.11
54,+1,0,79.79,-134.11
55,+1,0,85.79,-134.11
56,-1,0,86.42,-132.50
57,0,-1,82.00,-134.08
58,0,-1,82.00,-140.08
59,0,-1,82.00,-146.08
60,0,-1,82.00,-152.08
61,0,-1,82.00,-158.08
62,0,-1,82.00,-164.08
63,0,-1,82.00,-170.08
64,0,-1,82.00,-176.08
65,0,-1,82.00,-182.08
66,0,-1,82.00,-188.08
67,0,-1,82.00,-194.08
68,-1,0,78.53,-196.61
69,-1,0,72.53,-196.61
70,-1,0,66.53,-196.61
71,-1,0,60.53,-196.61
72,-1,0,54.53,-196.61
73,-1,0,48.53,-196.61
74,-1,0,42.53,-196.61
75,-1,0,36.53,-196.61
76,-1,0,30.53,-196.61
77,0,-1,25.00,-197.08
78,0,-1,25.00,-203.08
79,0,-1,25.00,-209.08
80,0,-1,25.00,-215.08
81,0,-1,25.00,-221.08
82,0,-1,25.00,-227.08
83,0,-1,25.00,-233.08
84,0,-1,25.00,-239.08
85,0,-1,25.00,-245.08
86,0,-1,25.00,-251.08
87,0,-1,25.00,-257.08
88,0,-1,25.00,-263.08
89,0,-1,25.00,-269.08
90,0,-1,25.00,-275.08
91,0,-1,25.00,-281.08
92,0,-1,25.00,-287.08
93,0,-1,25.00,-293.08
# 93.4s, ends (25.00, -295.28)
```

Waypoints and heights (the table above assumes the floor follows the straights; it will not):

| Waypoint | x | y | z | What it is |
|---|---|---|---|---|
| P0 | -74.50 | -11.00 | 31.70 | spawn |
| N1 | -17.25 | -14.00 | -136.06 | villager |
| N2 | 45.42 | -9.00 | -134.11 | villager |
| S2 | 88.30 | -15.00 | -132.50 | savepoint |
| T1 | 82.00 | -9.50 | -196.61 | PlayerInteractionTrigger |
| C1 | 25.00 | -2.94 | -295.28 | `98940bbb…` |

Runner form:

```json
{ "action": "walk", "direction": "right", "seconds": 10.8 },
{ "action": "walk", "direction": "down",  "seconds": 28.0 },
{ "action": "walk", "direction": "right", "seconds": 10.4 },
{ "action": "walk", "direction": "up",    "seconds": 0.3  },
{ "action": "walk", "direction": "right", "seconds": 7.1  },
{ "action": "walk", "direction": "up",    "seconds": 0.3  },
{ "action": "walk", "direction": "left",  "seconds": 1.1  },
{ "action": "walk", "direction": "down",  "seconds": 10.7 },
{ "action": "walk", "direction": "left",  "seconds": 9.5  },
{ "action": "walk", "direction": "down",  "seconds": 16.4 }
```

**Unblocks:** S4's chest acceptance — *only if a `Chest` is what sits at C1*. The runner must
confirm the type before claiming anything: interact and read the object type (the S4 `story:` log or
a one-off dump).

---

### 5.4 R4 — nearest known lever candidate

**Target:** `6d61df74-95da-415f-ab62-20feb03136b7` at `(37.50, -8.00, -334.00)`, 4.0 m west of the
`PlayerInteractionTrigger` at `(41.50, -7.50, -334.20)`. That 4 m pairing is the best lever signal
we have: an interactive story object sitting inside its own prompt trigger. Alternative:
`e5da03bc-c282-4599-bb25-2f12f698aaa2` at `(24.71, -7.94, -333.83)`, 12.8 m west of L1 (16.8 m
west of T2) on the same floor.

**Route:** same chain to T1, then straight south to the lower floor's trigger T2, then 4 m west.

```
P0 → N1 → N2 → S2 → T1  (as R3, ~67 s of walking)
 → T2 trigger (41.50,-7.50,-334.20)   143 m
 → L1 6d61df74 (37.50,-8.00,-334.00)    4 m
                          straight-line total 495 m
                          axis-travel total   587 m ≈ 98 s at 6 u/s
```

```csv
t,H,V,x,z
0,+1,0,-74.50,31.70
1,+1,0,-68.50,31.70
2,+1,0,-62.50,31.70
3,+1,0,-56.50,31.70
4,+1,0,-50.50,31.70
5,+1,0,-44.50,31.70
6,+1,0,-38.50,31.70
7,+1,0,-32.50,31.70
8,+1,0,-26.50,31.70
9,+1,0,-20.50,31.70
10,0,-1,-17.25,28.95
11,0,-1,-17.25,22.95
12,0,-1,-17.25,16.95
13,0,-1,-17.25,10.95
14,0,-1,-17.25,4.95
15,0,-1,-17.25,-1.05
16,0,-1,-17.25,-7.05
17,0,-1,-17.25,-13.05
18,0,-1,-17.25,-19.05
19,0,-1,-17.25,-25.05
20,0,-1,-17.25,-31.05
21,0,-1,-17.25,-37.05
22,0,-1,-17.25,-43.05
23,0,-1,-17.25,-49.05
24,0,-1,-17.25,-55.05
25,0,-1,-17.25,-61.05
26,0,-1,-17.25,-67.05
27,0,-1,-17.25,-73.05
28,0,-1,-17.25,-79.05
29,0,-1,-17.25,-85.05
30,0,-1,-17.25,-91.05
31,0,-1,-17.25,-97.05
32,0,-1,-17.25,-103.05
33,0,-1,-17.25,-109.05
34,0,-1,-17.25,-115.05
35,0,-1,-17.25,-121.05
36,0,-1,-17.25,-127.05
37,0,-1,-17.25,-133.05
38,+1,0,-14.26,-136.06
39,+1,0,-8.26,-136.06
40,+1,0,-2.26,-136.06
41,+1,0,3.74,-136.06
42,+1,0,9.74,-136.06
43,+1,0,15.74,-136.06
44,+1,0,21.74,-136.06
45,+1,0,27.74,-136.06
46,+1,0,33.74,-136.06
47,+1,0,39.74,-136.06
48,0,+1,45.42,-135.74
49,+1,0,49.79,-134.11
50,+1,0,55.79,-134.11
51,+1,0,61.79,-134.11
52,+1,0,67.79,-134.11
53,+1,0,73.79,-134.11
54,+1,0,79.79,-134.11
55,+1,0,85.79,-134.11
56,-1,0,86.42,-132.50
57,0,-1,82.00,-134.08
58,0,-1,82.00,-140.08
59,0,-1,82.00,-146.08
60,0,-1,82.00,-152.08
61,0,-1,82.00,-158.08
62,0,-1,82.00,-164.08
63,0,-1,82.00,-170.08
64,0,-1,82.00,-176.08
65,0,-1,82.00,-182.08
66,0,-1,82.00,-188.08
67,0,-1,82.00,-194.08
68,-1,0,78.53,-196.61
69,-1,0,72.53,-196.61
70,-1,0,66.53,-196.61
71,-1,0,60.53,-196.61
72,-1,0,54.53,-196.61
73,-1,0,48.53,-196.61
74,-1,0,42.53,-196.61
75,0,-1,41.50,-201.58
76,0,-1,41.50,-207.58
77,0,-1,41.50,-213.58
78,0,-1,41.50,-219.58
79,0,-1,41.50,-225.58
80,0,-1,41.50,-231.58
81,0,-1,41.50,-237.58
82,0,-1,41.50,-243.58
83,0,-1,41.50,-249.58
84,0,-1,41.50,-255.58
85,0,-1,41.50,-261.58
86,0,-1,41.50,-267.58
87,0,-1,41.50,-273.58
88,0,-1,41.50,-279.58
89,0,-1,41.50,-285.58
90,0,-1,41.50,-291.58
91,0,-1,41.50,-297.58
92,0,-1,41.50,-303.58
93,0,-1,41.50,-309.58
94,0,-1,41.50,-315.58
95,0,-1,41.50,-321.58
96,0,-1,41.50,-327.58
97,0,-1,41.50,-333.58
# 97.8s, ends (37.50, -334.00)
```

Runner form ends with:

```json
{ "action": "walk", "direction": "left", "seconds": 0.7 }
```

...and for `e5da03bc` instead:

```json
{ "action": "walk", "direction": "left", "seconds": 2.8 },
{ "action": "walk", "direction": "up",   "seconds": 0.1 }
```

**Unblocks:** S4's lever acceptance — *only if a `Lever` is at L1*. Verify the type on arrival.

---

## 6. What the runner has to add before any of this executes

The routes are specified at the layer the project already uses (`tools/qa-three-client.py:34`:
`walk` with `direction` + `seconds`), but **the current build cannot execute them**. Exact gaps,
all in `src/` (which this task forbids me to edit):

| Gap | Where | Effect |
|---|---|---|
| Local vertical is forced to 0 | `RewiredInput.cs:63` `return remote ? InputSync.AxisY : 0f;` | every `up`/`down` step is a no-op today; only R1 works |
| The bot is hard-coded to one 4 s left walk | `InputSync.cs:103-131` (`return walking ? -1f : 0f`) | `direction`/`seconds` in a scenario are inert; there is no segment table |
| Local bot cannot press any button | `RewiredInput.cs:74` `if (!remote) return null;` | walking to a chest/lever is not enough — the local body cannot press `Interact` to open it |
| Position is logged every 3 s, not every 1 s, under `SOSO_SCRIPT_MOVE` | `GameSync.cs:139` | the per-second checkpoint cannot be read from the log without either `=1` s here or a `bot: checkpoint` line |
| No checkpoint servo | — | a pure timed walk will drift and stick; the runner should compare `local.Position` to the table and re-steer |

Minimal runner: a segment table (`direction`, `seconds`) driving `InputSync` for the **local**
player, `Vertical` returned for the local player, a scripted `Interact` press edge for the local
player, and a 1 Hz checkpoint line. None of that changes the wire protocol or `src/` semantics.

Until that exists, R1 can be run with the current build by setting `SOSO_SCRIPT_MOVE=1` only if the
walk direction is flipped to `+1` — which is a one-line change at `InputSync.cs:131`.

---

## 7. Not found in this scene — and where the earliest one is

| Target | Status in `Mooncradle_Art` | Earliest scene that has one |
|---|---|---|
| **Chest** | **Not proven.** No object is identified as a `Chest`. Three `UniqueID` interactables are candidates; nearest is 342 m away, and the 20-name log cap means an unlogged chest may be closer. | **Cannot be named from files.** See below. |
| **Lever** | **Not proven.** Same three candidates; `6d61df74…` is the best guess (4.0 m from its own prompt trigger). | **Cannot be named from files.** |
| **EncounterTrigger** | Not directly enumerated (`SOSO_DUMP_TRIGGERS` never run), but a real field `Enemy` sits 8.5 m from spawn and `EnemyEncounterTrigger` is the enemy-side class. | Not needed if R1 works; confirm with `SOSO_DUMP_TRIGGERS=1`. |
| **Several actors** | **Found** (three separate spots; plaza is nearest). | n/a |

Why the "earliest scene" column is empty and not guessed:

1. Scene contents are Unity asset data. The only copy is under `D:\Games\Sea of Stars` (via the
   `D:\sos-game\SeaOfStars_Data` symlink), which this task forbids touching; there is no
   AssetRipper/AssetStudio output anywhere in the repo (`local/dump` is Il2CppDumper output only).
2. The assemblies carry no scene list. `LevelDefinition.sceneList` is a `ScriptableObject` field;
   the string `Mooncradle` does not occur in `dump.cs`, `script.json` or `stringliteral.json`.
3. The save stores only opaque GUIDs: slot 0 → level `304315e8f18ddf149a746e9ecb9db201` (not present
   in the binary's literals), slot 99 → level `bfe9060167f8f0b42ac1c56a554f16a5`.

Three ways to fill the column without an asset read:

- **Try slot 99 first.** `SOS_SaveDataIndex.sos` lists exactly two slots, `99` and `0`. Slot 99's
  checkpoint is `(13.98, 0.00, 3.61)` with level GUID `bfe90601…`, and that GUID *is* a hard-coded
  literal sitting immediately beside `EditModeScenes` and `LevelDefinition` in `GameAssembly.dll`
  (`stringliteral.json` @ `0x383F6C0`–`0x383F800`). That is a developer/edit-mode level — the most
  likely place to find a live chest and lever. Load it with `SOSO_LOAD_SLOT=99` and dump.
- **Run the existing dump.** `SOSO_DUMP_TRIGGERS=1` (`TriggerDump.cs:20`) prints every
  `EncounterTrigger` with position, active/enabled and radius, once per 10 s. It does not cover
  chests/levers.
- **Extend the dump once** (read-only, ~10 lines beside `TriggerDump`): print `Chest`/`LootTrigger`
  and `Lever` with `uniqueID.guid`, `isLooted`/`toggledOn`, position and active state. That single
  log line answers both "is there a chest" and "which candidate is which", and it is the only
  reliable way to fill the column.

**[INFERENCE], unverified:** the first dungeon after the Mooncradle prologue is where a chest and a
lever first co-exist. I could not verify its name — web search was unavailable in this session, and
its internal scene asset name would still require the dump above. Do not put it in a test plan as
fact.

---

## 8. Confidence and what would change the answer

| Claim | Confidence | What would break it |
|---|---|---|
| Spawn is `(-74.50,-11.00,31.70)` | **High** — save checkpoint + every run's `sync:` line | none plausible |
| Enemy at `(-66.08,-11,30.78)`, 8.5 m east | **High** — identical in every run's actor log | enemy patrolling away before the run |
| Walking into it starts a battle | **Medium** — standard Sea of Stars entry, `EnemyEncounterTrigger` exists, trigger never dumped | the trigger is disabled in this story state |
| Plaza has ≥3 NPCs within 32 m | **High** — positions stable across runs | story state removes villagers |
| The plaza is reachable by the R2 steps | **Low** — 12 m height change, no path evidence | a wall/cliff where the table walks |
| The three GUID objects include a chest and a lever | **Medium** for the objects being GPI story objects; **Low** for which is which | any one is a third object type |
| C1 is 342 m away | **High** for distance | an unlogged closer object exists (cap, §3.3) |
| `Vertical = +1` is +z | **Medium** — project convention, never executed | axis inverted in this build |
| Ground speed is 6.0 u/s | **Low** — lower bound from a cutscene | player run speed differs; calibrate on R1 |

---

## 9. Reproduction

Everything above can be re-derived without launching the game:

```powershell
# scene, spawn, all actor/interactable positions
Get-ChildItem D:\seaofstars-online\local\qa\*.log |
  Select-String -Pattern 'coop: entered map|actorsync: actor key=|sync: t=' |
  ForEach-Object { $_.Line } | Sort-Object -Unique

# save facts (JSON after a short binary header)
python -I -c "import json;b=open(r'local/save-backup-pre-two-client/SOS_SaveSlot0.sos','rb').read();d=json.loads(b[b.find(b'{'):]);print(d['checkpointData']);print(d['progressionSaveData']['openedChests'])"

# component types (Cecil ships in BepInEx core)
Add-Type -Path 'D:\sos-game\BepInEx\core\Mono.Cecil.dll'
$asm=[Mono.Cecil.AssemblyDefinition]::ReadAssembly('D:\sos-game\BepInEx\interop\Assembly-CSharp.dll')
$asm.MainModule.GetType('Chest').FullName        # Chest : LootTrigger : InteractiveObject
$asm.MainModule.GetType('Lever').BaseType.FullName
$asm.MainModule.GetType('EncounterTrigger').Fields | ForEach-Object { $_.Name }

# checkpoint timings were generated at V=6.0 with axis-pure segments; regenerate by
# replacing 6.0 in the small generator (duration = |delta| / V) after calibrating on R1.
```

Log citations used here, all in `D:\seaofstars-online\local\qa\`:

- `C-guest-20261120-190636.guest.log:68-78` — scene, all 8 interactables, enemy
- `C-guest-20261120-190636.guest.log:97,101` — spawn `(-14.17,-12,35.89)` → `(-74.50,-11,31.70)`
- `A-20261120-193651.guest.log` (17:37:40–17:37:44) — the only scripted player walk; `Horizontal=-1` → `-x`
- `A-20261120-193651.host.log:46,86` — intro walk covers 60.3 m in ≤10 s (speed lower bound)
- `local/save-backup-pre-two-client/{SOS_SaveSlot0.sos,SOS_SaveSlot99.sos,SOS_SaveDataIndex.sos}` — checkpoint, level GUIDs, `openedChests: []`, empty GPI
