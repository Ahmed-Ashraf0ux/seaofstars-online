# Actor streaming and one kill

How to make the multi-actor path and one death actually run, and how to read the result out of the
plugin logs. The assertions live in `tools/qa-actor-kill.py`; this page says which scene and
position produce several actors, why the current bot cannot kill anything, and which assertions
today's code can support.

## Run the assertions

```powershell
python -I tools\qa-actor-kill.py --host local\qa\C2-guest-<stamp>.host.log `
                                 --guest local\qa\C2-guest-<stamp>.guest.log
```

Optional: `--key <16-hex>` pins the actor that must die (otherwise the first
`actorsync: actor gone` on the host is used), `--tolerance` (default 1.5 m per axis) and
`--pair-window` (default 5 s between the two status lines that get compared). Exit code 0 only on
`RESULT: PASS`.

## The scene and where to stand

The lab save (`SOSO_LOAD_SLOT=0`) loads **`Mooncradle_Art`**. After the intro, the party stands at
about `(-74.50, -11.00, 31.70)` (host log, `sync: ... pos=`).

An actor streams only when it is **within 32 m of any player** (`SampleRadius = 32f`,
`ActorSync.cs:57`; filter at `ActorSync.cs:818-826`, nearest-player distance at
`ActorSync.cs:1576-1599`). It must also be active, owned by this machine and non-static
(`ActorSync.cs:812-822`). Interactables are streamed only after they move more than 0.1 m from
their spawn (`ActorSync.cs:549-557`), so the savepoints and triggers around the spawn never appear.

Actors observed in that scene (host log of the 2026-11-20 19:06 run; these are the 18 that were
logged before the plugin's 20-new-actor cap — `local=46` includes the interactables):

| Actor | Position | Distance from spawn | Streams at spawn? |
|---|---|---|---|
| Enemy `B49A037DA2999B74` (GUID `289b27e2-…`) | `(-66.08, -11.00, 30.78)` | 8.5 m | **yes** |
| VILLAGER | `(-8.54, 1.00, 73.72)` | 79.1 m | no |
| KID | `(2.33, 5.00, 96.56)` | 101.8 m | no |
| VILLAGER | `(-61.00, -15.00, 134.17)` | 103.4 m | no |
| NPC / VILLAGER | `(18.00, 1.00, 80.00)` / `(53.32, 1.00, 83.63)` | 105.0 / 138.5 m | no |
| VILLAGER pair | `(-24.00, -15.00, 190.00)` / `(-29.02, -15.00, 183.78)` | 158.8 / 166.2 m | no |
| VILLAGER pair | `(78.79, -14.34, 168.12)` / `(92.83, -15.00, 176.39)` | 205.2 / 221.2 m | no |

That is why every run so far reports `actors=1`: the save point is 8.5 m from the only enemy and
the nearest logged NPC is ~79 m away, while the status line proves nothing else dynamic is in range
(`view=1`, `sample=[B49A…@-66.08,-11.00,30.78:e1:o0]`).

To get **at least two** actors in range, stand the party on the plaza at about
**`(66.8, 1.0, 79.9)`**, which is 14.0 m from both VILLAGERs at `(80.33, 1.00, 76.22)` and
`(53.32, 1.00, 83.63)`. Two alternatives with the same property:

| Spot | Actors within 32 m |
|---|---|
| `(66.8, 1.0, 79.9)` — village plaza | 14.0 m and 14.0 m |
| `(-26.5, -15.0, 186.9)` | 4.0 m and 4.0 m |
| `(85.8, -14.7, 172.3)` | 8.1 m and 8.2 m |

It does not matter which player stands there: the radius is measured to the nearest player on
either side, including the peer's pose (`ActorSync.cs:1583-1596`).

**The scripted bot cannot take the party there.** `SOSO_SCRIPT_MOVE=1` holds `Horizontal = -1` for
4 s and nothing else (`InputSync.cs:103-131`); it walks −x from the spawn at x = −74.5, while every
cluster above lies at x ≥ −29. Reaching the plaza needs either a human at the host window or a new
bot action (walk right/waypoints); there is no tool-side option that only reads logs.

## Which action attacks — none at the Rewired layer

Sea of Stars resolves enemy defeats in turn-based battles; the mod reads a battle result
(`CombatTarget.Dead` / `Enemy.IsPermaDeathEnemyDefeated()`, `ActorSync.cs:1071-1082`) or sees the
actor destroyed/inactivated (`ActorSync.cs:1064`). There is no field-attack hook to drive. The
mod's scripted bot substitutes **only movement**:

- `RewiredInput.Axis` substitutes only `Horizontal`/`Vertical` (`RewiredInput.cs:51-67`).
- `RewiredInput.Button` returns `null` for the local player **even when scripted** — "the bot only
  moves; real buttons stay on hardware" (`RewiredInput.cs:74`) — so the local bot cannot press any
  button at all.
- For a remote peer, `Button` substitutes only `Interact`, `HighFive`, `Cancel` and `GameMenu`
  (`RewiredInput.cs:80-104`); `Handles` lists exactly those names (`RewiredInput.cs:107-114`).

So there is **no attack action at the Rewired layer**, and no `Confirm`/menu action either: battle
commands are UI input, and the mod neither maps nor presses them. Even `Interact` is out of reach
for the local bot.

Battle entry is blocked too: `SOSO_DEBUG_ENCOUNTER=1` forces the nearest live `Encounter` through
`Encounter.InitiateEncounter()` (`EncounterSync.cs:276-322`), but `Mooncradle_Art` has no `Encounter`
objects — the flag logs `debug: encounter scan: none in this scene yet` (`EncounterSync.cs:286-290`),
which is the reason recorded in commit `161d16c`.

**Consequence:** a kill cannot be produced by the current headless gate. To produce one today, a
human takes the host window, walks into an enemy and wins the battle (the gate already runs the
host minimized; it can be restored for this one run, then the same artefact collection applies).
A bot-driven kill needs a new path — an attack/`Confirm` press in `RewiredInput.Button` plus a
scripted battle sequence, or a debug "kill nearest enemy" hook. Neither is in the tree, and
`ActorSync.cs` is not the file that is missing.

## Exact log fields behind each assertion

All status fields come from the 5 s line `actorsync: role=…` (`ActorSync.cs:300-342`); samples are
`key@x,y,z:e<epoch>:o<owner>` (`ActorSync.cs:323-338`). Both logs are stamped UTC (`Diag.cs:41`);
the QA pairs the nearest status lines and refuses a pair more than `--pair-window` apart, so a
skewed VM clock fails loudly instead of silently comparing unrelated moments.

| Assertion | Fields / lines |
|---|---|
| both copies in one scene | `scene='Mooncradle_Art'` and `sceneHash=1407330037` in both status lines |
| `actors>1` on each side | `actors=` in the status line (host `actors` = `View.Count`, `ActorSync.cs:309`) |
| same actors in one pair | the `sample=[…]` key lists of one host status and one peer status |
| positions within tolerance | x,y,z inside each `sample` entry; peer values are post-`ApplyTransform` (`ActorSync.cs:1360-1390`) |
| host killed it | `actorsync: actor gone key=… label='…' reason=R epoch=E` (`ActorSync.cs:1143`) |
| peer applied it | `actorsync: remote actor dead key=… epoch=E owner=O reason=R label='…'` (`ActorSync.cs:1450`) |
| despawn counters | `despawnOut=` on the host, `despawnIn=` on the peer (`ActorSync.cs:315-316`); assert the change across the kill, not just non-zero |
| gone exactly once | count of `actor gone` for the key on the host and `remote actor dead` for the key on the peer — must each be 1; guarded by `DeadSent` (`ActorSync.cs:1057`) and the duplicate check in `HandleDespawn` (`ActorSync.cs:1428`) |
| same epoch | `epoch=` on both lines; the host bumps it exactly once before queueing the tombstone (`ActorSync.cs:1119`) |
| no resurrection | no `actorsync: (remote) actor revived key=…` after the death (`ActorSync.cs:1523-1539`, `676`) |
| no handoff churn | `handoffs=` must not change between the status before and after; no `actorsync: handoff key=…` line. Handoff is only counted when the owner changes (`ActorSync.cs:1443-1447`) |
| gone from the peer view | the key is absent from the peer's final `sample=[…]`; `ApplyRemoteDeath` removes it from `View` (`ActorSync.cs:1441`) |

## What the current code can satisfy

- **Map, actors, positions** — supported. `SendSnapshot` streams every owned, active, dynamic actor
  in radius, up to 120 (`ActorSync.cs:807-896`). The failure so far is the save/position, not the
  code.
- **Kill → peer despawn** — **the despawn path exists.** `CheckLocalDeaths` runs every second
  (`ActorSync.cs:1043-1150`), fires on `CombatTarget.Dead` (`1071-1075`),
  `Enemy.IsPermaDeathEnemyDefeated()` every 5 s (`1077-1089`), or a destroyed/inactive actor that
  has held for 2 s within 45 m while no encounter is running (`1064`, `1091-1115`). It bumps the
  epoch, marks `DeadSent`, queues one `PendingDespawn` (`1119-1141`) and `SendPending` frames a type
  34 message (`1001-1018`). The peer applies it in `HandleDespawn`/`ApplyRemoteDeath`
  (`1410-1467`), increments `despawnIn` and hides the copy.
- **Exactly once / no handoff** — supported by the guards above; the despawn keeps the same owner,
  so it does not count as a handoff.

So the honest statement is not "ActorSync has no despawn path"; it is that **nothing in the
automated harness can make the host kill an actor in this save**: no attack action exists at the
Rewired layer
(`RewiredInput.cs:74`, `107-114`), and the debug encounter entry finds no `Encounter` in
`Mooncradle_Art`. Two further limits are worth knowing when the kill is finally produced:

1. A death that happens **during** a battle is deliberately ignored (`encounterRunning` guard,
   `ActorSync.cs:1096-1100`). The tombstone is only considered after the battle ends and only if the
   actor is then inert for 2 s. A post-battle cutscene that moves the party more than 45 m, a game
   that re-activates the field enemy, or a battle that reloads the map (a scene change clears all
   actor state, `ActorSync.cs:403-432`) produces no despawn — by design for respawning enemies, and
   a reason the kill should be produced without a map transition if possible.
2. Only the host discovers and owns actors; guests adopt entries from the wire
   (`ActorSync.cs:685-694`), and `SetOwner` is never called anywhere in the mod. `handoffs` can
   therefore only move if a peer leaves (`ReclaimOrphanedOwners`, `ActorSync.cs:1152-1182`) or a
   wire epoch is adopted; a stable value across the kill is expected but mostly proves no epoch
   churn.

## Baseline: what the current logs score

`python -I tools/qa-actor-kill.py` on `C-guest-20261120-190636.{host,guest}.log` gives
`RESULT: FAIL (3/16)`. The three passes are the status lines and the shared scene; the failures are
exactly the untested paths:

```
FAIL  host streamed more than one actor: max actors=1 (local=46 tracked=46 view=1)
FAIL  peer saw more than one actor: max actors=1 (local=72 view=1)
FAIL  host announced a kill: no 'actorsync: actor gone key=' line on the host
FAIL  peer applied the kill: no 'actorsync: remote actor dead key=' line on the peer
...
RESULT: FAIL (3/16)
```

A run that stands at the plaza and produces one death should print `PASS (16/16)` with
`sample=[…;…]` in both logs, `despawnOut 0->1`, `despawnIn 0->1` and `handoffs` unchanged.
