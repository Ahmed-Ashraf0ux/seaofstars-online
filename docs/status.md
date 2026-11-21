# Project status — Sea of Stars online co-op

Updated 2026-11-21. Evidence lives under `local/qa/` and `local/evidence/`; this file names the
artifacts, not the claims.

## Green with artifacts

| Slice | Artifact | Result |
|---|---|---|
| Combat sync — real contact fight (Elder Mist, crafted save) | `local/qa/battle-full-20261121-010232.qa.out` | `PASS (19/19)` — same participants and turn order on both machines; one `combat: hit seq=36` mirrored as `combat: hp seq=36` |
| Chest + mirrored loot | `local/qa/story-chest-20261121-093246.qa.out` | `PASS (24/24)` with `--require-loot` — `loot out seq=1 grants=1` → `loot in seq=1 applied=1` |
| Level transition (Moorlands active door) | `local/qa/travel6-20261121-095112.qa.out` | `PASS (33/33)` — commit/apply, same level and entrance, queued commits |
| Story dialogue mirroring | `local/qa/story-archivist-20261120-231310.strict.story.out` | `PASS (24/24)` — `dialog out show` → `dialog in` with box remap |
| Mock baseline + loss | `local/qa/acceptance-20261121-101309/gate-a*` | `PASS (19/19)` each (clean and 10 % loss / 80 ms) |

## Save transfer — memory-only; no current 17/17

The guest applies the host's save in memory and writes nothing to disk. That is measured on both
topologies, but neither current run reaches 17/17:

- **Shared root (two mock copies, one LocalLow), re-run 2026-11-21 12:08**:
  `local/qa/save-transfer-shared-20261121-120847.qa.out` — `FAIL (16/17)`. Both blobs were sent,
  received and applied (`seq=1`, `seq=2`), the final story state matched and the save folder was
  byte-identical (before=4 after=4). The one failure is `no save message was dropped: dropped=1
  ['applying']`: the guest applied `seq=2` at `10:09:26.010` and then logged
  `save: dropped reason=applying seq=2` at `10:09:26.134` — a duplicate arriving 124 ms after the
  apply. The older `local/qa/save-transfer-20261121-101003.qa.out` (`PASS 17/17`) used the same
  DLL and recorded zero drops, but its label is the non-shared one: it was not a `--shared-root`
  judgement, so nothing about the shared-root claim was ever proven by it. 17/17 is not reproduced.

  The duplicate is not a host retry: the host logged one `save: send seq=2` and its status reads
  `sent=2 chunks=2 acks=2`, and the guest applied and acked seq=2 at `10:09:26.010`. The second
  copy is the lab transport's: `MockTransport` sends every reliable frame three times
  (`Net/MockTransport.cs:234-240`), and the delayed copies call `SendDatagram(incrementSeq:false)`,
  which stamps the *current* `_seq` (`:246`), so any intervening datagram gives a copy a fresh
  sequence and it passes the receiver's `_seen` dedup (`:201`). `SaveTransfer` then refuses the
  duplicate while `_applying` (`SaveTransfer.cs:1007`, `:1231`), which is correct duplicate
  rejection, not data loss. Story snapshots show the same double delivery (`recv seq=20` twice,
  both skipped). The observable drop needs the duplicate to land inside the apply window, so it is
  timing-dependent; the 101003 run logged none.

  Fixed afterwards: `MockTransport` now stamps the transport sequence once per reliable frame and
  reuses it for the delayed copies, and `qa-save.py` splits the drop assertion into a failing
  "not a duplicate of an applied seq" check and a reported "duplicate drops are all of
  already-applied sequences" check (18 assertions now). The same shared-root run after the fix is
  `PASS (18/18)` with zero drops: `local/qa/save-transfer-shared-20261121-123156.qa.out`. Gate A
  clean and loss remain `PASS (19/19)` on the rebuilt plugin
  (`A-20261121-122916.qa.out`, `loss-20261121-123033.qa.out`).
- **VM (own LocalLow)**: `local/qa/gate-save-20261121-112920/` is `FAIL (16/17)` — every save
  assertion passed with byte-identical files; only story-state convergence differed. The
  `-StopVmAfterGateC` attempt at `local/qa/gate-save-20261121-115610/` is `FAIL (4/7)` and proves
  **nothing about transfer**: the gate's live detector matched a previous session's `save: applied`
  in an uncleared guest log, the guest stayed in scene `Empty`, never reached `TitleScreen`, and
  never requested (`requests=0`). Fix 1 (settle) executed, but with no transfer it proves only the
  wait loop. Fix 2 never ran: `-StopVmAfterGateC` was not a declared parameter, so it landed in
  `$args` and the stop branch was skipped (VM, flag, lock and guest game survived).

  After those fixes, two warm attempts could not get the guest past load, including after a fresh
  VM start at 5 GiB: `plugin.log` is six lines and stops at
  `script: init logActions=False scriptFile='<none>'` (`10:22:05.627Z`), with no scene transition,
  while the process stays alive. There is no Unity `Player.log`; the only OS evidence is
  `Winsrv 10002 … terminated because it was hung: SeaOfStars.exe` from the forced stop. The
  VM save-transfer run with the fixed gate was therefore **not made**: the guest never reaches
  `TitleScreen`, where the request fires.

## Code fixes committed 2026-11-21

- `6533c71` — `$evidence = Join-Path '…\visible'` had one argument, so the elevated console prompted
  `Supply values for the following parameters: ChildPath:` and the gate hung before writing its run
  log or `vm-running.flag`. This is the real cause of the "stalled at lease: acquired" attempts;
  fixed and confirmed by the 11:56 run getting past deploy.
- `6631238` — declares `[switch]$StopVmAfterGateC`; clears the guest `plugin.log` at deploy and
  latches the `sent`/`applied` detectors; prints the guest scene, `IsTitleScene` result and log
  growth each tick; stops the guest and releases `game.lease`/`gate-c.lock` on the save branch's
  early exit. Not yet exercised by a run: the guest could not be warmed, so the gate was not
  launched.
- `Net/MockTransport.cs` — delayed reliable copies now carry the transport sequence stamped on the
  original frame instead of the live `_seq`; the receiver's dedup can see them. Validated by the
  shared-root save transfer going from one benign duplicate drop to zero.
- `tools/qa-save.py` — the single "no save message was dropped" check is split into a failing
  "not a duplicate of an applied seq" check and a reported "duplicate drops are all of
  already-applied sequences" check (18 assertions).

## C2-host friends-only — measured, not clean

`local/qa/C2-host-20261121-111758.qa.out` — `FAIL (15/17)`, but the behaviour is measured: same map
(`Mooncradle_Art`), friends-only lobby, both accounts Invisible, host walked 39.17 m, the guest's copy of
the host moved 25.00 m and ended on the host (`delta 0.00`). The two failures happen after the walk:
the VM guest process exits (`peers=[1:VALERE:down]`), so the host samples disconnected/unbound.
No clean 17/17 host-walk artifact exists, and the visible re-attempt has not run since `6533c71`
(the earlier attempt hung on the `Join-Path` prompt).

## Not verified

- Save transfer: shared root is now `PASS (18/18)` after the mock-transport fix; the VM path is
  blocked by the guest load hang (below), so no VM transfer has run with the fixed gate.
- Only one chest, one fight, one door — no broad coverage of encounters, bosses, or chests.
- Dialogue: `show` mirrored only; `line`, `close` and `choice` never exercised.
- Friends-only host-walks: no clean pass (VM guest exits mid-run); friends-only guest-walks is the clean
  real-Steam evidence (`C2-guest` 17/17), and the public-arm C-host is the only clean host-walks run.
- `SOSO_SAVE_DIR`: partial — index and options redirect, slot files do not; a run with only that override
  stalls at TitleScreen.
- Real-Steam runs depend on the lab VM. On 2026-11-21 the guest hung during load before any scene
  transition on every attempt (two warm launches, one on a fresh 5 GiB VM). No VM save-transfer run
  with the fixed gate was possible, so fix 2 (`-StopVmAfterGateC`) is wired and parameter-binding
  checked but unproven by a run, and the new per-tick guest-scene line is unexercised.
- Gate-C elevated runs used to hang on a hidden `Join-Path` prompt; `6533c71` fixes it, but the
  visible C2-host run has not been re-attempted since.

## Recent attempts (2026-11-21)

- 11:56 save-transfer (VM): `FAIL (4/7)`, no transfer; the guest sat in scene `Empty` and never
  reached `TitleScreen`; the detector matched a stale guest log. The gate left the VM, flag, lock,
  lease and guest game behind (fix 2 was dead code); cleared by hand with `local/stop-vm.ps1`.
- 12:16 and 12:21 warm launches (VM): the guest game started and stayed alive but never reached
  `TitleScreen`; its plugin log stopped at `script: init` both times, the second after a fresh VM
  start at 5 GiB. Evidence: `local/qa/guest-warmlog.txt`, `local/qa/guest-warmlog-2.txt`,
  `local/warm2.txt`. The gate was not launched.
- Earlier visible C2-host attempt: stalled before launch on the `Join-Path` prompt; no new
  screenshots. The latest measured C2-host run remains `C2-host-20261121-111758` (15/17, walk chain
  passed).
