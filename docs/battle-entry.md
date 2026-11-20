# Battle entry: Mooncradle `Encounter_KidsFight`

Gate D needs a battle the game starts itself, so `EncounterSync` can observe a start, snapshot
participants and turn order, and mirror one damage application. This page gives the trigger map,
the walking route, the runner command, and the assertions to accept.

All coordinates in this page come from the shipped scene bundles
(`StreamingAssets/aa/StandaloneWindows64/abf1f4ca3fae9b611b75814026b5eb0a.bundle`, CAB-4b37 =
`Mooncradle_Gameplay`) and from the save in `Mooncradle_Art` (spawn `(-74.50, -11.00, 31.70)`).
They are not guesses from screenshots.

## TL;DR

| Item | Value |
|---|---|
| Active scene | `Mooncradle_Art`; `Mooncradle_Gameplay` is loaded additively and holds all triggers |
| Save spawn | `(-74.50, -11.00, 31.70)` — the `GPI_SavePoint_Cave` save point |
| Nearest `EncounterTrigger` | `ENCOUNTER_STUFF/Encounter_KidsFight/Enemies/GarlTrainingDummy/CharacterOffset/HurtOffset/EncounterTrigger` at `(-66.08, -11.00, 30.78)`; component enabled, but its GameObject is inactive in the scene file and the encounter is `manualTrigger=1` (`activeInHierarchy` in the run decides) |
| Distance | `8.47` units on x/z |
| Hitbox | `BoxCollider`, trigger, enabled, world AABB `x[-66.99,-65.18] y[-10.80,-7.99] z[30.28,31.28]` |
| Encounter | `ENCOUNTER_STUFF/Encounter_KidsFight`, `manualTrigger=1`, one enemy slot (Garl training dummy), two player slots |
| Route | east to `x=-67.30` at the spawn z, then a short south-east leg to `(-66.55, 31.05)` |
| Runner command | `powershell -ExecutionPolicy Bypass -File tools\two-client.ps1 -Clients 2 -BattleEntry -Qa` |

## Trigger map (`Mooncradle_Gameplay`)

Ten `EncounterTrigger` components exist. The table is sorted by distance from the save spawn.
`activeSelf`/`hier` are serialized scene values; `comp` is the component's `m_Enabled`, `flag` is
the script's public `active` field. The collider size is the world-space box on the trigger object.

| Path (abbreviated) | World pos | Dist | comp | flag | activeSelf | hier | Encounter | manual |
|---|---|---|---|---|---|---|---|---|
| `.../Encounter_KidsFight/Enemies/GarlTrainingDummy/.../EncounterTrigger` | -66.08, -11.00, 30.78 | 8.47 | yes | yes | **no** | **no** | `Encounter_KidsFight` | yes |
| `.../Tutorials/Brugaves/TutoTrainingCroube/.../EncounterTrigger` | -18.50, -14.00, -133.51 | 174.45 | yes | yes | yes | **no** | `KOTutorialEncounter` | yes |
| `.../Tutorials/Brugaves/BrugavesTuto/.../EncounterTrigger` | -16.75, -14.00, -133.26 | 174.78 | yes | yes | **no** | **no** | - | - |
| `.../Tutorials/Erlina/ErlinaTuto/.../EncounterTrigger` | 33.00, 7.00, 193.65 | 194.38 | yes | yes | **no** | **no** | - | - |
| `.../Encounter_WYRD/Enemies/WYRD/.../EncounterTrigger` | 82.02, 3.00, -190.12 | 271.49 | yes | yes | yes | **no** | `Encounter_WYRD` | yes |
| `.../ENC_02 (Ambush)/Enemies/TrainingCroube04/.../EncounterTrigger` | 26.90, -3.00, -309.50 | 355.95 | yes | yes | yes | **no** | `ENC_02 (Ambush)` | yes |
| `.../ENC_02 (Ambush)/Enemies/TrainingCroube03/.../EncounterTrigger` | 24.00, -3.00, -311.10 | 356.67 | yes | yes | yes | **no** | `ENC_02 (Ambush)` | yes |
| `.../ENC_02 (Ambush)/Enemies/TrainingCroube05/.../EncounterTrigger` | 29.00, -3.00, -311.00 | 357.99 | yes | yes | yes | **no** | `ENC_02 (Ambush)` | yes |
| `.../ENC_01 (Bridge)/Enemies/TrainingCroube01/.../EncounterTrigger` | 28.30, -13.00, -334.00 | 379.87 | yes | yes | yes | **no** | `ENC_01 (Bridge)` | yes |
| `.../ENC_01 (Bridge)/Enemies/TrainingCroube02/.../EncounterTrigger` | 37.50, -13.00, -334.20 | 382.66 | yes | yes | **no** | **no** | `ENC_01 (Bridge)` | yes |

The trigger type has **no radius/range field** (`active`, `encounter`, `introOverride`,
`outroOverride`, behaviour/timeline lists only). The hitbox is the sibling `BoxCollider`; for the
dummy it is `center=(0,1.60,0) size=(1.81,2.81,1.00)` in local space.

How this map was obtained (no game launch, no save files touched): the Addressables bundle
`StandaloneWindows64/abf1f4ca3fae9b611b75814026b5eb0a.bundle` contains four Mooncradle scenes as
CABs; `CAB-4b37…` (9006 objects) is `Mooncradle_Gameplay`. MonoBehaviour typetree 167 is
`EnemyEncounterTrigger`, 34 is `Encounter`; transforms were composed up the `m_Father` chain to
world positions. The spawn `(-74.50,-11.00,31.70)` is the position every prior run logged after
`coop: entered map 'Mooncradle_Art'`.

`Encounter` objects in the same scene (12; positions used when the host snapshots the start):

| Path | World pos | manual | activeSelf |
|---|---|---|---|
| `.../Encounter_KidsFight` | -68.92, -11.00, 30.50 | yes | yes |
| `.../Encounter_WYRD` | 78.63, -10.50, -194.57 | yes | yes |
| `.../ENC_01 (Bridge)` | 32.90, -13.00, -340.90 | yes | **no** |
| `.../ENC_02 (Ambush)` | 26.00, -3.00, -306.80 | yes | **no** |
| `.../Tutorials/Brugaves/{KOTutorial,TimedBlocks,TimedHits,TimedHitsSecond,Rounds,TimedBlocksSecond}TutorialEncounter` | -16.54, -12.02, -138.40 | yes | yes |
| `.../Tutorials/Erlina/{SpellLocks,ManaRegen}TutorialEncounter` | 32.73, 7.00, 187.72 | yes | yes |

### Is any of them enabled at load?

In the serialized scene, **none**: every one of the ten trigger objects is inactive, either on the
trigger GameObject itself (Garl dummy, Brugaves/Erlina tutorial dummies) or on its story container
(`WYRD`, `ENC_01 (Bridge)`, `ENC_02 (Ambush)`). `Encounter_KidsFight` is itself active and its
`Encounter` component is enabled, but:

* the dummy's `EncounterTrigger` child is `activeSelf=false` — walking into its collider does
  nothing until the game enables it;
* the `Encounter` has `manualTrigger=1`, so its start is the story's call, not a touch;
* the same `Encounter` carries a second, disabled `BoxCollider` `size=(26.67,1.00,20.00)` covering
  `x[-82.25,-55.58] z[20.50,40.50]` — the village-centre zone the tutorial graph can enable. The
  save spawn `(-74.50, 31.70)` is already inside that x/z rectangle, so if the story enables the
  zone on load the fight starts before the route moves; the driver checks `BattleActive()` first.

So the offline truth is: **Mooncradle_Art contains no `EncounterTrigger`; the nearest trigger lives
in the additive `Mooncradle_Gameplay` and is story-gated at load.** The runtime probe below is the
arbiter — it prints `activeInHierarchy` for every trigger, including the inactive ones that
`FindObjectsOfType` cannot see. That is exactly why the old scan reported zero encounters.

If the first run's probe prints `activeInHierarchy=0`, then for this save there is **no reachable
trigger in Mooncradle_Art**: the only nearby encounter is the KidsCavern tutorial (manual, 8.47
units), and the nearest touch-triggered encounters are the Brugaves/Erlina tutorials (174–194
units) and `ENC_01/02` (356–383 units), all still in `Mooncradle_Gameplay`. A save further along, or
the story's own cutscene trigger, is required. Do not report a walked-in battle in that case.

## Route

The corridor from the save point to the dummy is open: the only colliders between `x=-74.5` and
`x=-66.5` at `z≈31` are the floor (`COL_NoJump`, top at `y=-14`) and the save point behind the
spawn. The dummy's body mesh (`GarlCol`, `x≈-65.83`) is east of the stop point.

The driver (`BattleEntry.cs`, `SOSO_BATTLE_ROUTE=1`) waits for `PlayerDefaultState`, idles 8 s
(`SOSO_BATTLE_ROUTE_DELAY`), then:

| Leg | Target | Axis | Distance | Time at 1.6 u/s |
|---|---|---|---|---|
| 1 | `(-67.30, spawn.z)` = `(-67.30, 31.70)` | `+x` | 7.20 | ≈4.5 s |
| 2 | `(-66.55, 31.05)` | `+x, -z` (diagonal) | ≈0.97 | ≈0.6 s |
| 3 | hold at trigger | `(0,0)` | — | 4 s wait, then Interact |

The box on the dummy is entered at `x≈-66.99`; the final point `(-66.55, 31.05)` is inside
`x[-66.99,-65.18] z[30.28,31.28]`. The driver uses position feedback (not pure open-loop timing),
so a wrong movement speed changes the duration, not the destination.

Every second during leg 1/2 it logs one line:

```
route: t=… phase=walk wp=0 pos=(-72.34,-11.00,31.70) target=(-67.30,31.70) dist=5.04 axis=(1.00,0.00)
```

A miss is visible as the distance not falling, then:

```
route: stalled … stall=1
route: route done … reason='stalled three times'
```

or, when contact never happens:

```
route: no contact after 4s; trying Interact at (-66.55,-11.00,31.05)
route: interact press 1 … 8
route: route done … reason='no encounter after 8 Interact presses'
```

When the walk works the line is `route: battle started … reason='encounter observed while walking'`;
when it does not, `route: route done … reason='no encounter after 8 Interact presses'`. The reason
string is the plain answer to "did the walk work".

Once `EncounterPlayersManager.CurrentPlayer` or the leader's `CurrentEncounter` is live, the driver
stops moving and emits `route: battle started t=… reason='encounter observed while walking' pos=…`.
In the battle phase it pulses Interact every 1.2 s (up to 20) so a basic attack and its timed hit
can land; it logs `route: battle press N`.

## Probe

`SOSO_DUMP_TRIGGERS=1` (both copies) logs, every 5 s (`SOSO_DUMP_TRIGGERS_EVERY`):

```
probe: scene='Mooncradle_Art' player=(-74.50,-11.00,31.70) state=PlayerDefaultState/Grounded
probe: triggers loaded=10 inScene=10 activeInHierarchy=N player=(…)
probe: [0] trigger path='…/GarlTrainingDummy/…/EncounterTrigger' scene='Mooncradle_Gameplay'
        pos=(-66.08,-11.00,30.78) dist=8.47 compEnabled=True goActive=False hierActive=False
        activeFlag=True collider=BoxCollider center=(-66.08,-9.40,30.78)
        extents=(0.91,1.41,0.50) isTrigger=True enabled=True encounter='Encounter_KidsFight' manual=True
probe: encounters loaded=12 inScene=12 running=0
probe: [0] probe: encounter path='…/Encounter_KidsFight' … running=False done=False manual=True players=1 enemies=1
probe: party leader='ZALE' state=PlayerDefaultState/Grounded currentEncounter='-'
```

It is a read-only reflection dump (`Resources.FindObjectsOfTypeAll`, so inactive objects are
included). It never sets, moves or starts anything. The only Harmony seams added are a postfix on
the plugin's own `Ticker.Update` (tick driver) and, while `SOSO_BATTLE_ROUTE=1`, the Rewired
`GetAxis`/`GetButton` getters for the local player — the same layer `SOSO_SCRIPT_MOVE` uses.

## Runner command

Build first (the csproj deploys the DLL into `D:\sos-game` automatically):

```powershell
& "D:/New folder (2)/popcoop/tools/dotnet/dotnet.exe" build src/SeaOfStarsOnline -c Release
```

Then, from the repo root:

```powershell
powershell -ExecutionPolicy Bypass -File tools\two-client.ps1 -Clients 2 -BattleEntry -Qa
```

What that sets: mock transport, `SOSO_LOAD_SLOT=0`, host player index 0, guest index 1, host
`SOSO_BATTLE_ROUTE=1`, both `SOSO_DUMP_TRIGGERS=1`, `SOSO_SCRIPT_MOVE=0`. It backs up the owner's
saves first, restores them at the end, never focuses a window, and runs `qa-battle.py
--require-probe` on the two live `plugin.log` files.

Real-Steam variant: `tools\two-client.ps1` is the prepared harness; `run-lab.ps1` does not pass the
two new env vars, so it cannot be used for this gate without adding them to its host launch. The
mock pair exercises the same `EncounterSync` code path and is the intended Gate D command.

## Assertions (`tools/qa-battle.py`)

The script parses only `plugin.log` lines and exits non-zero on any failure:

1. host entered a battle — `encounter: start epoch=… name=… participants=[…] turnOrder=[…]`;
2. guest applied it — `encounter: start from host …` and `encounter: apply done '…'`;
3. names and epochs match;
4. participant lists are identical and contain at least one `P:` and one `E:`;
5. turn orders are identical, non-empty, and cover the participant set;
6. host emitted at least one `combat: hit actor='…' dmg=… seq=…`;
7. guest emitted at least one `combat: hp actor='…' … seq=…`;
8. the first host hit has `dmg>0` and a guest `combat: hp` with the **same actor and seq**, with
   `hp < max` (one damage application, not just a snapshot);
9. no duplicate hit `seq` on the host; duplicate hp lines on the guest are allowed and counted;
10. with `--require-probe`, both sides printed `probe: triggers loaded=N inScene=N
    activeInHierarchy=N` with `loaded>0` and `inScene>0`, and the host scene starts with
    `Mooncradle`;
11. if the host has route lines, it must contain `route: battle started` (and ideally
    `route: at trigger`).

A pass prints one `PASS` line per assertion and ends with:

```
PASS  participants match: host=['P:ZALE', 'P:VALERE', 'E:0:GARL'] guest=[…]
PASS  turn order matches: host=['P:ZALE', 'P:VALERE', 'E:0:GARL'] guest=[…]
PASS  first damage application reached the peer: host actor='E:0:GARL' dmg=… seq=…; guest matches=[…]
RESULT: PASS (13/13)
```

## What to do if the first run fails

| Symptom in `host.log` | Meaning | Next step |
|---|---|---|
| `probe: triggers … activeInHierarchy=0` | this save's story has not enabled any trigger | do not claim a walked-in battle; try a save further in the story, or the story's own cutscene |
| `route: at trigger` then `reason='no encounter after 8 Interact presses'` | reached the dummy, trigger still inactive | the KidsFight is `manualTrigger=1`; the story must start it. Report blocked, do not force it |
| `route: route done reason='stalled three times'` | collision/route wrong | check `probe: [0] … pos` in the log and adjust the waypoints in `BattleEntry.cs` |
| battle starts but no `combat: hit` | no attack was issued | increase the battle press window or check the fight is past the intro |
| guest has `encounter: start from host` but no `apply done` | `ApplyStart` failed | read the following `encounter: apply failed` line; that is an `EncounterSync` bug, not a route bug |

## Forced entry (debug activation) — what it does and does not prove

`SOSO_DEBUG_ACTIVATE_TRIGGERS=1` (route or scenario run required, logs `debug: activated <path>`,
only triggers whose component path contains `GarlTrainingDummy`) turns the one inactive trigger on so
contact can fire. Use it only to exercise **combat sync**: the acceptance bar for a forced run is
"combat sync, forced entry", and the report/artifact must say so. It proves nothing about
trigger/contact behaviour — the game's own story gate (whether and when that trigger activates) is
untested, and trigger-driven entry stays open as its own item.

Observed on the Mooncradle training save (build `7353eb9`): activation + contact starts the encounter
(`route: battle started reason='encounter observed while walking'`, `encounter: start epoch=1
name='Encounter_KidsFight'`), but the encounter stays `players=0 enemies=0`, `stack=0`,
`participants=[]` while `Interact`/`UI_Confirm` presses are sent to it. That is a save/story state
(tutorial intro not reached), not a mod bug; use a save past the tutorial for the combat-sync gate.
The empty start snapshot makes the peer's `ApplyStart` throw `ArgumentOutOfRangeException`; the peer
logs it instead of desyncing silently, and must eventually refuse empty-participant snapshots.

## Forced encounter (SOSO_DEBUG_FORCE_ENCOUNTER=Name)

When no reachable encounter can start on its own (this save: the KidsFight trigger is inactive and
the tutorial never builds a party), a labelled debug path starts a named encounter through the game's
own `Encounter.InitiateEncounter(PlayerPartyCharacter)`. It only runs when a route or scenario is
active, and every line says so:

```
debug: encounter forced name='Encounter_KidsFight' dist=… entry=forced participants=forced (game InitiateEncounter path)
```

A run forced this way proves **combat sync only**. It does not prove trigger-driven entry, contact
behaviour, or that the game would build the same participant list on its own. `qa-battle.py --forced`
prints the caveat in the RESULT line, and the report must repeat it verbatim.

## Encounter message types (protocol table addition)

| Type | Owner | Meaning |
|---|---|---|
| 16 | EncounterSync | encounter start |
| 17 | EncounterSync | encounter end |
| 18 | EncounterSync | hp event |
| 19 | EncounterSync | combat timing |
| **20** | **EncounterSync** | **start request (peer asks the host; payload: encounter name + position)** |

A connected non-host never broadcasts its own contact encounter: it logs `encounter: local start
suppressed (peer waits for host)` and sends type 20. The host starts the encounter through the game's
own path and the normal start snapshot follows; the peer then logs `apply done`. With no host
connected the peer starts locally (`encounter: local start allowed (no host)`), so solo lab runs work.
If a local start and the host snapshot collide, the running encounter is adopted and the host epoch wins.

Also: in the UI probe, `items=13` is the command list (BattleCommandSelectorItem entries) and
`actors=4` is the battle party (ZALE, VALERE, GARL) plus one enemy (TERN) — not 4 players.
