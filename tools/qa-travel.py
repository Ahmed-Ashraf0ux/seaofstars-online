"""Travel sync checker (S5): asserts the LevelTravel log contract across a host and a peer log.

Assertion count depends on the flag: 29 by default, 33 with --require-apply (four explicit evidence
assertions are added). Quote the count together with the flag. A run with no transition at all
fails either arm: the pair checks have nothing to compare, which is a FAIL here, never a skip.

Two preconditions are part of every arm and fail loudly when absent, because a run without them
proves nothing about map transitions:
  * the host ran the read-only door probe (`doors: dump …`) and it listed a `LevelLoadingZone`
    (`SOSO_DUMP_DOORS=1`), and
  * both copies attached LevelTravel.

usage: python -I tools/qa-travel.py --host HOST.log --guest GUEST.log
                              [--require-apply] [--settle 5] [--tolerance 1.5]
                              [--host-artifact PATH]... [--guest-artifact PATH]...

`--host-artifact` / `--guest-artifact` concatenate extra run artifacts (a pulled VM log, an append
of the same run) into that side's text before parsing; they are not a way to skip a missing line.

Every assertion is recorded, pass or fail; nothing is skipped because a line is absent. What a pass
proves, in order:
  * the host captured a door and the probe found a LevelLoadingZone in the loaded map,
  * there is exactly one `travel: commit` per `commitSeq` and the host landed once per commit,
  * every commit reached the peer (`travel: commit in`), was applied exactly once, and every apply
    reported status=0 with the committed level and entrance,
  * peer spawn is within `--tolerance` of the committed spawn, and the two clients' logged party
    positions and orientations agree,
  * no double load: two landings on the same level are at least `--settle` seconds apart, on both
    sides,
  * every commit was answered (`travel: ready … status=0`), with no ready timeout, no drop, no
    reject other than `busy`, and no kind=inlevel commit (a host never sends one in this build),
  * both final `travel: status` lines are clean (applying=false, dropped=0; the host also
    pending=false, diff=0).

Prefixes come from LevelTravel.cs and docs/slice-s5-leveltravel.md. This is a checker for runs, not
a test of LevelTravel itself; it fails loudly so a missing feature is visible as FAIL, never PASS.
"""
import argparse
import math
import re
import sys

TS = re.compile(r"^(?P<h>\d{2}):(?P<m>\d{2}):(?P<s>\d{2})\.(?P<ms>\d{3})\s")

ATTACHED_HOST = re.compile(r"travel: attached role=host\b")
ATTACHED_PEER = re.compile(r"travel: attached role=peer\b")
DOORS_DUMP = re.compile(r"doors: dump t=[\d.]+ count=(?P<count>\d+)")
DOOR_ZONE = re.compile(r"doors: \[\d+\] type=(?:WorldMap)?LevelLoadingZone\b")
HOST_TRANSITION = re.compile(r"travel: host transition kind=(?P<kind>\w+) level=(?P<level>\S*)")
COMMIT = re.compile(
    r"travel: commit seq=(?P<seq>\d+) kind=(?P<kind>\w+) level=(?P<level>\S*) "
    r"entrance=(?P<entrance>\S*) spawn=\((?P<x>-?[\d.]+),(?P<y>-?[\d.]+),(?P<z>-?[\d.]+)\) "
    r"dir=(?P<dir>-?\d+) peers=(?P<peers>\d+)")
COMMIT_IN = re.compile(
    r"travel: commit in seq=(?P<seq>\d+) kind=(?P<kind>\w+) level=(?P<level>\S*) "
    r"entrance=(?P<entrance>\S*) spawn=\((?P<x>-?[\d.]+),(?P<y>-?[\d.]+),(?P<z>-?[\d.]+)\) "
    r"dir=(?P<dir>-?\d+)")
APPLY = re.compile(
    r"travel: apply seq=(?P<seq>\d+) kind=(?P<kind>\w+) level=(?P<level>\S*) "
    r"scene='(?P<scene>[^']*)' party=\((?P<x>-?[\d.]+),(?P<y>-?[\d.]+),(?P<z>-?[\d.]+)\) "
    r"dt=(?P<dt>[\d.]+) status=(?P<status>\d+)")
LANDED = re.compile(
    r"travel: landed level=(?P<level>\S*) scene='(?P<scene>[^']*)' "
    r"party=\((?P<x>-?[\d.]+),(?P<y>-?[\d.]+),(?P<z>-?[\d.]+)\) dir=(?P<dir>-?\d+)")
LANDED_WRONG = re.compile(r"travel: landed wrong level=(?P<level>\S*) want=(?P<want>\S*)")
DEFERRED_INLEVEL = re.compile(r"travel: deferred kind=inlevel")
READY = re.compile(
    r"travel: ready seq=(?P<seq>\d+) peer=(?P<peer>\d+) status=(?P<status>\d+) "
    r"level=(?P<level>\S*)")
READY_TIMEOUT = re.compile(r"travel: ready timeout seq=(?P<seq>\d+) peer=(?P<peer>\d+)")
REJECT_OUT = re.compile(r"travel: reject out seq=(?P<seq>\d+) reason=(?P<reason>[\w-]+)")
REJECT_IN = re.compile(r"travel: reject seq=(?P<seq>\d+) reason=(?P<reason>[\w-]+)")
DROPPED = re.compile(r"travel: dropped reason=(?P<reason>[\w-]+)")
SUPPRESSED = re.compile(r"travel: suppressed (?P<what>door|switch|load|teleport)\b")
REQUEST = re.compile(r"travel: request seq=(?P<seq>\d+) kind=(?P<kind>\w+)")
STATUS = re.compile(
    r"travel: status role=(?P<role>host|peer) seq=(?P<commit>\d+):(?P<applied>\d+) "
    r"commits=(?P<commits>\d+) applies=(?P<applies>\d+) requests=(?P<requests>\d+) "
    r"ready=(?P<ready>\d+) rejects=(?P<rejects>\d+) suppressed=(?P<suppressed>\d+) "
    r"dropped=(?P<dropped>\d+) applying=(?P<applying>\w+) pending=(?P<pending>\w+) "
    r"diff=(?P<diff>\d+)")


def read(paths):
    """One text blob per side; artifacts are appended, never substituted for the log."""
    text = []
    for path in paths:
        with open(path, "r", encoding="utf-8-sig", errors="replace") as handle:
            text.append(handle.read())
    return "\n".join(text)


def stamp(line):
    """Seconds since midnight, or None when the line has no Diag timestamp."""
    match = TS.match(line)
    if not match:
        return None
    return (int(match.group("h")) * 3600 + int(match.group("m")) * 60 +
            int(match.group("s")) + int(match.group("ms")) / 1000.0)


def entries(text, pattern):
    """Every match of pattern, in file order, with its timestamp."""
    out = []
    for line in text.splitlines():
        match = pattern.search(line)
        if not match:
            continue
        entry = match.groupdict()
        entry["ts"] = stamp(line)
        out.append(entry)
    return out


def point(entry):
    return (float(entry["x"]), float(entry["y"]), float(entry["z"]))


def distance(a, b):
    return math.sqrt(sum((a[i] - b[i]) ** 2 for i in range(3)))


def by_seq(rows):
    """seq -> list of entries (a list, so duplicates stay visible)."""
    out = {}
    for row in rows:
        out.setdefault(row["seq"], []).append(row)
    return out


def landed_by_apply_seq(text):
    """Walk the peer log once and attach each 'travel: landed' to the apply that precedes it.

    The landed line carries no seq; pairing by file order (rather than by list index) keeps the
    pairing honest when a line is missing — the missing apply is reported by its own check instead
    of silently shifting every later comparison.
    """
    landed = {}
    last_seq = None
    for line in text.splitlines():
        apply = APPLY.search(line)
        if apply:
            last_seq = apply.group("seq")
            continue
        admit = LANDED.search(line)
        if admit and last_seq is not None:
            entry = admit.groupdict()
            entry["ts"] = stamp(line)
            landed.setdefault(last_seq, entry)
    return landed


def duplicates(rows):
    return sorted(seq for seq, hits in by_seq(rows).items() if len(hits) > 1)


def repeated_level_gap(landings):
    """Closest gap between two landings on the same level, with the pair, or None."""
    worst = None
    for i, first in enumerate(landings):
        for second in landings[i + 1:]:
            if first["level"] != second["level"]:
                continue
            if first["ts"] is None or second["ts"] is None:
                return ("no timestamp", first["level"])
            gap = second["ts"] - first["ts"]
            if worst is None or gap < worst[0]:
                worst = (gap, first["level"])
    return worst


def gap_verdict(gap, settle):
    """(ok, detail) for the double-load rule."""
    if gap is None:
        return True, "no repeated level"
    if gap[0] == "no timestamp":
        return False, "a landing has no timestamp, so the double-load rule cannot be checked"
    return gap[0] >= settle, f"gap={gap[0]:.2f}s level={gap[1]} (settle {settle}s)"


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", required=True)
    parser.add_argument("--guest", required=True)
    parser.add_argument("--host-artifact", action="append", default=[],
                        help="extra artifact appended to the host text (repeatable)")
    parser.add_argument("--guest-artifact", action="append", default=[],
                        help="extra artifact appended to the guest text (repeatable)")
    parser.add_argument("--require-apply", action="store_true",
                        help="fail unless a commit was applied by the peer (strict arm)")
    parser.add_argument("--settle", type=float, default=5.0,
                        help="seconds two landings on the same level must be apart (default 5)")
    parser.add_argument("--tolerance", type=float, default=1.5,
                        help="metres allowed between spawn/party positions (default 1.5)")
    args = parser.parse_args()

    host = read([args.host] + args.host_artifact)
    guest = read([args.guest] + args.guest_artifact)
    results = []

    def check(name, ok, detail):
        results.append((name, bool(ok), detail))

    # --- attach and the door precondition ------------------------------------------------------
    check("host attached travel sync", bool(ATTACHED_HOST.search(host)),
          "travel: attached role=host" if ATTACHED_HOST.search(host) else "no host attach line")
    check("peer attached travel sync", bool(ATTACHED_PEER.search(guest)),
          "travel: attached role=peer" if ATTACHED_PEER.search(guest) else "no peer attach line")

    dumps = entries(host, DOORS_DUMP)
    zones = entries(host, DOOR_ZONE)
    check("host ran the door probe", bool(dumps),
          f"doors: dump lines={len(dumps)}" if dumps
          else "no 'doors: dump' on the host (run it with SOSO_DUMP_DOORS=1)")
    check("the loaded map has a LevelLoadingZone", bool(zones),
          f"LevelLoadingZone rows={len(zones)}" if zones
          else "the door probe listed no LevelLoadingZone: this run cannot prove a transition")

    # --- host captures --------------------------------------------------------------------------
    transitions = entries(host, HOST_TRANSITION)
    commits_in_order = entries(host, COMMIT)
    commits = by_seq(commits_in_order)
    host_landed = entries(host, LANDED)
    host_ready = entries(host, READY)
    ready_by_seq = by_seq(host_ready)

    check("host captured its own door", bool(transitions),
          f"host transition lines={len(transitions)}" if transitions
          else "no 'travel: host transition' line")

    dup_commits = duplicates(commits_in_order)
    check("one travel: commit per commitSeq", bool(commits_in_order) and not dup_commits,
          f"commits={len(commits_in_order)} duplicate seqs={dup_commits}")

    check("host landed once per commit", bool(commits_in_order) and
          len(host_landed) == len(commits_in_order),
          f"landed={len(host_landed)} commits={len(commits_in_order)}"
          + ("" if commits_in_order else " (no transition in this run)"))

    # --- peer applied ---------------------------------------------------------------------------
    commit_ins = entries(guest, COMMIT_IN)
    commit_in = by_seq(commit_ins)
    applies_in_order = entries(guest, APPLY)
    applies = by_seq(applies_in_order)
    guest_landed = entries(guest, LANDED)

    arriving = sorted(commit_in)
    sent = sorted(commits)
    check("every commit reached the peer", bool(sent) and arriving == sent,
          f"host seqs={sent} peer seqs={arriving}")

    dup_applies = duplicates(applies_in_order)
    check("one travel: apply per commitSeq on the peer", bool(applies_in_order) and not dup_applies,
          f"applies={len(applies_in_order)} duplicate seqs={dup_applies}")
    check("every commit was applied exactly once", bool(sent) and sent == sorted(applies),
          f"host seqs={sent} applied seqs={sorted(applies)}")

    bad_status = [a for a in applies_in_order if a["status"] != "0"]
    check("every peer apply reported status=0", bool(applies_in_order) and not bad_status,
          f"applies={len(applies_in_order)} not-ok={[(a['seq'], a['status']) for a in bad_status]}")

    host_applies = [a for a in applies_in_order if a["seq"] in commits]
    level_mismatch = [f"seq={a['seq']} host={commits[a['seq']][0]['level']} peer={a['level']}"
                      for a in host_applies if a["level"] != commits[a["seq"]][0]["level"]]
    check("peer landed on the committed level", bool(host_applies) and not level_mismatch,
          f"compared={len(host_applies)} mismatches={level_mismatch[:3]}")

    entrance_mismatch = []
    for seq, hits in commit_in.items():
        if seq not in commits:
            continue
        if hits[0]["entrance"] != commits[seq][0]["entrance"]:
            entrance_mismatch.append(
                f"seq={seq} host='{commits[seq][0]['entrance']}' peer='{hits[0]['entrance']}'")
    check("peer used the committed entrance", bool(commit_in) and not entrance_mismatch,
          f"compared={len(commit_in)} mismatches={entrance_mismatch[:3]}")

    spawn_far = []
    for seq, hits in applies.items():
        if seq not in commits:
            continue
        gap = distance(point(hits[0]), point(commits[seq][0]))
        if gap > args.tolerance:
            spawn_far.append(f"seq={seq} d={gap:.2f}")
    check("peer spawn is within tolerance of the committed spawn", bool(applies) and not spawn_far,
          f"compared={len(applies)} tolerance={args.tolerance} far={spawn_far[:3]}")

    pairs = min(len(host_landed), len(commits_in_order))
    compared = 0
    apart = []
    for i in range(pairs):
        seq = commits_in_order[i]["seq"]
        hit = applies.get(seq)
        if not hit:
            continue
        compared += 1
        gap = distance(point(host_landed[i]), point(hit[0]))
        if gap > args.tolerance:
            apart.append(f"seq={seq} d={gap:.2f}")
    check("both clients stand in the same place", compared > 0 and not apart,
          f"compared={compared} apart={apart[:3]}")

    # The peer's landed line carries no seq, but it is written immediately after its apply.
    guest_landed_by_seq = landed_by_apply_seq(guest)

    dir_compared = 0
    dir_diff = []
    for i in range(pairs):
        seq = commits_in_order[i]["seq"]
        peer = guest_landed_by_seq.get(seq)
        if peer is None:
            continue
        dir_compared += 1
        if host_landed[i]["dir"] != peer["dir"]:
            dir_diff.append(f"seq={seq} host={host_landed[i]['dir']} peer={peer['dir']}")
    check("both clients report the same orientation", dir_compared > 0 and not dir_diff,
          f"compared={dir_compared} differing={dir_diff[:3]}")

    check("no wrong-level landing", not LANDED_WRONG.search(host) and not LANDED_WRONG.search(guest),
          "clean" if not LANDED_WRONG.search(host + guest)
          else "a 'travel: landed wrong level=' line is present")

    # A host never commits kind 2 in this build (in-level teleports are deferred, contract §10.5),
    # so a guest that logs one received something the host cannot produce.
    deferred = DEFERRED_INLEVEL.search(guest)
    check("no deferred in-level commit", not deferred,
          "clean" if not deferred else "the peer received a kind=inlevel commit")

    # --- no double load --------------------------------------------------------------------------
    host_ok, host_detail = gap_verdict(repeated_level_gap(host_landed), args.settle)
    check("host loaded each level once", host_ok, host_detail)

    guest_ok, guest_detail = gap_verdict(repeated_level_gap(guest_landed), args.settle)
    check("peer loaded each level once", guest_ok, guest_detail)

    # --- ready / refusals -------------------------------------------------------------------------
    unready = [seq for seq in sent if seq not in ready_by_seq]
    not_ok_ready = [f"seq={seq} status={hit['status']}"
                    for seq, hits in ready_by_seq.items() for hit in hits if hit["status"] != "0"]
    check("every commit was answered by the peer", bool(sent) and not unready and not not_ok_ready,
          f"commits={len(sent)} unanswered={unready[:3]} not-ok={not_ok_ready[:3]}")

    check("no ready timeout", not READY_TIMEOUT.search(host),
          "clean" if not READY_TIMEOUT.search(host) else "travel: ready timeout present")

    rejects = ([(m.group("seq"), m.group("reason")) for m in REJECT_OUT.finditer(host)] +
               [(m.group("seq"), m.group("reason")) for m in REJECT_IN.finditer(guest)])
    unexpected = [f"seq={seq} reason={reason}" for seq, reason in rejects if reason != "busy"]
    check("refusals are only 'busy'", not unexpected,
          f"rejects={len(rejects)} unexpected={unexpected[:3]}")

    drops = [m.group("reason") for m in DROPPED.finditer(host)] + \
            [m.group("reason") for m in DROPPED.finditer(guest)]
    check("no dropped travel message", not drops, f"dropped={drops[:5]}")

    handled = bool(SUPPRESSED.search(guest)) or bool(REQUEST.search(guest))
    check("peer recorded its own door handling", handled or not applies_in_order,
          "suppressed/request evidence" if handled else "no 'travel: suppressed' or 'travel: request'")

    # --- final status -----------------------------------------------------------------------------
    host_status = entries(host, STATUS)
    guest_status = entries(guest, STATUS)
    host_final = host_status[-1] if host_status else None
    guest_final = guest_status[-1] if guest_status else None

    check("host logged travel status", host_final is not None, f"status lines={len(host_status)}")
    check("peer logged travel status", guest_final is not None, f"status lines={len(guest_status)}")

    if host_final is None:
        check("host final status is clean", False, "missing travel: status")
    else:
        clean = (host_final["dropped"] == "0" and host_final["applying"] == "false" and
                 host_final["pending"] == "false" and host_final["diff"] == "0")
        check("host final status is clean", clean,
              f"dropped={host_final['dropped']} applying={host_final['applying']} "
              f"pending={host_final['pending']} diff={host_final['diff']}")

    if guest_final is None:
        check("peer final status is clean", False, "missing travel: status")
    else:
        clean = guest_final["dropped"] == "0" and guest_final["applying"] == "false"
        check("peer final status is clean", clean,
              f"dropped={guest_final['dropped']} applying={guest_final['applying']} "
              f"applied={guest_final['applied']}")

    # --- strict arm -------------------------------------------------------------------------------
    if args.require_apply:
        check("a transition happened", bool(commits_in_order), f"commits={len(commits_in_order)}")
        check("the peer applied it", bool(applies_in_order), f"applies={len(applies_in_order)}")
        check("the host landed", bool(host_landed), f"host landed lines={len(host_landed)}")
        check("the peer landed", bool(guest_landed), f"peer landed lines={len(guest_landed)}")
    else:
        print(f"NOTE  travel evidence: commits={len(commits_in_order)} "
              f"applies={len(applies_in_order)} "
              f"(pass --require-apply to demand the four evidence lines explicitly)")

    failures = [name for name, ok, _ in results if not ok]
    for name, ok, detail in results:
        print(f"{'PASS' if ok else 'FAIL'}  {name}: {detail}")
    print(f"RESULT: {'PASS' if not failures else 'FAIL'} "
          f"({len(results) - len(failures)}/{len(results)})")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
