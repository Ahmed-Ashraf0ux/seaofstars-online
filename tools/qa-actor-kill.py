"""Multi-actor streaming and one death, asserted from the mod's own logs.

Usage:
  python -I tools/qa-actor-kill.py --host <plugin.log> --guest <plugin.log>
                                   [--tolerance 1.5] [--pair-window 5.0]
                                   [--key B49A037DA2999B74]

Prints one PASS/FAIL line per assertion and a final RESULT line; exit 0 only when all pass.
Every check reads a field the mod logs, so a failure names what to look for.

What is asserted
  1. both copies reached the same scene,
  2. both sides streamed more than one actor (the multi-actor path),
  3. one status pair on each side lists the same actors, and those positions agree within
     tolerance (host sample vs peer's observed sample),
  4. the host announced a death (``actorsync: actor gone``),
  5. the peer applied it (``actorsync: remote actor dead``) and ``despawnIn`` moved,
  6. the actor went exactly once (one gone line, one dead line, one epoch),
  7. no resurrection afterwards,
  8. ``handoffs`` did not move across the death and the killed key was never handed off,
  9. the killed key is no longer in the peer's view sample.

The counter fields read from the 5 s status line are ``despawnOut`` (host announced a death),
``despawnIn`` (peer applied one), ``handoffs`` (ownership epochs changed) and ``actors``
(entries in the view).  See docs/actor-kill.md for the scene to stand in and how a kill is
produced today.
"""
import argparse
import re
import sys

LINE_TS = re.compile(r"^(?P<t>\d{2}:\d{2}:\d{2}\.\d{3}) ")

STATUS = re.compile(
    r"actorsync: role=(?P<role>\w+) scene='(?P<scene>[^']*)' sceneHash=(?P<hash>\d+) "
    r"local=(?P<local>\d+) tracked=(?P<tracked>\d+) view=(?P<view>\d+) actors=(?P<actors>\d+) "
    r"peers=(?P<peers>\d+) sent=(?P<sent>\d+) applied=(?P<applied>\d+) dropped=(?P<dropped>\d+) "
    r"missed=(?P<missed>\d+) despawnOut=(?P<dout>\d+) despawnIn=(?P<din>\d+) "
    r"handoffs=(?P<handoffs>\d+)"
)
SAMPLE = re.compile(r"sample=\[(?P<v>[^\]]*)\]")
ENTRY = re.compile(
    r"(?P<key>[0-9A-Fa-f]{16})@(?P<x>-?[\d.]+),(?P<y>-?[\d.]+),(?P<z>-?[\d.]+)"
    r":e(?P<epoch>\d+):o(?P<owner>\d+)(?P<dead>:dead)?"
)

SCENE_IN = re.compile(r"actorsync: scene '[^']*' -> '(?P<scene>[^']*)'")
GONE = re.compile(
    r"actorsync: actor gone key=(?P<key>[0-9A-Fa-f]{16}) label='(?P<label>[^']*)' "
    r"reason=(?P<reason>\d+) epoch=(?P<epoch>\d+)"
)
DEAD = re.compile(
    r"actorsync: remote actor dead key=(?P<key>[0-9A-Fa-f]{16}) epoch=(?P<epoch>\d+) "
    r"owner=(?P<owner>\d+) reason=(?P<reason>\d+) label='(?P<label>[^']*)'"
)
REVIVED = re.compile(r"actorsync: (?:remote actor revived|actor revived) key=(?P<key>[0-9A-Fa-f]{16})")
HANDOFF = re.compile(r"actorsync: handoff key=(?P<key>[0-9A-Fa-f]{16})")


def to_seconds(stamp):
    hours, minutes, rest = stamp.split(":")
    return int(hours) * 3600 + int(minutes) * 60 + float(rest)


def read(path):
    with open(path, "r", encoding="utf-8-sig", errors="replace") as handle:
        return handle.read()


def parse(text):
    """One record per relevant line, timestamps made monotonic across midnight.

    Only the last scene segment is analysed: every scene change clears ActorSync state, so an
    actor that died in an earlier map would otherwise be counted as this run's kill.
    """
    records = []
    day = 0
    previous = None
    for number, line in enumerate(text.splitlines()):
        stamp = LINE_TS.match(line)
        if not stamp:
            continue
        t = to_seconds(stamp.group("t")) + day
        if previous is not None and t + 43200 < previous:
            day += 86400
            t += 86400
        previous = t
        body = line[stamp.end():]

        match = SCENE_IN.search(body)
        if match:
            records.append({"kind": "scene", "line": number, "t": t, "scene": match.group("scene")})
            continue
        match = STATUS.search(body)
        if match:
            row = match.groupdict()
            sample = SAMPLE.search(body)
            live = {}
            for entry in ENTRY.finditer(sample.group("v") if sample else ""):
                if entry.group("dead"):
                    continue
                live[entry.group("key").upper()] = (
                    float(entry.group("x")), float(entry.group("y")), float(entry.group("z")))
            records.append({
                "kind": "status",
                "line": number,
                "t": t,
                "scene": row["scene"],
                "actors": int(row["actors"]),
                "view": int(row["view"]),
                "local": int(row["local"]),
                "tracked": int(row["tracked"]),
                "dout": int(row["dout"]),
                "din": int(row["din"]),
                "handoffs": int(row["handoffs"]),
                "sample": live,
            })
            continue
        match = GONE.search(body)
        if match:
            row = match.groupdict()
            records.append({"kind": "gone", "line": number, "t": t, "key": row["key"].upper(),
                            "epoch": int(row["epoch"]), "reason": int(row["reason"]),
                            "label": row["label"]})
            continue
        match = DEAD.search(body)
        if match:
            row = match.groupdict()
            records.append({"kind": "dead", "line": number, "t": t, "key": row["key"].upper(),
                            "epoch": int(row["epoch"]), "owner": int(row["owner"]),
                            "reason": int(row["reason"]), "label": row["label"]})
            continue
        match = REVIVED.search(body)
        if match:
            records.append({"kind": "revived", "line": number, "t": t,
                            "key": match.group("key").upper()})
            continue
        match = HANDOFF.search(body)
        if match:
            records.append({"kind": "handoff", "line": number, "t": t,
                            "key": match.group("key").upper()})

    start = 0
    for index, record in enumerate(records):
        if record["kind"] == "scene":
            start = index
    return records[start:]


def of_kind(records, kind):
    return [r for r in records if r["kind"] == kind]


def last_before(rows, t):
    found = None
    for row in rows:
        if row["t"] <= t:
            found = row
    return found


def first_after(rows, t, delay):
    for row in rows:
        if row["t"] >= t + delay:
            return row
    return rows[-1] if rows else None


def best_pair(host, guest, window):
    """The status lines from the two machines closest in time that share the most actors."""
    best = None
    for h in host:
        for g in guest:
            gap = abs(h["t"] - g["t"])
            if gap > window:
                continue
            shared = set(h["sample"]) & set(g["sample"])
            score = (len(shared), int(h["actors"] > 1 and g["actors"] > 1), -gap)
            if best is None or score > best[0]:
                best = (score, h, g, shared, gap)
    return best


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", required=True)
    parser.add_argument("--guest", required=True)
    parser.add_argument("--tolerance", type=float, default=1.5,
                        help="max metres per axis between host and peer position samples")
    parser.add_argument("--pair-window", type=float, default=5.0,
                        help="max seconds between the two status lines being compared")
    parser.add_argument("--key", default=None,
                        help="16-hex actor key; default: the first key the host reported gone")
    parser.add_argument("--forced-death", default=None,
                        help="name the lab hook that produced the host-side death (e.g. "
                             "SOSO_DEBUG_ACTOR_KILL:B49A037DA2999B74); prints the caveat line "
                             "immediately above RESULT")
    args = parser.parse_args()

    host = parse(read(args.host))
    guest = parse(read(args.guest))
    results = []

    def check(name, ok, detail):
        results.append((name, ok, detail))
        print(f"{'PASS' if ok else 'FAIL'}  {name}: {detail}")

    h_status = of_kind(host, "status")
    g_status = of_kind(guest, "status")
    h_gone = of_kind(host, "gone")
    g_dead = of_kind(guest, "dead")

    check("host logged actorsync status", bool(h_status),
          f"{len(h_status)} status lines" if h_status else "no 'actorsync: role=' line")
    check("peer logged actorsync status", bool(g_status),
          f"{len(g_status)} status lines" if g_status else "no 'actorsync: role=' line")

    h_scene = h_status[-1]["scene"] if h_status else "?"
    g_scene = g_status[-1]["scene"] if g_status else "?"
    check("both copies are in the same scene", bool(h_status and g_status) and h_scene == g_scene,
          f"{h_scene} vs {g_scene}")

    # 1. The multi-actor path: more than one actor in view on each side.
    h_best = max(h_status, key=lambda r: r["actors"], default={})
    g_best = max(g_status, key=lambda r: r["actors"], default={})
    h_max = h_best.get("actors", 0)
    g_max = g_best.get("actors", 0)
    check("host streamed more than one actor", h_max > 1,
          f"max actors={h_max} (local={h_best.get('local', '?')} "
          f"tracked={h_best.get('tracked', '?')} view={h_best.get('view', '?')})")
    check("peer saw more than one actor", g_max > 1,
          f"max actors={g_max} (local={g_best.get('local', '?')} view={g_best.get('view', '?')})")

    # 2. The same actors in one status pair, and the positions agree.
    pair = best_pair(h_status, g_status, args.pair_window)
    if pair:
        _, h_row, g_row, shared, gap = pair
        detail = (f"host actors={h_row['actors']} peer actors={g_row['actors']} "
                  f"shared={len(shared)} dt={gap:.1f}s")
    else:
        h_row = g_row = shared = None
        detail = f"no status lines within {args.pair_window:g}s"
    check("one status pair shows the same several actors",
          bool(pair) and h_row["actors"] > 1 and g_row["actors"] > 1 and len(shared) >= 2,
          detail)

    if pair and len(shared) >= 2:
        deltas = []
        for key in sorted(shared):
            hp, gp = h_row["sample"][key], g_row["sample"][key]
            deltas.append((max(abs(a - b) for a, b in zip(hp, gp)), key, hp, gp))
        deltas.sort(reverse=True)
        worst = deltas[0]
        check(f"positions agree within {args.tolerance:g} m",
              worst[0] <= args.tolerance,
              "; ".join(f"{k} d={d:.2f} host={h} peer={g}" for d, k, h, g in deltas[:3]))
    else:
        check(f"positions agree within {args.tolerance:g} m", False,
              "not enough actors shared by both samples to compare")

    # 3. The kill: host announcement and peer application.
    key = args.key.upper() if args.key else (h_gone[0]["key"] if h_gone else None)
    killed = [r for r in h_gone if r["key"] == key] if key else []
    applied = [r for r in g_dead if r["key"] == key] if key else []
    check("host announced a kill", bool(killed),
          (f"key={killed[0]['key']} label='{killed[0]['label']}' reason={killed[0]['reason']} "
           f"epoch={killed[0]['epoch']}") if killed
          else ("no 'actorsync: actor gone key=' line on the host"
                + (f" for {key}" if key else "")))
    check("peer applied the kill", bool(applied),
          (f"key={applied[0]['key']} epoch={applied[0]['epoch']} owner={applied[0]['owner']} "
           f"reason={applied[0]['reason']}") if applied
          else ("no 'actorsync: remote actor dead key=' line on the peer"
                + (f" for {key}" if key else "")))

    # 4. The despawn counters moved across the kill (not merely non-zero from an earlier one).
    def counter_window(rows, when):
        before = last_before(rows, when) if rows else None
        after = first_after(rows, when, 1.0) if rows else None
        return before, after

    if killed:
        h_before, h_after = counter_window(h_status, killed[0]["t"])
        dout_ok = bool(h_before and h_after and h_after["dout"] > h_before["dout"])
        dout_detail = (f"despawnOut {h_before['dout']}->{h_after['dout']}"
                       if h_before and h_after else "no host status bracketing the kill")
    else:
        dout_ok = False
        dout_detail = "no kill line, so no counter can be attributed to it"
    check("host despawnOut moved for the kill", dout_ok, dout_detail)

    if applied:
        g_before, g_after = counter_window(g_status, applied[0]["t"])
        din_ok = bool(g_before and g_after and g_after["din"] > g_before["din"])
        din_detail = (f"despawnIn {g_before['din']}->{g_after['din']}"
                      if g_before and g_after else "no peer status bracketing the death")
    else:
        g_before = g_after = None
        din_ok = False
        din_detail = "no 'remote actor dead' line, so despawnIn cannot be attributed"
    check("peer despawnIn moved for the kill", din_ok, din_detail)

    # 5. Exactly one despawn: one gone line, one dead line, one epoch on both sides.
    epochs = {r["epoch"] for r in killed} | {r["epoch"] for r in applied}
    check("the actor went exactly once", bool(killed) and bool(applied)
          and len(killed) == 1 and len(applied) == 1,
          f"host gone lines={len(killed)} peer dead lines={len(applied)}")
    check("both sides tombstone the same epoch", bool(killed and applied) and len(epochs) == 1,
          f"host epoch={killed[0]['epoch'] if killed else '?'} "
          f"peer epoch={applied[0]['epoch'] if applied else '?'}")

    # 6. No resurrection and no ownership churn for that actor.
    revived = [r for r in of_kind(guest, "revived") if r["key"] == key] if key else []
    if applied:
        revived = [r for r in revived if r["t"] >= applied[0]["t"]]
    check("no resurrection after the kill", bool(applied) and not revived,
          f"revive lines after the death={len(revived)}" if applied else "no death line")

    if killed:
        h_b, h_a = counter_window(h_status, killed[0]["t"])
        g_b, g_a = counter_window(g_status, applied[0]["t"] if applied else killed[0]["t"])
        handoffs = [r for r in host + guest if r["kind"] == "handoff" and r["key"] == key
                    and r["t"] >= (h_b or killed[0])["t"]]
        stable = (bool(h_b and h_a and g_b and g_a)
                  and h_a["handoffs"] == h_b["handoffs"]
                  and g_a["handoffs"] == g_b["handoffs"]
                  and not handoffs)
        check("no handoff churn during the kill", stable,
              (f"handoffs host {h_b['handoffs']}->{h_a['handoffs']} "
               f"peer {g_b['handoffs']}->{g_a['handoffs']} key lines={len(handoffs)}")
              if h_b and h_a and g_b and g_a else "no status lines bracketing the kill")
    else:
        check("no handoff churn during the kill", False, "no kill line to bracket")

    # 7. The peer's view no longer lists the actor.
    if not g_status:
        check("killed actor absent from the peer view", False, "no peer status line")
    elif not key:
        check("killed actor absent from the peer view", False, "no key to look for")
    else:
        still_there = key in g_status[-1]["sample"]
        check("killed actor absent from the peer view", not still_there,
              f"key={key} {'still in' if still_there else 'absent from'} final sample")

    failures = [name for name, ok, _ in results if not ok]
    if args.forced_death:
        print(f"NOTE: forced host-side death via {args.forced_death}; the despawn path under test "
              f"is the shipping CheckLocalDeaths -> MsgDespawn -> ApplyRemoteDeath. This run does "
              f"NOT prove that a player can kill an enemy in play (no harness input has won a fight).")
    suffix = f" [forced death {args.forced_death}; shipping despawn path]" if args.forced_death else ""
    print(f"RESULT: {'PASS' if not failures else 'FAIL'} "
          f"({len(results) - len(failures)}/{len(results)}){suffix}")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
