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

## Save transfer — proven on two machines, memory-only

VM run: `local/qa/gate-save-20261121-112920/` (`qa.out`, both logs, manifests).
`RESULT: FAIL (16/17)` — every save-transfer assertion passed: one `save: send` → one `save: applied`,
identical wire hash, host level and party, GPI applied, no reject/drop, and the guest's save folder was
**byte-identical before and after** (4 files, same MD5s). The single failure is story-state convergence
(host `cbf2…:cbf2…` vs guest `cbf2…:df82…`) — the host's story status had not published the state it
sent at sample time; a settle before the final read is implemented but not yet re-run.

In its own words: **the guest applies the host's save in memory and writes nothing to disk** — proven on
a shared root (`local/qa/save-transfer-20261121-101003.qa.out`, `PASS (17/17)`) and on a separate VM
whose four save files are identical before and after the transfer.

## C2-host friends-only — measured, not clean

`local/qa/C2-host-20261121-111758.qa.out` — `FAIL (15/17)`, but the behaviour is measured: same map
(`Mooncradle_Art`), friends-only lobby, both accounts Invisible, host walked 39.17 m, the guest's copy of
the host moved 25.00 m and ended on the host (`delta 0.00`). The two failures happen after the walk:
the VM guest process exits (`peers=[1:VALERE:down]`), so the host samples disconnected/unbound.
No clean 17/17 host-walk artifact exists.

## Not verified

- Only one chest, one fight, one door — no broad coverage of encounters, bosses, or chests.
- Dialogue: `show` mirrored only; `line`, `close` and `choice` never exercised.
- Friends-only host-walks: no clean pass (VM guest exits mid-run); friends-only guest-walks is the clean
  real-Steam evidence (`C2-guest` 17/17), and the public-arm C-host is the only clean host-walks run.
- `SOSO_SAVE_DIR`: partial — index and options redirect, slot files do not; a run with only that override
  stalls at TitleScreen.
- Real-Steam runs depend on the lab VM, whose guest exits mid-run intermittently; each attempt is a
  multi-minute window.

## Recent attempt (2026-11-21, visible C2-host) — did not launch

The elevated `gate-c.ps1 -Mover host` attempt for a fresh visible friends-only run stalled before it
wrote `local/vm-running.flag` (its transcript holds only `lease: acquired`). The elevated process could
not be stopped from an unelevated shell and was cleared with an elevated helper. No game was launched,
so no new screenshots; the screenshots under `local/evidence/visible/` are from earlier runs.

Code prepared but not yet exercised by a run:
- screenshots at three phases (`ingame`, `walk-mid`, `walk-end`) for host and guest,
- story-state settle before the final save-transfer comparison (wait for the host's next snapshot),
- VM stop on the save-transfer exit path,
- pushing the host's slot 0 + index to the guest before launch (this one is what made the 15/17 run
  load the same map).

C2-host friends-only therefore remains **measured but not clean** (15/17, walk chain passed); the
friends-only guest-walk 17/17 remains the clean real-Steam evidence.
