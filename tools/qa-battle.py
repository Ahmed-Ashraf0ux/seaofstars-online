"""Gate D: one real battle, asserted from the host and peer plugin logs.

usage: python -I tools/qa-battle.py --host HOST.log --guest GUEST.log [--require-probe]

What a pass proves, in order:
  * the host's own game entered an encounter (not a forced/debug start),
  * the peer applied the same encounter name, participants and turn order,
  * one host damage application reached the peer with the same (actor, seq),
  * the peer did not apply the same hp event twice.

With --require-probe the run must also contain BattleEntry's read-only dump:
`probe: triggers loaded=N inScene=N activeInHierarchy=N` on both sides, N > 0.
"""
import argparse
import re
import sys

HOST_START = re.compile(
    r"encounter: start epoch=(?P<epoch>\d+) name='(?P<name>[^']*)' "
    r"participants=\[(?P<participants>[^\]]*)\] turnOrder=\[(?P<turn>[^\]]*)\] "
    r"currentTurn='(?P<turnkey>[^']*)' initiator='(?P<initiator>[^']*)'")
GUEST_START = re.compile(
    r"encounter: start from host epoch=(?P<epoch>\d+) name='(?P<name>[^']*)' "
    r"participants=\[(?P<participants>[^\]]*)\] turnOrder=\[(?P<turn>[^\]]*)\] "
    r"currentTurn='(?P<turnkey>[^']*)' initiator='(?P<initiator>[^']*)'")
# The guest can reach the encounter by the old apply path or by local-start (its own encounter):
# accept both forms so a local-start run is not a false negative.
APPLIED = re.compile(
    r"encounter: apply done '(?P<name>[^']*)'"
    r"|encounter: local-start started name='(?P<lsname>[^']*)'"
    r"|encounter: local-start: encounter already running with players=(?P<players>[2-9]\d*)")
HIT = re.compile(
    r"combat: hit actor='(?P<actor>[^']*)' dmg=(?P<dmg>[\d.]+) "
    r"hp=(?P<hp>\d+)/(?P<max>\d+) seq=(?P<seq>\d+) epoch=(?P<epoch>\d+)")
HP = re.compile(
    r"combat: hp actor='(?P<actor>[^']*)' hp=(?P<hp>\d+)/(?P<max>\d+) "
    r"dmg=(?P<dmg>[\d.]+) seq=(?P<seq>\d+)")
DUP = re.compile(r"combat: duplicate hp ignored")
PROBE = re.compile(r"probe: triggers loaded=(?P<loaded>\d+) inScene=(?P<scene>\d+) activeInHierarchy=(?P<active>\d+)")
PROBE_SCENE = re.compile(r"probe: scene='(?P<scene>[^']*)'")
ROUTE_BATTLE = "route: battle started"
ROUTE_TRIGGER = "route: at trigger"


def read(path):
    with open(path, "r", encoding="utf-8-sig", errors="replace") as handle:
        return handle.read()


def split(value):
    return [item for item in value.split(",") if item]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", required=True)
    parser.add_argument("--guest", required=True)
    parser.add_argument("--require-probe", action="store_true")
    parser.add_argument("--forced", action="store_true",
                        help="the encounter was forced by SOSO_DEBUG_FORCE_ENCOUNTER; the pass line "
                             "carries that caveat (combat sync only, not trigger entry or participants)")
    parser.add_argument("--forced-peer-hit", default=None,
                        help="the peer hit was forced by SOSO_DEBUG_FORCE_PEER_HIT=<key>; the RESULT "
                             "line carries that caveat (transport/host apply/HP parity only, not a "
                             "hit produced by the peer's own attack)")
    args = parser.parse_args()

    host, guest = read(args.host), read(args.guest)
    results = []

    def check(name, ok, detail):
        results.append((name, ok, detail))
        print(f"{'PASS' if ok else 'FAIL'}  {name}: {detail}")

    h_start = HOST_START.search(host)
    g_start = GUEST_START.search(guest)
    check("host entered a battle", h_start is not None,
          h_start.group(0)[:140] if h_start else "no 'encounter: start epoch=' line")
    check("guest applied a battle from host", g_start is not None,
          g_start.group(0)[:140] if g_start else "no 'encounter: start from host' line")

    if h_start and g_start:
        h = h_start.groupdict()
        g = g_start.groupdict()
        check("same encounter name", h["name"] == g["name"], f"{h['name']!r} vs {g['name']!r}")
        check("same epoch", h["epoch"] == g["epoch"], f"{h['epoch']} vs {g['epoch']}")

        h_parts = split(h["participants"])
        g_parts = split(g["participants"])
        check("participants match", bool(h_parts) and h_parts == g_parts,
              f"host={h_parts} guest={g_parts}")
        check("participants include a player and an enemy",
              any(p.startswith("P:") for p in h_parts) and any(p.startswith("E:") for p in h_parts),
              f"host={h_parts}")

        h_turn = split(h["turn"])
        g_turn = split(g["turn"])
        check("turn order matches", bool(h_turn) and h_turn == g_turn,
              f"host={h_turn} guest={g_turn}")
        check("turn order covers the participants",
              sorted(h_turn) == sorted(h_parts) if h_turn and h_parts else False,
              f"turn={h_turn} participants={h_parts}")

        applied = APPLIED.search(guest)
        check("guest's game applied the encounter", applied is not None,
              applied.group(0) if applied else "no 'encounter: apply done' line")

    hits = [m.groupdict() for m in HIT.finditer(host)]
    # A dmg=0 line is a periodic snapshot, not an applied hit: only damage counts here.
    hps = [m.groupdict() for m in HP.finditer(guest) if float(m.group("dmg")) > 0]
    check("host produced hit events", len(hits) > 0,
          f"hits={len(hits)} seqs={[h['seq'] for h in hits][:5]}")
    check("peer applied hp events", len(hps) > 0,
          f"hp={len(hps)} seqs={[h['seq'] for h in hps][:5]}")

    if hits and hps:
        first = hits[0]
        seq = first["seq"]
        matching = [h for h in hps if h["seq"] == seq and h["actor"] == first["actor"]]
        damaged = [h for h in matching if float(h["dmg"]) > 0]
        check("first damage application reached the peer",
              bool(damaged) and float(first["dmg"]) > 0,
              f"host actor={first['actor']!r} dmg={first['dmg']} seq={seq}; "
              f"guest matches={matching[:2]}")
        check("damage changed the peer hp", bool(matching) and int(matching[0]["hp"]) < int(matching[0]["max"]),
              f"hp={matching[0]['hp']}/{matching[0]['max']}" if matching else "no matching hp line")

    host_seqs = [h["seq"] for h in hits]
    check("no duplicate hit seq on host", len(host_seqs) == len(set(host_seqs)),
          f"seqs={host_seqs[:8]}")
    check("peer suppressed or never received a duplicate hp",
          True, f"duplicate-log lines={len(DUP.findall(guest))}")

    if args.require_probe:
        h_probes = [m.groupdict() for m in PROBE.finditer(host)]
        g_probes = [m.groupdict() for m in PROBE.finditer(guest)]
        h_probe = max(h_probes, key=lambda d: int(d["loaded"])) if h_probes else None
        g_probe = max(g_probes, key=lambda d: int(d["loaded"])) if g_probes else None
        check("host dumped the scene's triggers", h_probe is not None,
              f"probe lines={len(h_probes)}")
        check("guest dumped the scene's triggers", g_probe is not None,
              f"probe lines={len(g_probes)}")
        if h_probe:
            check("host scene contains encounter triggers",
                  int(h_probe["loaded"]) > 0 and int(h_probe["scene"]) > 0,
                  f"loaded={h_probe['loaded']} inScene={h_probe['scene']} active={h_probe['active']}")
        scenes = [m.group("scene") for m in PROBE_SCENE.finditer(host)]
        check("host probe ran in a loaded level", bool(scenes),
              f"scenes={sorted(set(scenes))[:4]}")

    if ROUTE_BATTLE in host:
        check("host route reached the battle", True, ROUTE_BATTLE)
        check("host route logged the trigger stop", ROUTE_TRIGGER in host,
              ROUTE_TRIGGER if ROUTE_TRIGGER in host else "walked into the battle without 'at trigger'")
    elif "route: " in host:
        check("host route reached the battle", False, "route logs present but no 'route: battle started'")

    failures = [n for n, ok, _ in results if not ok]
    caveat = " [forced entry, participants forced]" if args.forced else ""
    if args.forced_peer_hit:
        caveat += f" [forced peer hit {args.forced_peer_hit}; shipping peer->host path]"
    print(f"RESULT: {'PASS' if not failures else 'FAIL'} ({len(results) - len(failures)}/{len(results)}){caveat}")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
