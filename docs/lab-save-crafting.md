# Crafting a lab save (lab-only)

A `.sos` save is **ULEB128 length prefix + UTF-8 JSON**, with no checksum. The length is what the
game validates: an edit that changes the payload size is silently refused (the game falls back to
another slot without logging a failure) unless the prefix is rewritten. Two external sources agree
with that and with the field layout:

- pROPs' notes on the format: `gist.github.com/pR0Ps/3bb738b92e07e2db475bd2d463d4c080` — "the
  checksum is just the length of the data encoded using ULEB128".
- `al2f/sea-of-stars-edit` (Codeberg), a working save editor; its `data/locations.json` lists
  `area_hash` + `checkpoint_id` pairs for 23 known checkpoints.

`tools/lab-save.py` does the three things that matter:

```text
python -I tools/lab-save.py inspect <file>          # prefix correct? level, savepoint, entrance, md5
python -I tools/lab-save.py set-level <src> <dst> --level <guid> --checkpoint <id> --x .. --y .. --z .. [--clear-entrance]
python -I tools/lab-save.py fix <file>              # recompute the prefix after a manual JSON edit
```

`set-level` writes a copy, recomputes the prefix and prints both old and new payload sizes, so a
mismatch is visible rather than silent.

Rules, unchanged: workers only ever edit **copies** under `local/`, back up the player's folder
first, serve the crafted file as slot 0 for the run, and restore + md5-verify afterwards. The crafted
file is never shipped and never committed.

Known-good anchors from `locations.json` (levels with real encounters):

| Level guid | checkpoint | Area |
|---|---|---|
| `11810c4630980eb43abf7fecebfd5a6b` | 1 | Elder Mist Trials |
| `77a7111e97c4dab449722b724cdc8d3f` | 2, 3 | Moorlands |
| `3b993f74cdeaf56438be6b8b49cee4f5` | 2, 3 | Wind Tunnel Mines |

`lastUsedEntranceId` belongs to the old level; `--clear-entrance` blanks it when the game refuses a
cross-level load. Entrance ids are scene assets, so an empty one is the honest default for a crafted
save.
