# Friends-only lobbies and Invisible accounts

**Shipping default:** the host creates a **friends-only** lobby (`k_ELobbyTypeFriendsOnly`, value 1);
the lab must leave **`SOSO_LOBBY_PUBLIC` unset** for a real friends-only run. Any value other than
`1` also selects friends-only, but only *unset* is the path a player takes. `-PublicLobby` on
`tools\gate-c.ps1` is the explicit control arm, not the default.

The earlier premise for public lobbies was wrong. The two lab accounts (`:3`, 76561199163564981;
`a.ashraf.yehia`, 76561199521689184) are Steam friends, and both are run as **Invisible**. A public
lobby was a deviation built on the belief that they were not friends. The mod did not change when
this was corrected: `SteamTransport.Host` has always treated friends-only as the default and
`SOSO_LOBBY_PUBLIC=1` as the opt-out.

## What Gate C records per run

`tools\gate-c.ps1` writes `<label>-<stamp>.lobby.txt` next to the usual `.qa.out`, `.host.log`,
`.guest.log` and `.run.log` (`label` is `C2-<mover>` by default, `C-<mover>` with `-PublicLobby`).
The same lines are echoed into `run.log`. The gate itself changes no run behaviour: it reads the
plugin log and Steam's own files.

| Evidence line | Source | What it proves / its limit |
|---|---|---|
| `requested_type` | the `-PublicLobby` switch | what the *gate* asked for |
| `env.SOSO_LOBBY_PUBLIC.host` | the gate process environment at launch | `unset` is the shipping path; `1` is the control |
| `env.SOSO_LOBBY_PUBLIC.guest` | the guest `gate-c.cmd` | always cleared; `Join()` never reads it |
| `presence.host.at_launch` | Steam `loginusers.vdf` + `FriendStoreLocalPrefs` (`ePersonaState`) | persona selected before the game starts; 7 = Invisible |
| `presence.guest.at_launch` | same, inside the VM | snapshot taken before the guest game starts |
| `presence.host.mod` | plugin `steam: persona state=…` from `Host()` | the host's own `GetPersonaState()` at lobby creation |
| `presence.guest.mod` | plugin `steam: persona state=…` from `Join()` | the guest's own `GetPersonaState()` at join; log-only line added 2026-11-20 |
| `account.*.plugin` | `transport: steam id …` in each plugin log | which Steam account the game actually bound |
| `lobby.created.type` | plugin `steam: creating lobby type=…` | the type the mod actually requested |
| `lobby.created.EResult` | plugin `steam: lobby created <id>` or `lobby create returned result <n>` | `1` is inferred from the success line; the mod logs only non-1 results |
| `lobby.id` | plugin `steam: lobby created <id>` | the id the guest was told to join |
| `join.attempt` | guest plugin `auto: joining '<id>' from SOSO_JOIN` | the join path used: lobby id, never an invite or a list |
| `join.EResponse` | guest `steam: joined lobby …` or `lobby join failed (response <n>)` | `1` is inferred from the success line; the mod logs only non-1 responses |
| `invite.path` | constant for this harness | the overlay is suppressed (`SOSO_NO_OVERLAY=1`) and the mod has no invite-join handler |
| `enumerate` | constant for this mod | no `RequestLobbyList` binding exists; friends-only lobbies are not listable anyway |
| `peer.seen_by_host` | host `session: … members=N` + `session accepted with` lines | the host saw the peer as a lobby member and accepted its session |

Two parser rules worth knowing:

- A **success line wins**. In real runs the plugin logs `steam: Create call … failed (failed=True)`
  and `steam: Join call … failed (failed=True)` *after* `lobby created` / `joined lobby`, because the
  polling fallback re-reads a call the manual-dispatch path already handled. Read
  `lobby.created.EResult` / `join.EResponse`, not the `call … failed` lines.
- The `at_launch` presence values are **client-side selections** read before the game starts. The
  plugin's own `GetPersonaState()` is logged on the host at `Host()` and on the guest at `Join()`
  (`presence.*.mod`). An Invisible state is deliberately never published (see below), so the host
  cannot read its friend's true persona through Steam either.

Version note (2026-11-20): the plugin used to log persona only in `Host()`, so a joining guest had
no `steam: persona state=` line and `qa-realsteam.py`'s guest assertion could never pass. The line
was added to `SteamTransport.Join()` — a `Diag.Log` call only, with the same fields as the host
line, no transport behaviour change — so the existing assertion is now true and Gate C can reach
`RESULT: PASS (17/17)` honestly. The `at_launch` readings still come from Steam's client files
because they are snapshotted before the game starts. On the host side,
`FriendStoreLocalPrefs.ePersonaState` agreed with the plugin's `GetPersonaState()` (both `1`) in the
2026-11-20 19:47 run, so the client-file proxy is usable; every evidence line names its source.

Do not assume a client is in the status you intended: in that same 19:47 run the host logged
`steam: persona state=1` (Online), not 7. `presence.*.at_launch` is the record of what the matrix
cell actually was.

## Run matrix

Set each account's status in the Steam friends list **before** launching the gate; the gate snapshots
both sides at launch. Run each cell in both directions (`-Mover guest`, `-Mover host`), because each
direction is a separate acceptance quote.

| Cell | Lobby type | Host presence | Guest presence | Command | What the cell proves |
|---|---|---|---|---|---|
| F1 | friends-only | Invisible (7) | Invisible (7) | `powershell -File tools\gate-c.ps1 -Mover guest` | the shipping configuration: friends-only works when neither account is visible |
| F2 | friends-only | Online (1) | Invisible (7) | same command | holds lobby type constant while one side is visible; compared with F1 it isolates one-sided invisibility |
| F3 | friends-only | Invisible (7) | Online (1) | same command | mirror of F2; catches a host-only or guest-only cause |
| P1 | public | Invisible (7) | Invisible (7) | `powershell -File tools\gate-c.ps1 -Mover guest -PublicLobby` | control: isolates lobby type from transport, network and persona |

`-Mover host` is the same cell with the scripted walk on the other side; it changes movement
assertions only, not lobby behaviour.

### What each outcome means

| Evidence | Reading |
|---|---|
| F1: `lobby.created.type=friends-only`, `EResult=1`, `join.EResponse=1`, `peer.seen_by_host=members=2` | friends-only is fine while both accounts are Invisible; the shipping default is validated |
| F1 fails, F2 and F3 pass | one-sided visibility works while both-hidden fails: the combination, or the specific accounts, is implicated — rerun F1 to rule out noise |
| F1 and F2/F3 all fail, P1 passes | the friend/type gate is the differentiator: friendship, `SetLobbyJoinable`, or the lobby type itself — not the network or the relay |
| F1 passes, F2/F3 fail | visible status is implicated (or the run is noisy); rerun before drawing a conclusion |
| P1 fails too | transport, relay or VM/network problem (bridged switch, Steam not running, wrong app) — lobby type is not implicated |
| any cell: `join.EResponse=2` | the lobby no longer exists: host exited, the id is from a previous run, or the host never created this run's lobby |
| any cell: no `lobby.id` and `EResult` is a non-1 number | the failure is at creation, before any join; decode the `EResult` |

## Reading the evidence in order

1. `requested_type` and `env.SOSO_LOBBY_PUBLIC.host` — did the run ask for what you think it did?
2. `lobby.created.type` — did the mod agree? A mismatch logs a `WARNING` in `run.log` and in
   `.lobby.txt`.
3. `lobby.created.EResult` — did Steam create the lobby?
4. `join.attempt` and `join.EResponse` — did the guest reach `LobbyEnter_t`, and what did Steam say?
5. `peer.seen_by_host` — did membership and the session handshake actually complete?

### `LobbyCreated_t.m_eResult` (`EResult`)

| Value | Name | Meaning / next check |
|---|---|---|
| 1 | `k_EResultOK` | lobby created; `m_ulSteamIDLobby` is valid |
| 2 | `k_EResultFail` | Steam replied with an internal error; retry the run before believing anything else |
| 3 | `k_EResultNoConnection` | the client has no back-end connection; check Steam is online (Invisible is still online) |
| 15 | `k_EResultAccessDenied` | the app is not allowed to create lobbies, or this client's account has no rights to the app |
| 16 | `k_EResultTimeout` | Steam servers did not answer; network/firewall |
| 20 | `k_EResultServiceUnavailable` | Steam backend unavailable; retry later |
| 25 | `k_EResultLimitExceeded` | the client created too many lobbies; wait, then rerun |

### `LobbyEnter_t.m_EChatRoomEnterResponse`

| Value | Name | Meaning / next check |
|---|---|---|
| 1 | `Success` | joined; then check the `soso` tag and membership |
| 2 | `DoesntExist` | lobby closed or id from another run |
| 3 | `NotAllowed` | not friends, lobby not joinable, or `m_bLocked` (invite-only) |
| 4 | `Full` | the lobby is at `MaxMembers` (4 here) |
| 5 | `Error` | unexpected; read the surrounding guest lines |
| 6 | `Banned` | guest is banned from the lobby |
| 7 | `Limited` | guest is a limited Steam account (no purchases); friends-only is not the cause |
| 10 / 11 | `MemberBlockedYou` / `YouBlockedMember` | a block exists between the accounts |
| 15 | `RatelimitExceeded` | too many join attempts in a short window; wait and rerun |

## Diagnosis checklist: "a friend who is Invisible cannot join"

### 1. Which join path is actually being used?

The three paths have different gates, and only one of them exists in this mod.

- **Invite.** `InviteUserToLobby` (or the overlay invite dialog) sends the friend a join link; if the
  game is running, Steam delivers a `GameLobbyJoinRequested_t` callback when the friend accepts, and
  Valve's docs leave it to the game to obey it. This mod does **not** bind that callback (see
  `src\SeaOfStarsOnline\Net\SteamApi.cs`), and the gate runs with `SOSO_NO_OVERLAY=1`, so the invite
  path is never exercised and cannot explain a Gate C join. An "invite does nothing" report is
  expected in this build; treat it as an unimplemented join path, not a Steam setting.
- **Lobby id.** This is the only implemented path: the host's `steam: lobby created <id>` is passed
  to the guest as `SOSO_JOIN`, which calls `JoinLobby`. `LobbyEnter_t` is the observable. A stale or
  mistyped id gives response 2; the gate already warns if the guest joined a different id than the
  one it created.
- **Lobby list.** There is no list path at all: the mod binds no `RequestLobbyList`. Independently,
  Valve's docs say `RequestLobbyList` returns only joinable, non-full lobbies of type `Public` or
  `Invisible`; a `FriendsOnly` lobby is **never** returned. "The friend cannot see the lobby in a
  list" is therefore expected behaviour, not a bug to chase. Join by id (or invite, once implemented)
  is the supported route.

### 2. Did the callbacks arrive?

The mod runs manual dispatch on its **own** Steam pipe (`SteamAPI_ManualDispatch_*`) so it does not
steal the game's callbacks. `LobbyCreated_t` (513) and `LobbyEnter_t` (504) can arrive two ways:
through `SteamAPICallCompleted_t` (703) in the dispatch loop, or through the polling fallback
(`IsAPICallCompleted` + `GetAPICallResult`). Both paths call the same handlers.

In the logs:

- host: `steam: callback 513` around `steam: lobby created <id>`. The 703 path itself logs nothing
  extra; the handler's success or failure line is the evidence either way. Absence of the success
  line means neither path delivered the result.
- guest: `steam: joined lobby <id>, owner <steamid>` or
  `steam: lobby join failed (response <n>)`; `steam: Join call … failed` without either line means
  the call never produced a `LobbyEnter_t`.
- Ignore `Create call … failed` / `Join call … failed` when the success line is present (parser rule
  above). If only the call-failed line exists, the polling fallback saw a failed call and the
  callback path did not deliver.

A lobby that is created (`lobby created …`) but never entered (`no LobbyEnter_t`) is a callback or
join-attempt problem, not a friends-only or persona problem.

### 3. Does Invisible matter?

`k_EPersonaStateInvisible` is documented as "Online, but appears offline to friends. This status is
never published to clients." Two consequences:

- The other account's friends list will show the account as offline even though it is connected.
  That is normal and is not evidence of a failed join.
- Because the state is never published, you cannot verify a friend's Invisible state from the other
  client; the gate's per-side value comes from that side's Steam config (see the limitation above).

Valve's lobby documentation does not condition `JoinLobby`, friends-only membership, or
`InviteUserToLobby` on persona state. `k_ELobbyTypeFriendsOnly` is documented as "Joinable by friends
and invitees", so the gate is the friendship relation (and the invite list), not presence. Invisible
is presentation. So do **not** start by "making the account visible": first read `EResult` /
`EResponse`, then check friendship and joinability. If a cell only fails while one side is invisible
and passes when both are visible, record that as an observation with the per-side evidence — it is an
unusual outcome, not the documented behaviour.

### 4. Steam settings that gate each path

| Setting / condition | Gates | Where to check |
|---|---|---|
| The two accounts are actually Steam friends | friends-only join (a non-friend or non-invitee is refused) | Steam friends list; not queried by the mod |
| Both clients logged in and online (Invisible counts as online) | any join | `presence.*.at_launch`, `steam.running.*`, `account.*.plugin` |
| Guest logged into the intended account | any join; wrong account looks like "not friends" | `account.guest.plugin` vs the expected SteamID |
| App 480 and this install's `steam_appid.txt` | `CreateLobby` / `JoinLobby` at all | `EResult`; plugin `transport: steam id …` |
| Lobby is joinable (`SetLobbyJoinable(true)`, the default) | join by id *and* invite; disabled also removes it from search | mod calls it on creation; a `NotAllowed` with friendship intact points here |
| Lobby not full (`MaxMembers = 4`) | join | `Full` response |
| `m_bLocked` (invite-only) | join by id | `LobbyEnter_t`; the mod does not log it — `SetLobbyJoinable` is the only joinability switch it touches |
| Limited account (no purchases) | `AccessDenied` at creation, `Limited` at join | Steam account settings |
| Blocked user | join | responses 10/11 |
| Join rate limit | repeated quick reruns | response 15; wait before rerunning |
| Same LAN reachability (bridged external switch) | relay and session acceptance, not lobby membership | `docs\headless-lab.md`, `tools\vm\bridge-net.ps1` |
| Lobby still alive | join | host process running; response 2 if it exited |

## What this gate does not prove

- **Enumeration.** Not attempted and not implementable without a source change; friends-only lobbies
  are not listable by design.
- **Invites.** Suppressed in the harness and not handled by the mod.
- **Friendship.** The mod never calls the friends API; verify it in the Steam client. The run records
  the account ids each client bound, which is what you compare against the expected pair.
- **Guest persona at the exact launch moment.** `presence.guest.at_launch` is read from Steam's
  client files before the guest starts; the guest's own `GetPersonaState()` is logged when `Join()`
  runs, a few seconds later (`presence.guest.mod`).

## Related lab paths

`tools\run-lab.ps1` and `tools\steam-host.ps1` now also leave `SOSO_LOBBY_PUBLIC` **unset** by
default (friends-only, the shipping path); pass `-PublicLobby` for the control arm. This replaces
the earlier behaviour where real-Steam lab runs always forced a public lobby, which meant no lab
run could ever exercise the shipping configuration. Gate C itself has always had the switch and
defaults to friends-only.

## Sources

- Steamworks, `ISteamMatchmaking`: `ELobbyType`, `RequestLobbyList`, `LobbyCreated_t`, `LobbyEnter_t`,
  `SetLobbyJoinable` — <https://partner.steamgames.com/doc/api/ISteamMatchmaking>
- Steamworks, matchmaking overview (invites, `GameLobbyJoinRequested_t`) —
  <https://partner.steamgames.com/doc/features/multiplayer/matchmaking>
- `EPersonaState`, `EChatRoomEnterResponse`, `EResult` enum comments (Steamworks.NET) —
  <https://github.com/rlabrecque/Steamworks.NET/blob/master/com.rlabrecque.steamworks.net/Runtime/autogen/SteamEnums.cs>
