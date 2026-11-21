# Project status — Sea of Stars online co-op

Updated 2026-11-21. Evidence lives under `local/qa/` and `local/evidence/`; this file names the
artifacts, not the claims.

## Green with artifacts

| Slice | Artifact | Result |
|---|---|---|
| Combat sync — real contact fight (Elder Mist, crafted save) | `local/qa/battle-full-20261121-010232.qa.out` | `PASS (19/19)` — same participants and turn order on both machines; one `combat: hit seq=36` mirrored as `combat: hp seq=36` |
| Chest + mirrored loot | `local/qa/story-chest-20261121-093246.qa.out` | `PASS (24/24)` with `--require-loot` — `loot out seq=1 grants=1` → `loot in seq=1 applied=1` |
| Level transition (Moorlands active door) | `local/qa/travel6-20261121-095112.qa.out` | `PASS (33/33)` — commit/apply, same level and entrance, queued commits |
| Story dialogue — `show` | `local/qa/acceptance-20261121-130252/story/gate-story.qa.out` | `PASS (24/24)` — three `show` boxes mirrored (`dialog out op=show` seq 1-3 → `dialog in` seq 1-3) |
| Mock baseline + loss | `local/qa/acceptance-20261121-123523/gate-a*` | `PASS (19/19)` each; re-confirmed after the transport fix at `A-20261121-122916.qa.out` and `loss-20261121-123033.qa.out` |

## Acceptance — two passes, VM off

Pass 1 (`-SkipGateC -SkipStory`): `local/qa/acceptance-20261121-125936/` — Gate A `PASS (19/19)`,
Gate A loss `PASS (19/19)`, Gate D `BLOCKED` (not run). Overall
`PASS - 2/2 gates that ran passed (1 blocked)`.

Pass 2 (`-SkipGateA -SkipGateALoss -SkipGateC -StoryScenario archivist-talk6.json`):
`local/qa/acceptance-20261121-130252/` — Gate D `BLOCKED`, Story `PASS (24/24)`; overall
`PASS - 1/1 gates that ran passed (1 blocked)`.

Gate D is recorded as blocked, not failed: the forced KidsFight trigger is inactive and manual on
the Mooncradle training save (probe in `local/qa/acceptance-20261121-123523/gate-d/host.plugin.log`:
`loaded=10 inScene=10 activeInHierarchy=0`; `encounter='Encounter_KidsFight' … goActive=False
hierActive=False … enabled=False … manual=True`), and the debug flag does not change that; it needs
story state this save has not reached. Battle evidence is the real contact fight,
`local/qa/battle-full-20261121-010232.qa.out` (`PASS 19/19`), which the acceptance row cites.

## Save transfer — memory-only, proven across machines; shared root 18/18

- **Across machines (VM, 11:29)** — `local/qa/gate-save-20261121-112920/`, `FAIL (16/17)`. Every
  save assertion passed: the guest received and applied the blob, and its own save folder was
  **4 files before and 4 after, byte-identical**. The one failure was host story-status lag, exactly
  what fix 1 addresses. In its own words: **the guest applies the host's save in memory and writes
  nothing to disk.** The rerun on the VM with the settle fix did not happen and is not needed to
  make that claim.
- **Shared root (two mock copies, one LocalLow)** — `local/qa/save-transfer-shared-20261121-123156.qa.out`,
  `PASS (18/18)` with zero drops, after the mock-transport fix. The older `101003` PASS carries the
  non-shared label: it was not a `--shared-root` judgement, so it never proved the shared-root claim.

The 12:08 shared-root run dropped a duplicate `seq=2` 124 ms after applying it. It was the lab
transport, not the mod: the host logged one `save: send seq=2` (`sent=2 chunks=2 acks=2`);
`MockTransport` sent every reliable frame three times and stamped the delayed copies with the live
`_seq` (`Net/MockTransport.cs:234-240`, `:246`), so a copy passed the receiver's `_seen` dedup
(`:201`), and `SaveTransfer` refused it while `_applying` (`SaveTransfer.cs:1007`, `:1231`) —
correct duplicate rejection, not data loss. The transport now reuses the original sequence, and
`qa-save.py` splits the drop assertion: a drop of an already-applied sequence is benign and
reported separately; any other drop fails (18 assertions).

## Dialogue coverage — show exercised; line/close/choice not reachable on this path

`local/qa/acceptance-20261121-130252/story/gate-story.qa.out` has three `show` boxes, each with a
new `data` GUID, mirrored on the guest. Not produced: `line`, `close`, `choice` — the host log has
no `dialog out op=line|close|choice`. Cause: this build opens a new `NewDialogBox` through
`ShowDialog` for each line and never calls the patched `NewDialogBox.PlayDialog`,
`CloseDialogBox`/`CloseDialog` or `SelectChoice`, so those hooks have nothing to fire on; the
Archivist conversation also presents no choice prompt. Scenario work that got here:
`archivist-talk4/5/6.json` — `Confirm` is not a Rewired action (`UI_Confirm` 5, `UI_Back` 6,
`UI_SkipDialog` 21 are), and the box opens ~11-12 s after `Interact` (talk5: Interact
`10:49:52.5`, `show` `10:50:03.7`), so the earlier scenarios tapped before the box existed.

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

## Package (rebuilt 2026-11-21)

`out/SeaOfStarsOnline-0.1.0.zip` sha256
`AD3611EA676B0F20ABC299E4978599AA0F91480397F0607F5410E545BEFB3C4C` (34,223,938 bytes); packaged
`plugin/SeaOfStarsOnline.dll` sha256
`24ECF0B59DFA8B03AA358443A46DB47088774BD47475F7C273C40FBC7064A96D`. The gate runs above used the
working-tree DLL `A4083D50F355AAA2DA0835BF751BC3A773AB386D1210542ACE921F28C0AE4357`, built from
the same plugin source; `package.ps1` rebuilt it, so the PE hash differs while the code does not.

## Code fixes committed 2026-11-21

- `6533c71` — `Join-Path` with one argument prompted for `ChildPath:` in the elevated console and
  hung gate-c before its run log or `vm-running.flag`. The real cause of the "stalled at lease:
  acquired" attempts; fixed.
- `6631238` — declares `[switch]$StopVmAfterGateC`; clears the guest `plugin.log` at deploy and
  latches the `sent`/`applied` detectors; prints guest scene, `IsTitleScene` and log growth each
  tick; stops the guest and releases the lease/lock on the save branch's early exit.
- `5165d85` — `MockTransport` delayed reliable copies keep the original transport sequence;
  `qa-save.py` splits the drop assertion.
- `627d124` — `gate-c.ps1 -DryRunStopVm` for the VM-stop branch; dialogue scenarios 4-6.

## Not verified

- Dialogue `line`, `close`, `choice` — never produced; see the cause above. `show` is proven.
- Only one chest, one fight, one door. A second chest or fight needs another crafted save and a new
  scenario; not cheap in this pass.
- Friends-only host-walks — unverified; only guest-walks 17/17 and the public-arm host-walk exist.
- `SOSO_SAVE_DIR`: partial — index and options redirect, slot files do not; a run with only that
  override stalls at TitleScreen.
- The VM path (a save-transfer rerun with the settle fix, and real-Steam host/guest runs) is blocked
  by the lab guest load hang, not by the mod.
