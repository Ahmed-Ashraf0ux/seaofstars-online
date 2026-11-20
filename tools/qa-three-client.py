"""Three-client co-op assertions from the mod's own plugin logs.

Usage
  python tools/qa-three-client.py --scenario tools/bot-scenarios/trio-walk.json \
      --log host=<host plugin.log> --log guest1=<guest1 plugin.log> --log guest2=<guest2 plugin.log>

  python tools/qa-three-client.py <host plugin.log> <guest1 plugin.log> <guest2 plugin.log>

Log order is player-index order: the first log is index 0 (host), then 1, 2. If names are not
given with --log, each path is used as its own label. The runner prints one PASS/FAIL line per
assertion and `RESULT: PASS (n/m)`; the exit code is non-zero when any check fails. A check the
current build cannot observe yet is printed as SKIP and left out of the n/m total.

Scenario schema (tools/bot-scenarios/*.json)
  {
    "name": "trio-walk",
    "clients": 3,                    # must equal the number of logs
    "transport": "mock" | "steam",   # documentation only; the logs are transport-agnostic
    "strictCharacters": true,        # assert log i owns players[i].character
    "players": [
      { "index": 0, "character": "ZALE",
        "steps": [
          { "action": "walk", "direction": "left", "seconds": 4,
            "expect": { "ownMoved": true, "peersSee": true } },
          { "action": "interact", "target": "interactable",
            "expect": { "actionLogged": true } },
          { "action": "highfive", "target": 0,
            "expect": { "actionLogged": true } },
          { "action": "wait", "seconds": 8,
            "expect": { "connected": true, "sameScene": true } }
        ] }
    ]
  }
  actions: `walk` (direction left/right/up/down, seconds), `interact`, `highfive`, `wait`.
  expect keys: ownMoved, peersSee, actionLogged, connected, sameScene. Unknown keys/actions fail
  the schema check so a typo cannot silently pass.

What is observable in the current build
  * `walk` is driven by SOSO_SCRIPT_MOVE=1 at the Rewired layer and leaves `bot: walking left` /
    `bot: stopped` markers in every scripted client's log. The launcher sets it on all clients.
  * `interact`/`highfive` have no game-side driver yet; when a build starts logging
    `bot: action <name>` the runner enforces them, until then it reports them as SKIP.
  * Everything else (peer lists, co-op slot bindings, positions, input counters) is read from the
    periodic `sync:` status line. Optional `slots=[idx:char|...]` and `peerPos=[idx:(x,y,z)|...]`
    fields are used when present; without them the single `remoteSlot`/`remotePos` pair is checked
    against the peer it can be matched to.
"""
import argparse
import json
import re
import sys

# Current build (GameSync.Tick) status line. Optional slot/pose lists are parsed separately below
# so added fields do not invalidate the prefix.
SYNC = re.compile(
    r"sync: t=(?P<t>[\d.]+)\s+scene=(?P<scene>\S+)\s+char=(?P<char>\S+)\s+sprite=(?P<sprite>\S*)\s+"
    r"pos=\((?P<x>-?[\d.]+),(?P<y>-?[\d.]+),(?P<z>-?[\d.]+)\)\s+"
    r"connected=(?P<connected>\w+)\s+peer='(?P<peer>[^']*)'\s+"
    r"members=(?P<members>\d+)\s+lobby=(?P<lobby>\S+)\s+"
    r"players=(?P<players>\d+)\s+remoteSlot=(?P<remote>\S+)\s+"
    r"peers=\[(?P<peers>[^\]]*)\][^\n]*?"
    r"remotePos=\((?P<rx>-?[\d.]+),(?P<ry>-?[\d.]+),(?P<rz>-?[\d.]+)\)\s+"
    r"inputIn=(?P<in>\d+)\s+inputOut=(?P<out>\d+)\s+joins=(?P<joins>\d+)"
)
SLOTS = re.compile(r"\b(?:slots|remoteSlots|bindings)=\[(?P<v>[^\]]*)\]")
PEER_POS = re.compile(r"\b(?:peerPos|peerPositions|remotePoses)=\[(?P<v>[^\]]*)\]")
STATE = re.compile(r"\bstate=(?P<v>\S+)")
WALK_START = re.compile(r"bot: walking left \(t=(?P<t>[\d.]+)\)")
WALK_STOP = re.compile(r"bot: stopped \(t=(?P<t>[\d.]+)\)")
ACTION = re.compile(r"bot: action (?P<action>[A-Za-z_]+)")

ACTIONS = {"walk", "interact", "highfive", "wait"}
DIRECTIONS = {  # direction -> (position axis, sign)
    "left": ("x", -1),
    "right": ("x", 1),
    "up": ("z", 1),
    "down": ("z", -1),
}
EXPECT_KEYS = {"ownMoved", "peersSee", "actionLogged", "connected", "sameScene"}


def read(path):
    with open(path, "r", encoding="utf-8-sig", errors="replace") as handle:
        return handle.read()


def parse_peers(raw):
    peers = []
    for part in raw.split("|"):
        part = part.strip()
        if not part:
            continue
        bits = part.split(":")
        if len(bits) >= 3:
            peers.append({"idx": int(bits[0]) if bits[0].isdigit() else None,
                          "char": bits[1], "up": bits[2].lower() == "up"})
        elif len(bits) == 2:
            peers.append({"idx": None, "char": bits[0], "up": bits[1].lower() == "up"})
        else:
            peers.append({"idx": None, "char": part, "up": True})
    return peers


def parse_slots(raw):
    """`1:VALERE|2:GARL` -> [(1, 'VALERE'), (2, 'GARL')]; index may be absent."""
    items = []
    for part in raw.split("|"):
        part = part.strip()
        if not part:
            continue
        bits = part.split(":")
        if len(bits) >= 2 and bits[0].isdigit():
            items.append((int(bits[0]), bits[1]))
        elif part:
            items.append((None, part))
    return items


def parse_peer_pos(raw):
    """`1:(1.0,2.0,3.0)|2:(4.0,5.0,6.0)` -> {1: (1.0,2.0,3.0), ...}"""
    found = {}
    for entry in raw.split("|"):
        match = re.match(r"\s*(\d+):\(([^)]*)\)", entry)
        if not match:
            continue
        try:
            xyz = tuple(float(v) for v in match.group(2).split(","))
        except ValueError:
            continue
        if len(xyz) == 3:
            found[int(match.group(1))] = xyz
    return found


def parse_sync_line(line):
    match = SYNC.search(line)
    if not match:
        return None
    row = match.groupdict()
    row["t"] = float(row["t"])
    row["peers"] = parse_peers(row["peers"])
    slots = SLOTS.search(line)
    row["slots"] = parse_slots(slots.group("v")) if slots else None
    poses = PEER_POS.search(line)
    row["peer_pos"] = parse_peer_pos(poses.group("v")) if poses else None
    state = STATE.search(line)
    row["state"] = state.group("v") if state else ""
    return row


def sync_rows(text):
    rows = []
    for line in text.splitlines():
        row = parse_sync_line(line)
        if row is not None:
            rows.append(row)
    return rows


def last_sync(text):
    rows = sync_rows(text)
    return rows[-1] if rows else None


def bot_window(text):
    """First start to last stop of the scripted walk, in epoch seconds (retries included)."""
    starts = [float(m.group("t")) for m in WALK_START.finditer(text)]
    stops = [float(m.group("t")) for m in WALK_STOP.finditer(text)]
    if not starts or not stops:
        return None
    stop = max(stops)
    starts = [s for s in starts if s <= stop]
    return (min(starts), stop) if starts else None


def pos_delta(rows, window, axis, bound_only=False):
    if window is None:
        return None
    start, stop = window
    usable = [r for r in rows if not bound_only or r["remote"] != "none"]
    before = [r for r in usable if r["t"] < start] or [r for r in usable if r["t"] <= start]
    after = [r for r in usable if r["t"] > stop] or [r for r in usable if r["t"] >= stop]
    if not before or not after:
        return None
    return float(after[0][axis]) - float(before[-1][axis])


def peer_at(row, idx, char):
    """The peer entry for player `idx`; falls back to character match if no indices are logged."""
    for peer in row["peers"]:
        if peer["idx"] == idx:
            return peer
    for peer in row["peers"]:
        if peer["idx"] is None and peer["char"] == char:
            return peer
    return None


def max_axis_delta(a, b):
    return max(abs(x - y) for x, y in zip(a, b))


def as_pos(row, xk="x", yk="y", zk="z"):
    return (float(row[xk]), float(row[yk]), float(row[zk]))


def tracked_peer_index(row, own_chars, i):
    """Which player the singular `remoteSlot`/`remotePos` pair belongs to, or None."""
    remote = row["remote"]
    if remote in ("none", ""):
        return None
    if row["slots"]:
        for idx, char in row["slots"]:
            if char == remote and idx is not None and idx != i:
                return idx
    matches = [j for j in range(len(own_chars)) if j != i and own_chars[j] == remote]
    return matches[0] if len(matches) == 1 else None


def validate_scenario(scenario):
    """Returns a list of schema errors; empty means usable."""
    errors = []
    if not isinstance(scenario, dict):
        return ["scenario is not a JSON object"]
    if not isinstance(scenario.get("players"), list) or not scenario["players"]:
        errors.append("missing 'players' list")
        return errors
    for pos, player in enumerate(scenario["players"]):
        where = f"players[{pos}]"
        if not isinstance(player, dict):
            errors.append(f"{where} is not an object")
            continue
        if player.get("index") != pos:
            errors.append(f"{where}.index should be {pos}")
        for step_pos, step in enumerate(player.get("steps") or []):
            step_where = f"{where}.steps[{step_pos}]"
            if not isinstance(step, dict):
                errors.append(f"{step_where} is not an object")
                continue
            action = step.get("action")
            if action not in ACTIONS:
                errors.append(f"{step_where}.action '{action}' is not one of {sorted(ACTIONS)}")
            if action == "walk" and step.get("direction") not in DIRECTIONS:
                errors.append(f"{step_where}.direction must be one of {sorted(DIRECTIONS)}")
            for key in (step.get("expect") or {}):
                if key not in EXPECT_KEYS:
                    errors.append(f"{step_where}.expect.{key} is not one of {sorted(EXPECT_KEYS)}")
    return errors


def main():
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("paths", nargs="*", help="plugin.log per client, in player-index order")
    parser.add_argument("--log", action="append", default=[], metavar="NAME=PATH",
                        help="named plugin log (repeat for each client)")
    parser.add_argument("--scenario", help="scenario JSON (tools/bot-scenarios/*.json)")
    parser.add_argument("--tolerance", type=float, default=1.5,
                        help="max axis delta for 'copy matches owner' checks (default 1.5)")
    parser.add_argument("--min-walk", type=float, default=1.0,
                        help="min distance a scripted walk must cover (default 1.0)")
    args = parser.parse_args()

    logs = []
    for entry in args.log:
        if "=" not in entry:
            parser.error(f"--log needs NAME=PATH, got {entry!r}")
        name, path = entry.split("=", 1)
        logs.append((name, path))
    for path in args.paths:
        logs.append((path, path))
    if not logs:
        parser.error("give at least one plugin.log (positional or --log NAME=PATH)")

    texts = []
    for _, path in logs:
        try:
            texts.append(read(path))
        except OSError as ex:
            texts.append("")
            print(f"FAIL  readable log {path}: {ex}")

    n = len(texts)
    syncs = [last_sync(text) for text in texts]
    own = [row["char"] if row else "" for row in syncs]
    scenes = [row["scene"] if row else "" for row in syncs]
    labels = [name for name, _ in logs]

    results = []
    skips = []

    def check(name, ok, detail):
        results.append((name, ok, detail))
        print(f"{'PASS' if ok else 'FAIL'}  {name}: {detail}")

    def skip(name, detail):
        skips.append((name, detail))
        print(f"SKIP  {name}: {detail}")

    scenario = None
    if args.scenario:
        try:
            with open(args.scenario, "r", encoding="utf-8-sig") as handle:
                scenario = json.load(handle)
        except (OSError, ValueError) as ex:
            check("scenario readable", False, f"{args.scenario}: {ex}")
        else:
            errors = validate_scenario(scenario)
            check("scenario schema", not errors, args.scenario if not errors else "; ".join(errors))
            if errors:
                scenario = None
            elif int(scenario.get("clients", n)) != n:
                check("scenario client count", False,
                      f"scenario has {scenario.get('clients')}, got {n} logs")
                scenario = None
            else:
                check("scenario client count", True, f"{n} clients")

    # --- one client at a time -------------------------------------------------------------
    for i in range(n):
        row = syncs[i]
        label = labels[i]
        check(f"{label} reached gameplay", row is not None and row["state"] not in ("none", "?"),
              f"state={row['state']}" if row else "no 'sync:' status line")
        if row is None:
            continue
        check(f"{label} is connected", row["connected"] == "True",
              f"connected={row['connected']} peer='{row['peer']}'")
        check(f"{label} sees {n - 1} peers", len(row["peers"]) == n - 1,
              f"peers=[{','.join(p['char'] for p in row['peers'])}]")
        check(f"{label} has no down peer", all(p["up"] for p in row["peers"]) if row["peers"] else False,
              "all up" if all((p["up"] for p in row["peers"])) else
              "down: " + ",".join(p["char"] for p in row["peers"] if not p["up"]))
        check(f"{label} transport membership", int(row["members"]) == n,
              f"members={row['members']} (want {n}), lobby={row['lobby']}")
        check(f"{label} exchanged input frames",
              int(row["in"]) > 0 and int(row["out"]) > 0,
              f"inputIn={row['in']} inputOut={row['out']}")

        slots = row["slots"]
        remote = row["remote"]
        others = {j: own[j] for j in range(n) if j != i}
        if slots:
            bound = {idx: char for idx, char in slots}
            missing = [j for j in others if bound.get(j) != others[j]]
            check(f"{label} binds every remote character", not missing,
                  "slots=" + "|".join(f"{idx}:{char}" for idx, char in slots)
                  if not missing else "unbound/mismatched: " + ",".join(str(j) for j in missing))
        else:
            # Older/generalised builds log one primary slot only. Accept it when it names a remote
            # character and the join counter proves all remote slots were populated.
            ok = remote != "none" and remote in others.values() and int(row["joins"]) >= n - 1
            check(f"{label} binds every remote character", ok,
                  f"remoteSlot={remote} joins={row['joins']} (single-slot log; want {n - 1} joins)")

        # Pair-wise visibility: for every other player, a peer entry with that index, character and
        # up state. This is what "every pair saw each other" means in the wire+session model.
        for j in range(n):
            if j == i:
                continue
            peer = peer_at(row, j, own[j])
            ok = (peer is not None and peer["char"] == own[j] and peer["up"])
            check(f"{label} sees {labels[j]} as {own[j]}",
                  ok,
                  f"idx={peer['idx']} char={peer['char']} state={'up' if peer['up'] else 'down'}"
                  if peer else "no such peer entry")

        # The copy of the peer body must sit where that peer's own body is.
        if row["peer_pos"]:
            others_pos = {j: as_pos(syncs[j]) for j in range(n) if j != i and syncs[j]}
            for j, xyz in row["peer_pos"].items():
                if j == i or j not in others_pos:
                    continue
                delta = max_axis_delta(xyz, others_pos[j])
                check(f"{label} renders {labels[j]}'s body", delta < args.tolerance,
                      f"max axis delta {delta:.2f}")
        else:
            targets = [(j, as_pos(syncs[j])) for j in range(n) if j != i and syncs[j]]
            rp = as_pos(row, "rx", "ry", "rz")
            if targets:
                best = min(targets, key=lambda item: max_axis_delta(rp, item[1]))
                delta = max_axis_delta(rp, best[1])
                check(f"{label} renders a peer body", delta < args.tolerance,
                      f"remotePos matches {labels[best[0]]} within {delta:.2f} (single-slot log)")
            else:
                check(f"{label} renders a peer body", False, "no bound remote body to compare")

    # --- across clients ----------------------------------------------------------------
    if n >= 2 and all(syncs):
        check("all clients share one lobby",
              len({row["lobby"] for row in syncs}) == 1 and syncs[0]["lobby"] != "-",
              ", ".join(row["lobby"] for row in syncs))
        check("all clients are in the same scene",
              len(set(scenes)) == 1 and scenes[0] != "",
              ", ".join(scenes))
        check("players own distinct characters",
              len(set(own)) == n and all(own),
              ", ".join(f"{labels[i]}={own[i]}" for i in range(n)))
        if scenario and scenario.get("strictCharacters"):
            expected = [str(p.get("character", "")) for p in scenario["players"]]
            check("characters match the scenario's ownership map",
                  own == expected,
                  "actual " + ",".join(own) + " vs scenario " + ",".join(expected))

    # --- scripted walk -----------------------------------------------------------------
    for i in range(n):
        row = syncs[i]
        if row is None:
            continue
        steps = (scenario["players"][i].get("steps") or []) if scenario else []
        walks = [s for s in steps if s.get("action") == "walk"]
        if not walks:
            continue
        window = bot_window(texts[i])
        check(f"{labels[i]} logged a scripted walk", window is not None,
              f"walk window {window}" if window else "no 'bot: walking left'/'bot: stopped' pair")
        if window is None:
            continue
        rows = sync_rows(texts[i])
        axis, sign = DIRECTIONS[walks[0]["direction"]]
        delta = pos_delta(rows, window, axis)
        if delta is None:
            check(f"{labels[i]} body moved during the walk", False, "no position rows around the window")
        else:
            moved = delta * sign >= args.min_walk
            check(f"{labels[i]} body moved during the walk", moved,
                  f"{axis} delta {delta:+.2f} (want {'+' if sign > 0 else '-'}{args.min_walk:.1f})")

        # The copy of the tracked peer must move with that peer's own body across the same window.
        j = tracked_peer_index(row, own, i)
        if j is None:
            skip(f"{labels[i]}'s copy moved with its peer",
                 "log exposes one remote body but does not say which player it belongs to")
        elif syncs[j] is None:
            check(f"{labels[i]}'s copy moved with {labels[j]}", False, "peer has no sync row")
        else:
            remote_delta = pos_delta(sync_rows(texts[i]), window, "r" + axis, bound_only=True)
            if remote_delta is None:
                check(f"{labels[i]}'s copy moved with {labels[j]}", False,
                      "no bound remotePos rows around the walk")
            else:
                agreement = abs(remote_delta - delta)
                check(f"{labels[i]}'s copy moved with {labels[j]}",
                      agreement < args.tolerance and remote_delta * sign >= args.min_walk,
                      f"remote {axis} delta {remote_delta:+.2f} vs own {delta:+.2f}")

    # --- scenario steps the build may not drive yet --------------------------------------
    if scenario:
        any_action = any(ACTION.search(text) for text in texts)
        for i, player in enumerate(scenario["players"]):
            label = labels[i]
            for step_pos, step in enumerate(player.get("steps") or []):
                action = step.get("action")
                expect = step.get("expect") or {}
                where = f"{label} step {step_pos + 1} ({action})"
                if action == "walk":
                    if expect.get("peersSee") and syncs[i]:
                        missing = [labels[j] for j in range(n) if j != i and
                                   (peer_at(syncs[i], j, own[j]) is None or
                                    not peer_at(syncs[i], j, own[j])["up"])]
                        check(f"{where}: peers see this player", not missing,
                              "all peers up" if not missing else "missing " + ",".join(missing))
                    continue
                if action == "wait":
                    if expect.get("connected") and syncs[i]:
                        check(f"{where}: still connected", syncs[i]["connected"] == "True" and
                              all(p["up"] for p in syncs[i]["peers"]),
                              f"connected={syncs[i]['connected']} peers up={all(p['up'] for p in syncs[i]['peers'])}")
                    if expect.get("sameScene"):
                        check(f"{where}: same scene", len(set(scenes)) == 1 and scenes[0] != "",
                              ", ".join(scenes))
                    continue
                # interact / highfive
                wanted = expect.get("actionLogged", True)
                if not any_action:
                    skip(f"{where}: action observed", "build logs no 'bot: action' markers yet")
                    continue
                count = sum(1 for m in ACTION.finditer(texts[i]) if m.group("action") == action)
                check(f"{where}: action observed", (count > 0) == bool(wanted),
                      f"markers={count}")

    failures = [name for name, ok, _ in results if not ok]
    print()
    if skips:
        print(f"SKIPPED: {len(skips)} check(s) the current build cannot observe")
    print(f"RESULT: {'PASS' if not failures else 'FAIL'} ({len(results) - len(failures)}/{len(results)})")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
