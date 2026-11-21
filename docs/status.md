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
  DLL and recorded zero drops, but its label is the non-shared one, so it was not a `--shared-root`
  judgement; 17/17 is not reproduced.
- **VM (own LocalLow)**: `local/qa/gate-save-20261121-112920/` is `FAIL (16/17)` — every save
  assertion passed with byte-identical files; only story-state convergence differed. The
  `-StopVmAfterGateC` attempt at `local/qa/gate-save-20261121-115610/` is `FAIL (4/7)` and proves
  **nothing about transfer**: the gate's live detector matched a previous session's `save: applied`
  in an uncleared guest log, the guest stayed in scene `Empty`, never reached `TitleScreen`, and
  never requested (`requests=0`). Fix 1 (settle) executed, but with no transfer it proves only the
  wait loop. Fix 2 never ran: `-StopVmAfterGateC` was not a declared parameter, so it landed in
  `$args` and the stop branch was skipped (VM, flag, lock and guest game survived).

## Code fixes committed 2026-11-21 (gate-c; only the first is exercised by a run)

- `6533c71` — `$evidence = Join-Path '…\visible'` had one argument, so the elevated console prompted
  `Supply values for the following parameters: ChildPath:` and the gate hung before writing its run
  log or `vm-running.flag`. This is the real cause of the "stalled at lease: acquired" attempts;
  fixed and confirmed by the 11:56 run getting past deploy.
- `6631238` — declares `[switch]$StopVmAfterGateC`; clears the guest `plugin.log` at deploy and
  latches the `sent`/`applied` detectors; prints the guest scene, `IsTitleScene` result and log
  growth each tick; stops the guest and releases `game.lease`/`gate-c.lock` on the save branch's
  early exit. Not yet exercised by a run.

## C2-host friends-only — measured, not clean

`local/qa/C2-host-20261121-111758.qa.out` — `FAIL (15/17)`, but the behaviour is measured: same map
(`Mooncradle_Art`), friends-only lobby, both accounts Invisible, host walked 39.17 m, the guest's copy of
the host moved 25.00 m and ended on the host (`delta 0.00`). The two failures happen after the walk:
the VM guest process exits (`peers=[1:VALERE:down]`), so the host samples disconnected/unbound.
No clean 17/17 host-walk artifact exists, and the visible re-attempt has not run since `6533c71`
(the earlier attempt hung on the `Join-Path` prompt).

## Not verified

- Save transfer: no 17/17 currently reproduced. The shared-root re-run fails one assertion on a
  post-apply duplicate drop; the VM transfer has no clean run. Whether the duplicate drop is
  intermittent or systematic is unknown — one re-run is not enough to say.
- Only one chest, one fight, one door — no broad coverage of encounters, bosses, or chests.
- Dialogue: `show` mirrored only; `line`, `close` and `choice` never exercised.
- Friends-only host-walks: no clean pass (VM guest exits mid-run); friends-only guest-walks is the clean
  real-Steam evidence (`C2-guest` 17/17), and the public-arm C-host is the only clean host-walks run.
- `SOSO_SAVE_DIR`: partial — index and options redirect, slot files do not; a run with only that override
  stalls at TitleScreen.
- Real-Steam runs depend on the lab VM, whose guest exits or stalls mid-run intermittently; each
  attempt is a multi-minute window.
- Gate-C elevated runs used to hang on a hidden `Join-Path` prompt; `6533c71` fixes it, but the
  visible C2-host run has not been re-attempted since.

## Recent attempts (2026-11-21)

- 11:56 save-transfer (VM): `FAIL (4/7)`, no transfer; the guest sat in scene `Empty` and never
  reached `TitleScreen`; the detector matched a stale guest log. The gate left the VM, flag, lock,
  lease and guest game behind (fix 2 was dead code); cleared by hand with `local/stop-vm.ps1`.
- Earlier visible C2-host attempt: stalled before launch on the `Join-Path` prompt; no new
  screenshots. The latest measured C2-host run remains `C2-host-20261121-111758` (15/17, walk chain
  passed).
