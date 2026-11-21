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
combat/chest/travel artifacts predate this DLL and were not re-run on it.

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

## Not verified

- Dialogue `choice` — never produced; the Archivist conversation has no choice prompt. Needs a save
  at a choice-bearing conversation.
- Only one chest, one fight, one door. A second chest or fight needs another crafted save and a new
  scenario; not cheap in this pass.
- Friends-only host-walks — unverified; only guest-walks 17/17 and the public-arm host-walk exist.
- `SOSO_SAVE_DIR`: partial — index and options redirect, slot files do not; a run with only that
  override stalls at TitleScreen.
- The VM path (a save-transfer rerun with the settle fix, and real-Steam host/guest runs) is blocked
  by the lab guest load hang, not by the mod.
