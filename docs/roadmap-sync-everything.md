# Roadmap: sync everything else (2–3 players, headless)

Goal: two remote players join the host's story over Steam, each owning one party member
(`ZALE`, `VALERE`, `GARL`), with enemies, encounters, story effects, items and map transitions
shared — and every test runs **minimized**: no game window is ever shown, raised or focused.

Status today (verified): transport (Steam flat API + mock), session handshake, native co-op slot
binding, per-character input replication, pose correction. Not synced: encounters, world actors,
story, items, transitions, saves. Single peer only.

## Hard constraints

- **No visible windows.** Games start `-WindowStyle Minimized`, `SOSO_TEST_WINDOW=1`,
  `SOSO_LOAD_SLOT=0`. Input for tests comes from the scripted bot at the Rewired layer
  (`SOSO_SCRIPT_MOVE`, synthetic axes/buttons) — never from focus-dependent keystrokes.
- The VM is driven by PowerShell Direct, `Msvm_Keyboard` (WMI) and scheduled tasks; its console is
  never restored. Evidence is logs; a screenshot only via `PrintWindow` on a minimized window.
- Builds are blocked by a running game: kill copies before build/deploy, start them after.
- One authority per simulated thing. No actor is simulated by two machines.

## Player model (3 humans, 3 characters)

| Player | Owns | Runs on |
|---|---|---|
| host | `ZALE` (party leader) | host PC |
| guest 1 | `VALERE` | VM |
| guest 2 | `GARL` | second VM / second PC |

`SinglePlayerPlusManager.allPlayers` already holds 3 `SinglePlayerPlusPlayer` slots, and the party is
3 characters, so the game's own structure covers it. Each machine binds the *other* players'
characters to its own co-op slots (slots 1 and 2), marks those `PlayerInputs` as remote, and keeps
its own character local. Ownership map is exchanged in the handshake (player id → character id),
which replaces today's single `peerCharacterId`.

## Work slices (parallelisable)

Contract first (me), then agents can run in parallel. Each slice owns its files; nothing else edits
them.

### S0 — contract (me, before any agent)
- `Session`: N peers (`PeerId` → per-peer state), handshake carries `playerIndex`, `characterId`,
  `sceneHash`; input/pose routed per peer.
- `ITransport`: unchanged (`Members`, `Send(peer, …)`, `Received`) — already multi-peer capable.
- Shared `OwnershipMap` (player → character) and `SessionRegistry` (peer → ownership/scene/input).
- Files: `src/SeaOfStarsOnline/Session.cs`, `Net/ITransport.cs` docs, `Ownership.cs` (new).

### S1 — multi-peer session + slot management
Files: `GameSync.cs`, `RemoteSlot.cs` (generalise to `RemoteSlots`), `Plugin.cs` env for role.
Acceptance: three clients (mock) connect; each logs the two peers; each binds the other two
characters to slots 1/2 with `joins` per slot; no duplicate character; no slot claimed twice.

### S2 — encounter / combat authority
Files: `EncounterSync.cs` (new), patches on `EncounterPlayersManager`,
`AbstractEncounterPlayerSlotAssignator`, `PlayerCombatActor`.
Design: host decides battle start/end, turn order, HP; peers apply. Remote turn input already
flows; add `GetAdvanceTime`/`GetRewindTime` overrides for timed hits.
Acceptance: battle started on the host exists on both clients with the same participants and turn
order; damage applied once (no double apply); a client-started encounter is forwarded to the host
and accepted or rejected deterministically.

### S3 — world actors (enemies, NPCs, interactables)
Files: `ActorSync.cs` (new), `tools/ownership` pattern for epochs.
Design: host streams actor transforms/animations/HP; clients render from the stream and never
simulate; ownership handoff with epochs so a stale owner cannot resurrect an actor.
Acceptance: actors in view match host within tolerance; killing an enemy on the host removes it on
clients once; no actor is driven by two machines (assert via ownership epochs in logs).

### S4 — story by effects
Files: `StorySync.cs` (new), hooks on `InteractiveObjectUser`, `CoopInteractionHandler`,
`BlackboardVariable`-backed flags.
Design: capture effects (flag set, chest opened, lever pulled, dialogue line advanced) on the
authority and apply them on peers — never replay the script that produced them.
Acceptance: advancing dialogue on the host advances on peers; a chest/lever opens once on all
sides; quest flag diffs are empty after a scripted sequence.

### S5 — transitions + saves
Files: `LevelTravel.cs`, `SaveTransfer.cs` (new).
Design: host chooses the map; peers follow (scene load + spawn position). Save transfer so a guest
joins an existing run; `SaveManager.LoadSaveSlot` / `TitleScreen.OnContinue` already proven as entry
points.
Acceptance: host walks through a door → all copies end in the same scene at the same spawn; a
fresh client reaches the host's save state and plays.

### S6 — bots and harness (parallel with S1–S5, owns tools only)
Files: `tools/bot-scenarios/*.json` (new), `tools/qa-three-client.py` (new), extend
`tools/two-client.ps1` to N copies and to the VM as a client.
Bot: scripted action sequence per player (walk, interact, high-five, attack window) driven at the
Rewired layer with per-player assertion hooks; scenario files make runs reproducible.
Acceptance: `RESULT: PASS` for a 3-client mock run and for host+VM over real Steam; loss/delay run
passes the same assertions.

### S7 — headless orchestration (owns scripts only)
Files: `tools/vm/*`, `tools/steam-host.ps1`.
Design: one command brings up host game, two clients (VM(s)), waits for `coop: remote player bound`
on all sides, runs the bot scenario, collects logs, tears down. No window ever shown.
Acceptance: a single command reproduces the full N-player run and prints the QA summary.

## How the agents will be used

- I own S0 and integration (plus any file two slices would otherwise both touch).
- After S0 lands, spawn agents for S1/S2/S3 in parallel (disjoint files), then S4/S5, with S6/S7
  running alongside.
- Each agent gets: its file list, the contract text, the acceptance test, and the rule that it must
  not run builds/tests mid-flight (I run one build and one QA pass per wave).
- Any agent that needs a fact from the dump (`local/dump/dump.cs`, not committed) gets the exact
  type/method names in its task, so it does not re-dump.

## Gate D debug entry (battle without a window or keystroke)

The saved session is in `Mooncradle_Art`, which has no guaranteed encounter trigger near the spawn.
Gate D therefore gets an env-gated entry point on the host: `SOSO_DEBUG_ENCOUNTER=1` makes
`EncounterSync` call the nearest `Encounter`'s `InitiateEncounter(initiator)` once (logged as
`debug: encounter forced key=… dist=…`), so the battle path itself (start broadcast, participants,
turn order, one damage event) is what gets tested, not the walk to a trigger. The report must say the
battle was reached by the debug flag, not by walking.

## QA matrix (every wave)

| Run | Clients | Transport | Conditions |
|---|---|---|---|
| smoke | 1 | mock | boots, reaches gameplay, no patch errors |
| pair | 2 | mock | existing 19 assertions |
| trio | 3 | mock | per-character ownership + movement agreement |
| trio loss | 3 | mock | 10% loss + 80 ms delay |
| real steam | 3 (host + 2 VMs) | Steam 480 | same assertions, relayed |

## Known risks

- `GetNumLobbyMembers` is stale on the lobby owner in this game; the accepted-session set is the
  source of truth (already implemented).
- Only the host's `LobbyCreated_t` arrives via manual dispatch; membership must come from callbacks.
- The VM has no GPU (`d3d11` via Hyper-V basic adapter): the guest renders slowly. Sync assertions
  rely on logs, not frame rate.
- Combat timing (`GetAdvanceTime`) is not yet overridden — needed before S2 acceptance.
- Both Steam clients on one NAT failed until the VM was bridged onto the LAN; keep the external
  switch for real-Steam runs.
