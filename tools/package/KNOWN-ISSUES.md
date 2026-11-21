# Known issues — Sea of Stars Online @VERSION@

Tested build: Sea of Stars **2.0.58728** (Unity 2021.3.25f1, IL2CPP).
Exe SHA-256: `8009B8C8F842E02C12F8576F3B3AEFCADDFC76048FE4D5233F5B5055BF08E427`.

This is not a finished co-op campaign. Everything below is stated at the strength of the evidence
that exists; anything not measured is written as unknown.

## What is proven

- **The plugin loads.** BepInEx 6 `6.0.0-pre.2` loads the plugin in this IL2CPP build (plugin log
  and generated interop assemblies).
- **Two clients connect over real Steam, minimized, with no keystrokes.** A friends-only lobby was
  created and joined by an **Invisible** peer; the host and guest each bound the other player's
  character to a real co-op slot, and each player's body moved on the other machine. Gate C:
  `RESULT: PASS (17/17)` for the friends-only run, and `17/17` for the public-lobby control arm.
- **Input replication both ways on the local mock transport.** Pair gate: `19/19` clean and `19/19`
  at 10% loss + 80 ms delay, both windows minimized.
- **Story snapshot.** A host blackboard/GPI snapshot applied on the peer with identical final state
  and `diff=0`. One real dialogue (the Archivist) was mirrored on the peer. `qa-story.py
  --require-snapshot`: `RESULT: PASS (24/24)`.
  - Caveat: that dialogue contained only a `show`; its `line`, `close` and `choice` checks passed
    without exercising those events.
- **One enemy actor streamed.** In a single observed run one enemy actor was streamed and its
  position agreed on both sides.

## What is not proven, or not implemented

- **Combat works for one fight, and only that.** A real fight was entered by contact in
  `ElderMistTrials` (`ENC_01 (TutoMana)`) from a crafted lab save: identical participants and turn
  order on both machines, the guest applied the host's encounter, and one hit was mirrored
  (`RESULT: PASS (19/19)`, `local/qa/battle-full-20261121-010232.qa.out`). Scope: one tutorial fight,
  three party members against one enemy, one damage event. Longer fights, multiple enemies, skills,
  items in combat and a second encounter are all unproven. Expect this to be rough.
- **Chests and loot work for one chest.** Opening `98940bbb…` in Mooncradle granted the item on the
  host and the peer received the same grant (`loot out seq=1 grants=1` -> `loot in … applied=1`,
  `qa-story --require-loot` PASS 24/24). Other chests, chests in other levels, inventory contents
  beyond the grant and shops are unproven.
- **Map transitions.** Implemented, never run. `LevelTravel.cs` (messages 52-55) lets the host drive a
  level change and the peer follow, with 35/35 unit tests, but the lab level has no reachable
  `LevelLoadingZone`, so no two-client run has exercised it. Treat as unproven: do not expect a door to
  work.
- **Save transfer.** Implemented, never run. `SaveTransfer.cs` (messages 56-58) lets the guest take the
  host's save at the **title screen** into a memory-only slot with saving disabled (25/25 unit tests,
  and `saveDisabled` is checked before every write), but no two-client run has exercised it. Until then,
  both players should start from the same save.
- **Three players on real Steam.** Unknown. The 2–3-player harness exists and is documented, but no
  real-Steam three-player run is recorded as evidence here. Only two-player sessions have been
  exercised end to end.
- **The rest of the campaign.** Enemies other than the one actor above, encounters, story effects
  beyond the one snapshot/dialogue, inventory contents and cutscenes are not synchronized. Each
  machine still simulates its own world for those.
- **Steam invites.** The mod does not handle Steam invites; "invite does nothing" is expected.
- **Lobby list.** Not implemented, and friends-only lobbies are not listable by Steam anyway. Join
  by lobby id only.

## Requirements that cause the most failures

- **The host must be signed in to Steam.** The host creates the lobby; with Steam not running or not
  signed in, no lobby id appears after F9. Both machines need Steam running and signed in.
- **The lobby is friends-only (the shipping default).** The hosting account must have the joining
  account on its Steam friends list. The mod never queries or verifies friendship. There is no
  public-lobby option in this package and no lobby list; the guest joins by the id it is given.
- **The same game build is required.** The installer pins the exe SHA-256 above. A different build
  may fail to load the plugin or behave differently; `install.ps1 -Verify` reports it.
- **The same save and area are required.** There is no save transfer; both players load the same
  save and stand in the same area before F9/F10.

## Known flake

- **One unexplained handshake failure.** In one of four identical two-client runs the session ended
  with `connected=False` (the peer never connected); the other three connected. The cause is
  unknown. Workaround: press F11, have the host press F9 to create a new lobby, then join again with
  F10. If it fails again, report the `plugin.log` from both machines.

## Other

- The installer and launchers are unsigned command/PowerShell files; Windows SmartScreen may warn.
- Uninstall removes the plugin but leaves BepInEx installed, as stated by Uninstall.cmd.
