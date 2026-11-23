# Project status — Sea of Stars online co-op

Updated 2026-11-21. Evidence lives under `local/qa/` and `local/evidence/`; this file names the
artifacts, not the claims.

## Green with artifacts

| Slice | Artifact | Result |
|---|---|---|
| Combat sync — real contact fight (Elder Mist, crafted save) | `local/qa/battle-full-20261121-010232.qa.out` | `PASS (19/19)` — same participants and turn order; one `combat: hit seq=36` mirrored as `combat: hp seq=36` (predates the final DLL; not re-run on it) |
| Chest + mirrored loot | `local/qa/story-chest-20261121-093246.qa.out` | `PASS (24/24)` with `--require-loot` (predates the final DLL; not re-run on it) |
| Level transition (Moorlands active door) | `local/qa/travel6-20261121-095112.qa.out` | `PASS (33/33)` (predates the final DLL; not re-run on it) |
| Dialogue — show, text source and close | `local/qa/acceptance-20261121-131232/story/gate-story.qa.out` | `PASS (25/25)` — four `show` boxes and two closes mirrored; each show carries the host's data id (text source) |
| Mock baseline + loss | `local/qa/acceptance-20261121-132157/gate-a*` | `PASS (19/19)` each, on the final DLL |
| Actor death — a host-side death replicates to the peer | `local/qa/actor-kill-enemy/qa-actor-kill.out` | `12/16` — every kill assertion passes; four multi-actor checks red because the only Enemy is alone (forced death, see below) |

## Acceptance — two passes, VM off, on the final DLL

Pass 1 (`-SkipGateC -SkipStory`): `local/qa/acceptance-20261121-132157/` — Gate A `PASS (19/19)`,
Gate A loss `PASS (19/19)`, Gate D `BLOCKED` (not run). Overall
`PASS - 2/2 gates that ran passed (1 blocked)`.

Pass 2 (`-SkipGateA -SkipGateALoss -SkipGateC -StoryScenario archivist-talk7.json`):
`local/qa/acceptance-20261121-131232/` — Gate D `BLOCKED`, Story `PASS (25/25)`; overall
`PASS - 1/1 gates that ran passed (1 blocked)`.

Gate D is blocked, not failed: the forced KidsFight trigger is inactive and manual on the
Mooncradle training save (probe in `local/qa/acceptance-20261121-123523/gate-d/host.plugin.log`:
`loaded=10 inScene=10 activeInHierarchy=0`; `encounter='Encounter_KidsFight' … goActive=False
hierActive=False … enabled=False … manual=True`), and the debug flag does not change that; it needs
story state this save has not reached. Battle evidence is the real contact fight,
`local/qa/battle-full-20261121-010232.qa.out` (`PASS 19/19`), which the acceptance row cites.

## Dialogue — a sequence of show boxes; show, text source and close proven; choice unverified

This build opens a new `ShowDialog` box for each line and never calls `NewDialogBox.PlayDialog`, so
there is no `line` event; it also never calls `CloseDialogBox`/`CloseDialog`, so the game's close
hook never fires. Dialogue therefore mirrors as a **sequence of show boxes**, not a line stream.

- **Text source.** The wire carries the box's data id, character and token replacements, not the
  rendered string; each machine resolves the text from the data id. `qa-story.py` now checks
  "each mirrored show carries the same data id (the box text source)". In
  `acceptance-20261121-131232` that passes for four shows (`seq` 1, 2, 4, 6; data `f6fe…`,
  `12dc…`, `dbf8…`, `25cf…`), and the guest logs the same id for each.
- **Close.** Because the game never calls the close hook, the host now tracks shown boxes and, when
  one is no longer open, logs `story: dialog close detected box=N` and emits `OpClose`; the guest's
  `ApplyClose` removes its mirror. The same run has host `closes=2`, peer `closes=2`,
  `missing=[]` at `seq=3` (box 0) and `seq=5` (box 1). The guest's box goes away when the host's
  does; no close sync bug was found.
- **Choice — unverified.** The Archivist conversation presents no choice prompt: the run has zero
  `op=choice` lines on either side and `NewDialogBox.SelectChoice` is never called. No hook was
  added for an event not observed. A save at a conversation with a choice prompt is needed.

Scenario: `archivist-talk7.json` waits out the ~11-12 s box-open delay after `Interact`, then
drives the conversation to its end with 16 `UI_Confirm` taps. (`Confirm` is not a Rewired action;
`UI_Confirm` 5, `UI_Back` 6, `UI_SkipDialog` 21 are. Earlier scenarios tapped before the box
existed.)

## Actor death — a host-side death replicates to the peer (forced death in this run)

`local/qa/actor-kill-enemy/` (`host.plugin.log`, `guest1.plugin.log`, `qa-actor-kill.out`).

- The death was produced by the lab hook `SOSO_DEBUG_ACTOR_KILL=B49A037DA2999B74`; the host logs
  `debug: actor kill key=B49A037DA2999B74 label='289b27e2-…' pos=(-66.08,-11.00,30.78)` at
  `11:50:16.944`. The hook deactivates the host-owned actor; no harness input has won a fight.
- Host tombstone: `actorsync: actor gone key=B49A037DA2999B74 … reason=1 epoch=2` at
  `11:50:18.986` — **2.04 s** after the deactivation, matching the 2 s inert window.
- Peer: it had adopted the actor before the death (`actorsync: actor key=B49A037DA2999B74
  kind=Enemy …` at `11:50:18.333`) and applied the tombstone with
  `actorsync: remote actor dead key=B49A037DA2999B74 epoch=2 owner=0 reason=1` at `11:50:19.014`,
  **28 ms** after the host tombstone (**2.07 s** after the forced deactivation). `despawnOut=1`
  and `despawnIn=1` on the next status ticks.
- `qa-actor-kill.py` on these logs: **12/16**. All kill assertions pass: host announced, peer
  applied, both counters moved, exactly once, same epoch, no resurrection, no handoff, absent from
  the peer view. The four reds are the multi-actor streaming assertions:
  `host streamed more than one actor: max actors=0 (local=0 tracked=0 view=0)`,
  `peer saw more than one actor: max actors=0 (local=0 view=0)`,
  `one status pair shows the same several actors: host actors=0 peer actors=0 shared=0 dt=1.4s`,
  `positions agree within 1.5 m: not enough actors shared by both samples to compare`.
  Cause: this save has exactly one `Enemy` and it is alone near spawn; the kill landed before the
  first 5 s status tick after entering `Mooncradle_Art`, and 16/16 needs two actors in one status
  pair. The two-actor spots in this save hold villagers, not enemies.

Two separate claims:

- **A host-side death replicates to the peer** — proven by this run. The despawn path under test is
  the shipping `CheckLocalDeaths` → `MsgDespawn` → `ApplyRemoteDeath`.
- **A player can kill an enemy in play and it replicates** — **not proven**. No harness input has
  won a fight (that is a statement about the harness, not the game: a person at the keyboard can).
  Slice 2's job is to make the harness do it through the UI path (`UI_Confirm`, `UI_Back`, the
  command menu), not to keep forcing outcomes.

## Slice 2 — the post-hit wait is the command menu, not the timed window

Artifacts: `local/qa/battle-ui-probe4/` (synthetic events), `battle-ui-nav/`, `battle-ui-nav-pair/`,
`battle-ui-confirm-pair/`, `battle-ui-solo/` (isolation), `battle-timed-solo/` (window probe),
`battle-state-solo/` and `battle-state-submit/` (per-tick state + submit-handler probe).

- **Isolation.** A solo copy stalls exactly like the pair: one
  `12:21:37.786 combat: hit actor='E:0:TERN' dmg=1 hp=4/5 seq=12` and nothing after
  (`battle-ui-solo`). The session and the timing stream are not implicated; the harness's input
  timing is.
- **The timed window is readable and long.** `timing: window open kind=attack actor='VALERE'`
  at `12:30:22.670`, close `12:30:23.948` — **openFor=1.28 s** (1.17-1.28 s across runs), not the
  ~0.1-0.2 s the guides suggest. During it the handler reports `inputPressed=False`,
  `timedAttackResultsPending=False`, `inputPhaseStartCount=1`, `beforeHitWindowEndTime=33.71`,
  `afterHitWindowEndTime=float.MinValue`. Our forced confirm/interact never set `inputPressed`, so
  the one hit is the **base attack**, not a timed hit.
- **Post-hit state.** The game returns to the command menu:
  `battle: state turn='PlayableCharacter_KidMoongirl(Clone)' window=none … stack=0` for ~25 s
  (51 lines) with the UI probe at `BattleCommandListItem idx=0 items=13`, then
  `turn='' window=none stack=1` for the rest. `UI_Confirm`/`Interact` presses are logged in that
  state (`battle: press action='UI_Confirm' turn='…' window=none`), but there is no second
  `combat: hit` and no `encounter: end`.
- **Accessor proven** (`battle-accessor`): `state: controller type='EncounterController' turn
  type='PlayerCombatActor' turn name='PlayableCharacter_KidMoongirl(Clone)'`, `FightStarted=True`,
  `CurrentTurnMainActor=PlayerCombatActor`; the handler's own properties read through reflection as
  `inputPressed=False`, `timedAttackResultsPending=0`, `inputPhaseStartCount=1`,
  `before/afterHitWindowEndTime=-3.4e38` when idle and `beforeHitWindowEndTime=33.71` during the
  window. The empty `turn=''` lines are states where `CurrentTurnMainActor` is null (`stack=1`),
  not an accessor failure.
- **The open menu is the command list, not an item list** (`battle-accessor`): the hierarchy is
  `BattleCommandListItem(Clone) < ItemsContainer < Background < Container < BattleCommandSelector
  < Content …`; `ItemsContainer`'s children are `BattleCommandListItem`, `BattleCommandListSkillsItem`
  and `BattleCommandListItemItem`, and its sibling under `Background` is `AbsorbMenuRef`. So
  `ItemsContainer` is the command-options container, and the selected index 0 is the first command.
- **The menu does not use `OnSubmit`.** A Harmony postfix on
  `BattleCommandSelectorItem.OnSubmit(BaseEventData)` applied (65 patches) and logged **zero**
  calls while the first attack still happened. The attack came through the Rewired UI input path;
  the synthetic `ExecuteEvents`/`Button.onClick` path was inert (147 calls, 0 hits).
- **Answer to "what is the game waiting for".** After the first hit it is on the **open command
  list** (`ItemsContainer` under `BattleCommandSelector`, index 0) with `turn=KidMoongirl` and
  `window=none`, waiting for a command selection/turn confirmation — not for the timed window and
  not in an items submenu. The turn actor goes KidMoongirl → null with `stack=1`, and the command
  list does not advance under our `UI_Confirm` presses. The next probe is the command-execution
  path, not the window.
- **Timed window, fast poll** (`battle-window-fast`, `battle-window-press`): polling
  `before`/`afterHitWindowEndTime` every 50 ms shows the input phase lasts ~5.1-5.3 s but the
  active hit window is ~0.125 s, and **either deadline can be the active one** —
  `before=22.166, after=float.MinValue` in one attack, `before=float.MinValue, after=22.351` in
  another. The scenario's own `UI_Confirm`/`Interact` taps latch `inputPressed=True` at the phase
  start (`delta=0.125`), and the hit is still `dmg=1`: an early press with base damage. The handler
  exposes `inputResults=TeamQTEResult` and `timedAttackResultsPending=1` during the after-hit
  window. The driver now suppresses the scenario's timed taps while the window is open and answers
  only near the active deadline (`990d06a`). The dual-deadline build did reach a battle and the
  60 ms gate fired (`timing: press-window kind=after deadline=20.575 time=20.521 delta=0.054`), but
  the phase closed 24 ms later with `pressed=False` and no `combat: hit`. A 150 ms hold plus an
  `inputResults` property dump is built (`4b97048`, DLL `14564495…`) but **not exercised**: the
  build that would deploy it failed with MSB3027 because the previous run still held the DLL, and
  the run that followed used the previous DLL. (That was also a process-ordering mistake on my
  side: a second run was started before the previous teardown.) A real timed hit and the turn
  advance after it are therefore still unproven.
- **Harness guards (process ordering).** `tools/run-timed-probe.ps1` refuses to start when any
  `SeaOfStars` process exists or `local/game.lease` is held (or stale), deploys the built DLL, and
  verifies the installed SHA-256 before and after the run; it also fails when the plugin log is
  missing or under 200 bytes. A run on an old DLL can no longer report a result.
- **The 150 ms hold fired but did not register; a pulse is built.** The clean `14564495` run reached
  the battle, the gate fired (`timing: press-window kind=after deadline=22.081 time=21.948
  delta=0.133`), but the handler closed with `pressed=False` and `dmg=1` (base). `inputResults`
  dumped as `TeamQTEResult { results=PooledList<QTEResult>, qteId=6, nextQteId=10,
  dummyNoQTEResult=TeamQTEResult, dummyPerfectQTEResult=TeamQTEResult,
  dummyFailedQTEResult=TeamQTEResult, … }`. A constant hold has no `GetButtonUp`, unlike the
  scenario tap that registered; the pulse build (`30A7C70A…`, `20c1a0f`) presses 80 ms on / 40 ms
  off inside the window, but its clean run stalled before the title screen (lab save-load stall), so
  the pulse and the offset sweep are unexercised.
- **The deadline model holds (`battle-deadline`; `2a45eec`, DLL `9CE5226C`, verified).**
  One attack, one timeline: window opens `13:55:44.278` (open log reads `op=after
  deadline=MinValue` — the game's deadline timestamps are not written yet at open). First poll at
  `13:55:44.333` recomputes: operative deadline is **`before`, `deadline=20.807`**,
  `after=MinValue`; the open-line `op=…` is best-effort at open, the poll's `kind=` is authoritative.
  Press held from `delta=0.133` (`13:55:44.333`) through `delta=0.025` (`13:55:44.769`) with
  `pressed=True` on every 50 ms poll, and `oninputpressed inputPressed=True` at open+36 ms
  (`13:55:44.330`) with acting player `id=0` (`13:55:49.592`). Close: `pressed=False` at close
  time (reset), `inputResults` with `qte=count=1 first=[result=SuccessAfterEvent]`, and the QTE
  resolves **`OnAttackResultReady(Rewired.Player, SuccessAfterEvent)`** (`13:55:49.592`, acting
  player `id=0`). So: press inside the operative deadline → success. The frozen-at-open deadline
  plus the per-poll refresh is the driver; no sweep was needed.
  `local/qa/battle-deadline/` (`9CE5226C`, before/after match, two copies of the DLL).
- **Damage unproven; turn does not advance** (same run). Despite `SuccessAfterEvent`, the hit is
  `dmg=1` (`hp=4/5`), and the state reads `turn='PlayableCharacter_KidMoongirl(Clone)' ct=''
  main='PlayableCharacter_KidMoongirl(Clone)' window=none stack=0` across three consecutive 0.5 s
  ticks (`13:56:00.268/00.775/01.275`). So: (1) the enum says success but the number is the base
  hit — damage is unproven; (2) the turn/turn-handoff (`ct=''`, `main` never leaves KidMoongirl) is
  the next bug and succeeds slice 2, not the damage number.
- **Turn does not advance after the QTE (ONE run: `battle-damagecalls/`, DLL `526E9D88`,
  verified before/after).** Following a `FailDidNoPress` close, the turn watch logged
  `turn: watching owner='PlayableCharacter_KidMoongirl(Clone)//0'` at the close (`14:09:54.946`)
  and `turn: no-handoff owner='PlayableCharacter_KidMoongirl(Clone)//0'` 12 s later
  (`14:10:06.941`): after a *failed* QTE the acting owner never moves off KidMoongirl. The
  `battle-turn-watch/` and `battle-damage-turn/` folders are NOT separate runs — they are copies
  of this same log (their `run.txt` pids do not match the log's start pid), and nothing cited
  from them counts twice. After a *success* (`battle-deadline` `SuccessAfterEvent`), the handoff is
  still unknown: that run logged only three state ticks, not twelve. This run used the pre-latch-fix
  build (`combat: hook installed methods=0` — the installer ran pre-battle with no live controller
  and latched), so **zero `combat: call` lines**: the damage-call log is empty for this attack. The
  metadata confirms the target exists —
  `NativeMethodInfoPtr_DoDamageHit_Private_Void_CombatTarget_TeamQTEResult_Boolean_0` (i.e.
  `DoDamageHit(CombatTarget, TeamQTEResult, bool)`). The latch fix plus the close/turn gating
  (close log carries `hooksArmed=`; UNARMED closings and `turn:` lines are marked not-evidence and
  not written from unattached runs; `daca03a` + current) are built but unexercised; no new run
  was started for them.
- **Deciding run, first cycle (`battle-do-decide/`, DLL `CE53160D…`, verified).**
  Hook discovery on the live `EncounterController` installed **9** methods
  (`get_CurrentTurnMainActor`, `get_currentTurnMainActor`, `get_combatTurnsQueue`/`get_CombatTurnsQueue`,
  `get_turnDoneFlow`, `get_endCurrentTurnOnEncounterUnblock`, `get_nextTurnBlocked`, `CanDoNextTurn`,
  `DoNextTurnWhenNextActorIsReadyCoroutine`) — but **no `DoDamageHit`, `HitHP`, `EndTurn`, or
  `SetCurrentTurnMainActor`**: those names exist in the metadata table as
  `DoDamageHit(CombatTarget, TeamQTEResult, bool)` but are not declared on the controller type.
  `SetCurrentTurnMainActor` **failed to patch with HarmonyException**, naming the exact blocker on
  the turn-handoff path — with one correction below: the logged exception is the *type name only*
  (`failed: HarmonyException`, no message/inner text; the mod's catch logs `ex.GetType().Name`),
  so there is **no full exception text to quote** — the complete failure signal in the artifact is
  the method-by-method attach/fail inventory, not a stack trace. Presses held from the frozen/open deadline (`kind=before`,
  `deadline=20.807`, then `kind=after`, `deadline=22.244` on the later window) with
  `pressed=True`, `OnInputPressed` fired, and the actor remained `VALERE` with player `id=0`. One
  attack in this window gave `qte=count=1 first=[result=FailDidNoPress]`; the run's 175 s expired
  mid-second-window (`pressNow=True`, `pressed=False`, `pending=1` at teardown), so there is no
  close/result/hit/turn line from this build — the run is evidence for the hook discovery and the
  setter failure, not for the model verdict. `DoDamageHit` must be found on its declaring type
  (CombatTarget or the timed move, not the controller) before the damage half can be answered.
  Note: the method inventory above comes from the timed-hook's own method list, logged at line
  67626 of that same artifact; no `DoDamageHit`, `HitHP`, or `EndTurn*` name appears on the
  controller type the game handed us.
- **Lesson that cost three runs: `timedAttackResultsPending` is an int, not a bool.**
  `EncounterSync` read it with `AsBool(...)`, which returns true only for an actual `bool`, so on
  this property it always returned **false** — the two pending gates never engaged while the 50 ms
  poll (which used `AsInt`) logged `pending=1`. The tell was already in one line pair:
  `battle: state … pending=False` next to `timing: poll … pending=1`. Read it with
  `AsInt(...) != 0` everywhere; the next agent must not reach for `AsBool` here.
- **The turn/advance stall reproduces with no instrumentation at all.**
  `local/qa/battle-nohooks-20261121-181841/` (DLL `760420D1…`, `SOSO_NO_HOOKS=1`) landed exactly
  one hit (`combat: hit actor='E:0:TERN' dmg=1 hp=4/5 seq=16` at `16:19:51.097`) in 175 s and
  logged zero `encounter: end`. So the stall is the game's (or the save's) behaviour, not an
  artefact of the hooks, and it is a separate problem from the crash.
- **The 34 s "flip" — what the stuck turn actually does.** In the clean polling-only run
  (`battle-rung-20261121-183120-p1`) the hit lands at `16:33:39.193` (`dmg=1 hp=4/5`) and the
  state holds `turn='PlayableCharacter_KidMoongirl(Clone)'` for ~34 s, then at `16:34:13.239` reads
  `battle: state turn='' ct='' main='null' … stack=1` and stays that way. The scene does not
  change (every `sync:` line still says `ElderMistTrials_Art`), no `encounter: end` is logged, no
  travel commit occurs, and the encounter stack goes `0 -> 1` exactly once. So the encounter pushes
  a sub-state and clears its turn actor; it does **not** hand the turn to another character. The
  honest statement: actor-to-actor handoff is still unproven, the encounter does leave the
  KidMoongirl-holds-the-turn state after ~34 s, and the earlier "stuck forever" wording was
  measured inside that window (the three ticks at `13:56:00-01` sit well inside it).
- **The peer enters a fight for the first time (`battle-retryapply-20261121-190933`).** With the
  save transferred (`save: applied … party='ZALE,VALERE'`) and the apply retrying until the peer
  owns a party, the guest logs `apply attempt … scene=ElderMistTrials_Art localParty=[]` three
  times, then `localParty=[ZALE,VALERE,GARL]` → `DoPreInitialization done` → `InitiateEncounter
  done` → `apply done … running=True`. The earlier `NullReferenceException` was the single retry
  firing ~4 s before the guest landed; it is not a game bug. **Co-op finding:** the guest then
  produced 35 `battle: state` samples, all `turn=''`, while the host's 41 read
  `turn=PlayableCharacter_KidMoongirl(Clone)`; guest 0 windows, 0 hits. The peer can mirror the
  battle but never holds a turn — slice 2 is turn ownership, not sync.
- **`localParty` source.** `EncounterSync.SafePartyIds()` (line ~2224) reads
  `Manager<PlayerPartyManager>.Instance.CurrentPartyCharacters`; on a guest that has just applied
  a save the manager/list is empty for the first seconds while the level loads. `PartyDetail()`
  now logs each member and whether it has a `CombatActor`, per apply attempt.
- **The QTE crash (slice 2 blocker, open).** Five runs died with a CoreCLR
  `1023` event — *"internal error in the .NET Runtime at IP …1FDD with exit code c0000005"*
  (`16:19:55`, `16:58:53`, `17:30:29`, `17:33:59`, `17:46:18`) — and the process then hangs
  non-responding behind a csrss-hosted hard-error dialog titled
  `Sea of Stars: SeaOfStars.exe - System Error` with child text
  `Exception Processing Message 0xc0000005 - Unexpected parameters`. Facts so far: it is not
  peer-related (every crashing run logged `connected=False peer='' members=1`); it is not the
  void-postfix change (three crashes predate it, same fault offset); it is not fixed by gating
  our own press on `pending=1` — the gate logged `press suppressed pending=1 (crash gate)` and
  every poll that second read `pressNow=False … pending=1`, yet a press still registered at
  `15:46:18.460`. Attribution: that press is the scenario's own tap (`script: step 31/440 tap
  [Interact]`, `bot: action Interact` at `15:46:18.332`, held 0.15 s), read by players 0/1/2 with
  `remote=False` (`remote=True` never appears in the run); the `read-all` trace logs the requested
  down *before* substitution, so the gate's `false` did not reach the game on that path. A no-host
  solo copy cannot test the control: it stalls at the title because the lab save is served through
  the host path.
- **Bisect of the crash (runs on record, in order).** Control with no hooks at all
  (`battle-nohooks-20261121-181841`, DLL `760420D1…`): clean, one hit, no crash. Polling only with
  **zero** patches but the same 50 ms tick and the same logging
  (`battle-rung-20261121-183120-p1`, DLL `45C00C55…`): clean — the window closed
  (`hooksArmed=False pollingOnly=True … pending=0`, `FailDidNoPress`) and the close line proves the
  poll read `TeamQTEResult`, the `PooledList` and the `QTEResult` entries without faulting, so
  managed-collection reads are safe. Nine silent reader detours
  (`battle-rung-20261121-182653-a0`): **crashed**. One silent detour on the hot getter
  (`battle-rung-…-a2`, `methods=1 [EncounterController.get_CurrentTurnMainActor]`): **clean**. So a
  detour is not fatal by itself and the hot getter is not the culprit; the fault is among the other
  eight readers (the two `combatTurnsQueue` getters, `turnDoneFlow`,
  `endCurrentTurnOnEncounterUnblock`, `nextTurnBlocked`, `currentTurnMainActor`, `CanDoNextTurn`,
  `DoNextTurnWhenNextActorIsReadyCoroutine`). Rungs `a1`/`a2` are queued to split that set.
- **Every crash lands at the same moment:** the final poll in each crashing run reads
  `delta≈0` (the after-deadline expiring) with `pending=1` and `pressed=False`; the two clean runs
  closed with `pending=0`. That is a specific point in the game's QTE state machine.
- **Mutation twin: the void-postfix fix, both halves on record.**
  - *Before* — `local/qa/battle-do-decide/` (DLL `CE53160D…`): `combat: hook installed methods=9`,
    and 16 lines `combat: hook patch … failed: HarmonyException`, each with the same inner cause
    `Cannot get result from void method void EncounterController::<method>(…)`. Every `set_*` and
    every turn-driver refused to attach; only getters and the `IEnumerator` coroutine did.
  - *After* — `local/qa/battle-voidfix-20261121-173317/` (DLL `AFF5E321…`, hash verified before and
    after, log pid = run pid) and `local/qa/battle-postqte-20261121-174453/` (DLL `5B77F8C1…`,
    same checks): `combat: hook installed methods=25` with **zero** failure lines, and the attached
    list now contains `SetCurrentTurnMainActor:void`, `EndCurrentTurn:void`, `DoNextActorTurn:void`,
    `SkipCurrentPlayerTurn:void`, `GiveFreeTurn:void` and all five `set_*:void`.
  - The change was two postfixes — a value-returning one for value-returning originals and
    `CombatHookRetVoid` (no `__result`) for `void` ones — so the earlier failure was our signature,
    never an IL2CPP limit. This is what let the turn machinery be observed at all:
    `ActivatePlayerTurn(PlayerCombatActor:name=PlayableCharacter_KidMoongirl(Clone)) -> void`,
    `DoNextActorTurn() -> void`, `ResetFreeTurnModifiers() -> void` at `15:33:52.527–.538`.
- **Correction (provenance).** `battle-turn-watch/` and `battle-damage-turn/` are NOT independent
  runs: their `run.txt` files claim pid 24800 @16:07, but both `host.plugin.log` files open with
  `start pid=22532` — byte-identical to `battle-damagecalls/` (md5 match). They are copies of the
  pid-22532 run, so every `turn: watching`/`turn: no-handoff` line in them is the *same two lines*
  from `battle-damagecalls`, counted twice. The ONLY citable turn-watch evidence is those two lines
  in `battle-damagecalls` itself: `watching owner='KidMoongirl(Clone)//0'` at close (14:09:54.946)
  and `no-handoff` 12 s later (14:10:06.941), with QTE result `FailDidNoPress`. The guards added
  since (fresh-folder requirement, log-start-pid vs run-pid check, `hooksArmed=` on close lines,
  no `turn:` lines from unarmed runs) exist precisely so the next run cannot repeat this.
  `battle-damagecalls` ran a pre-latch-fix build that wrote `turn:` lines despite
  `methods=0` — under the current code those closes would print UNARMED and no turn lines would
  be written, so the cited pair is grandfathered evidence, not guarded evidence.
- **The handler says `FailDidNoPress`.** A hook-only run (`local/qa/battle-hook/`) enumerated
  `TimedAttackHandler` (`OnDestroy, GetResult, OnSelfAttackResultReady, OnAttackResultReady,
  DoTimedHitIndicatorFlash, SendAttackResult`) and logged
  `OnAttackResultReady(Rewired.Player, FailDidNoPress)` and
  `OnSelfAttackResultReady(FailDidNoPress)` while the scenario's `UI_Confirm`/`Interact` taps were
  sent. The declared handler methods do not read input; the result takes a `Rewired.Player`, so the
  QTE press is read on a path that is neither the UI menu nor the timed-action override. The
  extended hook (`8AE3D82F…`) patches the base handler and logs every Rewired read (player id +
  action) during the window, ready for a human press.
- **Read trace (`battle-hook-reads`).** Between phase open `13:14:58.833` and close `13:15:03.932`,
  the Rewired reads (first per key) were logged at open+30-60 ms: `Interact` (players 0,1,2,
  down=True), `UI_Start` (0), `Bubble` (0,1,2), `Join` (1,2), `UI_PingHud` (0), `Player_GameMenu`
  (0), `UI_Confirm` (0), `UI_Back` (0), and axes `UIMoveVertical`/`UIMoveHorizontal` (0). So
  `UI_Confirm` and `Interact` are read at the moment the scenario taps; nothing was read in the
  last ~2.6 s before the close. The base handler's `IUpdatableUpdate` ran every ~31 ms and
  `CanPressInput()` → `OnInputPressed()` fired at `13:15:00.168` (early in the phase), yet the
  result was `FailDidNoPress`: the press exists but is too early for the hit window. The next press
  must be an **edge timed to the deadline**, not a phase-wide hold.
- **Hold + undeduped trace (`battle-hold`).** With `SOSO_DEBUG_TIMED_HOLD=1` and
  `SOSO_DEBUG_TIMED_READS=1`, the phase opened at `13:20:33.846`; `CanPressInput()` returned
  **True at open+45 ms** (`13:20:33.891`), then False from ~`34.5`, and `OnInputPressed()` fired at
  `33.891` — but the close still reported `pressed=False` and `FailDidNoPress` (`13:20:39.276`),
  with a base hit (`dmg=1`) at `13:20:41.877`. Our hold started at open+0.2 s and missed the 45 ms
  acceptance; the scenario's tap at that instant did call `OnInputPressed` and still failed. So the
  handler **does** read the Rewired layer (`OnInputPressed` fires); the failure is in the QTE
  result path/timing, not "no read". The acceptance moments vary per attack (45 ms here vs
  1.3-2.6 s in the earlier trace), so the 0.125 s figure is best read as a window width, not the
  acceptance period. The team result (`TeamQTEResult`) and the per-player `Rewired.Player`
  argument remain the likely reason a single local player's press is not counted for the acting
  character; the human slot will show the human's player/press path.
- **Hold from open+0: `SuccessAfterEvent` (`battle-hold0`).** With `SOSO_DEBUG_TIMED_HOLD=1`
  returning true from phase open (no 0.2 s delay), `CanPressInput()` was True at open+36 ms
  (`13:45:08.648`) and near the close (`13:45:12.058`), `OnInputPressed()` fired, and the result
  was `OnAttackResultReady(Rewired.Player, SuccessAfterEvent)` at `13:45:12.063` — the first
  **non-Fail** QTE result — with `timing: result acting player id=0`. The close still prints
  `pressed=False` (the handler resets the field) and the combat hit is `dmg=1` (the base number),
  so the success is carried by the QTE result, not the damage line. The turn state after the
  attack remains `KidMoongirl window=none stack=0`; the turn advance is the next check, and the
  shortest reliable hold is not yet narrowed.
- **Damage still unproven; the turn does not advance (`battle-damage`).** A second open+0 hold run
  logged `timing: oninputpressed inputPressed=True` inside the handler (`13:49:14.229`) and
  `pressed=True` at a state tick (`16.178`), but the close's QTE list was
  `count=1 first=[result=FailDidNoPress]` with a `FailDidNoPress` result and `dmg=1`
  (`13:49:16.543`). The earlier `battle-hold0` run produced `SuccessAfterEvent`, so the result
  varies by attack/window: **QTE result path reachable, damage unproven**. After the attack the
  state stays `turn='PlayableCharacter_KidMoongirl(Clone)' ct='' window=none stack=0` across three
  consecutive ticks (`16.682`, `17.179`, `17.678`) — the turn does not move to the next actor,
  which is the next bug. The full-phase hold is not a reliable recipe; the hit window
  (`before`/`after` deadline) differs per attack.
- **Human slot prepared.** `tools/human-timed-slot.ps1` (one command, no taps): refuses a live
  game/lease, deploys and verifies the hook DLL, serves the Elder save, launches one visible copy
  with `SOSO_DEBUG_TIMED_HOOK=1`, waits for the window, prints one instruction line, and leaves the
  game running under a lease; we read the log after the owner presses.
- **Lab load stalls.** Several clean runs stalled before `auto: TitleScreen.OnContinue()` (no
  battle) — the same family as the VM guest load hang; the guarded runner now fails such runs
  loudly instead of letting them report.
- **Read-time press (built, unexercised).** Both the 150 ms hold and the 80/40 ms pulse closed
  `pressed=False` ~20 ms after the gate; the 50 ms poll can set the flag after the handler's
  Update. `f9a9761` computes the window inside the input read (`IsPressWindowNow`, comparing the
  handler's deadline with `Time.time`), built `3678F2EC…`; its clean run stalled before the title
  screen, so it is unexercised. The offset sweep was **not run** because the press was not
  registering at all, so offsets would measure nothing until the read-time fix is tested.
- **The QTE is team-level.** `inputResults=TeamQTEResult` implies the game aggregates one QTE
  result for the team, not one per actor; our logs show one result per attack with no per-player
  breakdown. For co-op each player's timed input has to be accepted; that per-player design is
  left for the next slice and behaviour is unchanged.
- **Design note.** Combat timing is streamed peer→host at 30 Hz via `MsgCombatTiming`
  (`SampleAndSendTiming` / `AdvanceTimeFor`), which is backwards for host-authoritative combat; for
  the playthrough goal the host must own the timing window.
- **Not proven:** a fight won by harness input, an enemy death inside the battle seen on the peer,
  the fight ending on both sides, and host-authoritative timed input. The command labels are
  TextMeshPro and the interop wrapper exposes no readable `text`.

## Save transfer — memory-only, proven across machines; shared root 18/18

- **Across machines (VM, 11:29)** — `local/qa/gate-save-20261121-112920/`, `FAIL (16/17)`. Every
  save assertion passed: the guest received and applied the blob, and its own save folder was
  **4 files before and 4 after, byte-identical**. The one failure was host story-status lag, exactly
  what fix 1 addresses. **The guest applies the host's save in memory and writes nothing to disk.**
  The rerun on the VM with the settle fix did not happen and is not needed for that claim.
- **Shared root (two mock copies, one LocalLow)** — `local/qa/save-transfer-shared-20261121-131905.qa.out`,
  `PASS (18/18)` with zero drops, on the final DLL. The older `101003` PASS carries the non-shared
  label: it was not a `--shared-root` judgement, so it never proved the shared-root claim.

The 12:08 shared-root run dropped a duplicate `seq=2` 124 ms after applying it. It was the lab
transport: `MockTransport` sent every reliable frame three times and stamped the delayed copies with
the live `_seq` (`Net/MockTransport.cs:234-240`, `:246`), so a copy passed the receiver's `_seen`
dedup (`:201`), and `SaveTransfer` refused it while `_applying` (`SaveTransfer.cs:1007`, `:1231`) —
correct duplicate rejection, not data loss. The transport now reuses the original sequence, and
`qa-save.py` splits the drop assertion: a drop of an already-applied sequence is benign and
reported separately; any other drop fails (18 assertions).

## C2-host friends-only — not verified

Clean real-Steam evidence is friends-only **guest**-walks 17/17 (`C2-guest`); the only clean
**host**-walks run is the public arm. The 2026-11-21 friends-only host attempt
(`local/qa/C2-host-20261121-111758.qa.out`) is `FAIL (15/17)`: the walk chain passed (host 39.17 m,
guest's copy 25.00 m, delta 0.00) but the VM guest process exited, so the host sampled
disconnected/unbound. Do not merge the two directions.

## Lab: VM guest load hang — not a mod finding

On 2026-11-21 the VM guest hung during load on every attempt, including after a fresh VM start at
5 GiB: `plugin.log` is six lines and stops at `script: init logActions=False scriptFile='<none>'`
(`10:22:05.627Z`), with no scene transition, while the process stays alive. There is no Unity
`Player.log`; the only OS evidence is `Winsrv 10002 … terminated because it was hung: SeaOfStars.exe`
from a forced stop. Evidence: `local/qa/guest-warmlog.txt`, `local/qa/guest-warmlog-2.txt`,
`local/warm2.txt`. Nothing in the mod's claims depends on it; deeper VM work is out of scope.

## VM-stop switch (fix 2) — proven without a game

`gate-c.ps1 -DryRunStopVm -StopVmAfterGateC` runs the same `Stop-LabVm` branch the save path uses,
with a synthetic flag and no launch. `local/qa/C2-guest-20261121-125558.run.log`:

```
dry-run: synthetic vm-running.flag written
vm stopped
dry-run: vm-running.flag present=False
```

This is lab tooling, not a mod claim.

## Package (built from the tested DLL)

`out/SeaOfStarsOnline-0.1.0.zip` sha256
`A17EA0301DCE761B04FE246C79822DD19C015C8DD5282BDCB5343DC058D12AC7` (34,224,340 bytes); packaged
`plugin/SeaOfStarsOnline.dll` sha256
`9B7E7329F757F4024E60B3B6E57DA43FD0606C620391B463659E6F0BDDDED7FD`.

Provenance: the acceptance runs above, the Gate A clean/loss pair and the shared-root save ran on
that DLL (installed at `D:\sos-game` and `D:\sos-game2`), and the package was made with
`package.ps1 -SkipBuild`, so the packaged DLL is **byte-identical to the tested one** (verified by
extracting the zip; packaged == installed). The earlier package (`24ECF0B5…`) came from a fresh
`dotnet build`; separate builds of the same source produced different PE hashes at different times
(`A4083D50…`, `24ECF0B5…`, `98B2EA7F…`), although two consecutive `-t:Rebuild` runs matched. The
root cause of the cross-build difference was not identified; what would show it: compare the PE
MVID and embedded inputs of two builds. Packaging the tested bytes removes the ambiguity. The
combat/chest/travel artifacts predate this DLL and were not re-run on it. The actor-death slice
added the env-gated lab hook `SOSO_DEBUG_ACTOR_KILL`; its run used the lab build `B16071FE…`. The
shipped package was not rebuilt for that lab hook, so it remains the `9B7E7329…` build above (the
hook is off unless the environment variable is set).

## Code fixes committed 2026-11-21

- `6533c71` — one-argument `Join-Path` prompted for `ChildPath:` in the elevated console and hung
  gate-c before its run log or `vm-running.flag`; the real cause of the "stalled at lease: acquired"
  attempts.
- `6631238` — declares `[switch]$StopVmAfterGateC`; clears the guest log at deploy and latches the
  save detectors; prints guest scene/`IsTitleScene`/log growth; stops the guest and releases the
  lease/lock on the save branch's early exit.
- `5165d85` — `MockTransport` delayed copies keep the original transport sequence; `qa-save.py`
  splits the drop assertion.
- `627d124` — `gate-c.ps1 -DryRunStopVm`; dialogue investigation scenarios 4-6.
- `928a3eb` — host-detected dialogue close (the game never calls the close hook); `qa-story.py`
  text-source check; `archivist-talk7.json`.
- `5779b72` — lab hook `SOSO_DEBUG_ACTOR_KILL` to produce a host-side death; `two-client` refuses
  title-bar captures and copies plugin logs into Evidence (exit 4 if missing/empty);
  `qa-actor-kill --forced-death` caveat.
- `bf574ac` — slice 2 harness: `BattleUiDriver` reads Text/TMP by reflection, logs the selected
  item's index/parent and the item list, submits through `ExecuteEvents`/`Button.onClick`, and
  follows the game's selection; `elder-ui-nav.json` and `elder-confirm.json`.
- `92bae76` — `SOSO_DEBUG_TIMED`: reads the game's timed window (`IsInputPhaseStarted`), logs
  open/close with duration, a 0.5 s battle-state line and press-with-state; finds the one hit is
  the base attack (`inputPressed=False`) and the post-hit wait is the command menu.
- `5369192` — proves the state accessor (`EncounterController` / `PlayerCombatActor`, handler
  properties with values) and dumps the menu hierarchy (`ItemsContainer` is the command list).

## Not verified

- A player-driven kill — a person can win a fight and have it replicate; the harness cannot yet
  (slice 2: drive the UI/command menu). The forced-death run proves only the despawn path.
- A fight won by harness input, an enemy death inside the battle seen on the peer, and the fight
  ending on both sides — blocked after the first attack at the timed window (see Slice 2 above).
- `qa-actor-kill.py` 16/16 — 12/16 on the enemy run; the four reds need two actors in one status
  pair, and this save has no enemy near its two-actor spots.
- Dialogue `choice` — never produced; the Archivist conversation has no choice prompt. Needs a save
  at a choice-bearing conversation.
- Only one chest, one fight, one door. A second chest or fight needs another crafted save and a new
  scenario; not cheap in this pass.
- Friends-only host-walks — unverified; only guest-walks 17/17 and the public-arm host-walk exist.
- `SOSO_SAVE_DIR`: partial — index and options redirect, slot files do not; a run with only that
  override stalls at TitleScreen.
- The VM path (a save-transfer rerun with the settle fix, and real-Steam host/guest runs) is blocked
  by the lab guest load hang, not by the mod.

## Combat co-op — natural-turn reliability (2026-11-22)

The forced baseline still stands: `RESULT: PASS (15/15) [forced peer hit E:0:TERN; shipping peer->host path]` (`local/qa/battle-peerhit-forced2-20261122-191758`). The real peer hit is proven in `local/qa/battle-peerhit-real12-20261122-212605` (guest `combat: guest hit sent` guestSeq=1 -> host `peer hit received` -> host `path=HitHP broadcast=self` hp=3/5 seq=30 -> guest applied hp=3/5; `qa-battle` 15/15 after the detector fix).

There is still **no natural-run qa RESULT produced by the runner's own gate chain**, and the three-consecutive-natural-arm reliability check is **0/3**. The natural turn has only been observed when the encounter starts from the game's own contact in the map-entry frame (real12: contact at 19:27:56.894, 0.15 s before the remote slot joined; players=1 at pre-init; natural `FightStarted`; `setinput=True starts=1`). Every start through our calls reaches `FightStarted=True` and never arms: contact after the slot join, mod-start `DoPreInitialization`+`InitiateEncounter`, trigger-invoked, and trigger-invoked with the peer withheld so pre-init sees players=1 (`battle-preinit-1-20261122-231019`, `battle-preinit-2-20261122-231818`; details in `local/qa/sos-reliability-report-20261122.md`). The withheld-peer restore also leaves `activeCoopPlayers=3` because the game re-joins the slot while our restore adds it.

Known alternative design (recorded 2026-11-22, not pursued now): **host-authority in the BattleTech sense** — the host runs the one fight and the guest sends commands. The feasibility read (`local/qa/sos-host-authority-feasibility-20261122.md`) shows it is **not reachable with the current representation**: on the host, the co-op slot's turn (`P:VALERE` / `PlayableCharacter_KidMoongirl(Clone)`) has no live command menu (`menu: dump role=host ... live=0 liveSelected=0`, in both a players=1 and a players=2 host encounter), no input phase (`phasepath setinput` count 0), and the game auto-resolves the attack window `FailDidNoPress` and leaves the fight sitting on that turn. A live menu and input phase exist only on the machine where that character is the local body. Host-authority would therefore require the guest's actor to be represented as a **local second player on the host** (so the fight renders its menu and input phase) with guest commands routed into it — a representation change, not a driver tweak.

Current route: the **walk-in** experiment — withhold the remote slot so pre-init sees players=1, walk the guest's own body into the encounter trigger with the scripted stick, and let the engine raise the contact itself (`path=own-trigger (contact)`); no `TriggerEncounter`, no `ApplyStart`. Result (2026-11-23, `local/qa/sos-walk-report-20261123.md`): the restore duplicate is fixed (`activeCoopPlayers=2`), but **the walk cannot raise this trigger** — `EncounterTrigger.OnTriggerEnter` receives the encounter object's collider (`collider='ENC_01 (TutoMana)' char=''`), never a player body, and the body did not move in either window it had (`moved=0.00` in 1.81 s while `PlayerDefaultState/Grounded`); the engine's own contact fires ~6 s after trigger discovery regardless. The withheld players=1 contact still does not arm (`path=own-trigger (contact) preinit=players1`, `FightStarted=True`, `enabled=False starts=0`; walk2, walk6). The only natural arm (real12) had pre-init `players=1 currentPlayer='ZALE'` — the contact happened before the co-op slot joined and before the local body swapped; every withheld start snapshots `currentPlayer='VALERE'`. Next candidate: **delay the co-op join / body swap until after the contact** (hold the `RemoteSlots` binding, or the body swap) so pre-init snapshots ZALE as real12 did. Full history: `local/qa/sos-next-session-20261122-3.md`.

**The walk-in route is a settled negative** (2026-11-23): the collider that enters `EncounterTrigger` is the encounter object itself, never a player body (`contact: trigger enter trigger='EncounterTrigger' collider='ENC_01 (TutoMana)' char=''`), and the guest's body did not move in either window it had (`moved=0.00` over 1.81 s in `PlayerDefaultState/Grounded`). This also explains why the trigger "fires at map entry" with nobody touching it: the encounter object enters the trigger on the game's own schedule (~6-6.5 s after trigger discovery). Walking cannot raise it.

**Current route: delay-join / delay-swap** (2026-11-23). Hold `RemoteSlots` binding and the guest's body swap until the encounter's contact, then join and swap during the intro — real12's actual sequence. The contact then snapshots `players=1 currentPlayer='ZALE'` (real12's condition; every previously attempted start snapshotted `currentPlayer='VALERE'`). The armed-handler check now follows the controller's current turn actor (not the fixed local actor) and logs `owner=`/`local=`, with an explicit `MISMATCH handler armed for '<A>' but this machine drives '<B>' — the guest's press cannot land (mapping, not timing)` line.

**Delay-join result (2026-11-23, `local/qa/sos-delayjoin-report-20261123.md`):** the route reproduces real12's start exactly — `players=1 currentPlayer='ZALE'` at pre-init, the slot joins 87 ms after the contact, the body swaps `ZALE -> VALERE` during the intro, and the fight presents VALERE's live command menu (`live=4 liveSelected=1`) with `owner='VALERE' local='VALERE'` (no mismatch). The handler still does not arm because the command menu is never confirmed: the game reads `UI_Confirm` (376 reads in 6 s) but the blind taps only move the cursor, and `BattleUiDriver` submitted pooled item entries instead of the command list. No `setinput`, no window, no hit in any delay-join run. Next step: deterministic command selection through the game's own selector (submit the live `BattleCommandListItem` command and the enemy target, or find why the scenario's confirm edge does not reach the selector). **Solved 2026-11-23 with a sticky-confirm lab flag** (`SOSO_SCRIPT_STICKY_CONFIRM=1`, UI_Confirm down reads stay true for the whole hold): `battle-delayjoin8-20261123-0600` achieved the first **natural arm** — `setinput value=True starts=1`, `BeginInputPhase open=True`, `armed-by=natural`, window open — with the delay-join start (`players=1 currentPlayer='ZALE'`). The armed actor is **ZALE** while the guest drives **VALERE** (`MISMATCH handler armed for 'ZALE' but this machine drives 'VALERE'`), so the guest's press cannot land and the QTE resolves `FailDidNoPress`. Real12's first player turn was VALERE; its swap happened +0.53 s after the contact, ours +0.08 s. Next lever (done): hold the join **and the swap** until the encounter's pre-init settles (release ~0.5 s after the contact). **FIRST NATURAL-RUN qa RESULT: `RESULT: PASS (15/15)`** in `battle-natural3-20261123-0945` — `armed-by=natural`, no MISMATCH (`owner='VALERE' local='VALERE'`), window, guest hit, host `peer hit received` → `host-applied peer hit path=HitHP broadcast=self hp=3/5 seq=17`, guest applied `hp=3/5 seq=17 (authority)`, HP parity 3/5 both, turn back to host; `local_start_assertions=PASS`, `peer_hit_assertions=PASS`. Enablers: delay-join/delay-swap with the pre-init gate, sticky `UI_Confirm`, host start re-broadcast for late peers, empty-party guard, pair restart (not guest-only), save-party citation gate, pre-encounter HP replay, and `-HostScriptDelay 14` to align the pair so the host's first hit lands after the guest's contact. **Three-in-a-row (2026-11-23):** the natural local-actor arm → window → guest hit → host apply → HP parity → turn back held in **3/3 consecutive runs** (`battle-natural3/4/5`, same flags); the clean `qa-battle` 15/15 held in **2/3** — natural5 scored 13/15 because the host's first hit landed before the guest's encounter was up and was folded into a snapshot the guest applied later (named timing cause, not the natural chain). natural4 shows the encounter's first player turn can be ZALE (the other player's actor on this machine), which auto-resolves and is sent as a peer hit before VALERE's natural arm; the refined `arm detected actor=… local=… by=natural` log distinguishes them.

Lab side effects on record: the post-save TitleScreen+titlePress stall now restarts the guest (bounded at 2 per run); a restarted guest can lose the host start and input stream (`epoch=0 inputIn=0`); a save transfer can land with an empty party (`party=[]`, delayjoin5).
