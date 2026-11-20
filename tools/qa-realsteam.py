"""Gate C: real-Steam movement, one direction per run.

usage: python -I tools/qa-realsteam.py --host HOST.log --guest GUEST.log --mover guest|host

Prints one PASS/FAIL line per assertion and a RESULT line. The 'mover' names which side ran the
scripted walk, so each direction has its own quotable result.
"""
import argparse
import re
import sys

STATUS = re.compile(
    r"t=(?P<t>[\d.]+) scene=(?P<scene>\S+) char=(?P<char>\S+) sprite=\S+ "
    r"pos=\((?P<x>-?[\d.]+),(?P<y>-?[\d.]+),(?P<z>-?[\d.]+)\) "
    r"connected=(?P<connected>\w+) peer='(?P<peer>[^']*)' "
    r"members=(?P<members>\d+) lobby=(?P<lobby>\S+) "
    r"remoteSlot=(?P<remote>\S+) "
    r"remotePos=\((?P<rx>-?[\d.]+),(?P<ry>-?[\d.]+),(?P<rz>-?[\d.]+)\) "
    r"inputIn=(?P<in>\d+) inputOut=(?P<out>\d+) joins=(?P<joins>\d+)"
)
PROTO = re.compile(r"plugin: protocol=(?P<proto>\d+) build=(?P<build>\S+)")


def rows(path):
    out = []
    with open(path, "r", encoding="utf-8-sig", errors="replace") as handle:
        for line in handle:
            match = STATUS.search(line)
            if match:
                out.append(match.groupdict())
    return out


def read(path):
    with open(path, "r", encoding="utf-8-sig", errors="replace") as handle:
        return handle.read()


def span(values):
    return max(values) - min(values)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", required=True)
    parser.add_argument("--guest", required=True)
    parser.add_argument("--mover", choices=["guest", "host"], required=True)
    parser.add_argument("--expect-lobby", choices=["friends-only", "public"], default=None)
    args = parser.parse_args()

    host = rows(args.host)
    guest = rows(args.guest)
    htext, gtext = read(args.host), read(args.guest)
    results = []

    def check(name, ok, detail):
        results.append((name, ok, detail))
        print(f"{'PASS' if ok else 'FAIL'}  {name}: {detail}")

    if not host or not guest:
        print(f"RESULT: FAIL (0/1) no status rows host={len(host)} guest={len(guest)}")
        return 1

    h, g = host[-1], guest[-1]

    hp = PROTO.search(htext)
    gp = PROTO.search(gtext)
    check("host protocol logged", hp is not None, hp.group(0) if hp else "no 'plugin: protocol=' line")
    check("guest protocol logged", gp is not None, gp.group(0) if gp else "no 'plugin: protocol=' line")
    check("host and guest protocol agree", bool(hp and gp and hp.group("proto") == gp.group("proto")),
          f"{hp.group('proto') if hp else '?'} vs {gp.group('proto') if gp else '?'}")

    check("host connected", h["connected"] == "True", f"connected={h['connected']} peer='{h['peer']}'")
    check("guest connected", g["connected"] == "True", f"connected={g['connected']} peer='{g['peer']}'")
    check("host sees two members", int(h["members"]) >= 2, f"members={h['members']}")
    check("guest sees two members", int(g["members"]) >= 2, f"members={g['members']}")
    check("host bound a remote character", h["remote"] != "none", f"remoteSlot={h['remote']}")
    check("guest bound a remote character", g["remote"] != "none", f"remoteSlot={g['remote']}")
    check("same map", h["scene"] == g["scene"], f"{h['scene']} vs {g['scene']}")

    if args.expect_lobby:
        h_lobby = re.search(r"steam: creating lobby type=(\w+(?:-\w+)?)", htext)
        g_lobby = re.search(r"steam: creating lobby type=(\w+(?:-\w+)?)", gtext)
        check(f"host created a {args.expect_lobby} lobby", bool(h_lobby and h_lobby.group(1) == args.expect_lobby),
              h_lobby.group(0) if h_lobby else "no 'creating lobby type=' line")
        check("guest did not create a lobby", g_lobby is None,
              g_lobby.group(0) if g_lobby else "guest joined only")
    h_persona = re.search(r"steam: persona state=(\d+)", htext)
    g_persona = re.search(r"steam: persona state=(\d+)", gtext)
    check("host persona state logged", h_persona is not None,
          f"state={h_persona.group(1) if h_persona else '?'}")
    check("guest persona state logged", g_persona is not None,
          f"state={g_persona.group(1) if g_persona else '?'}")

    if args.mover == "guest":
        own = span([float(r["x"]) for r in guest])
        seen = span([float(r["rx"]) for r in host])
        check("guest walked (its own x moved)", own > 1.0, f"guest pos x span {own:.2f}")
        check("host's copy of the guest moved", seen > 1.0, f"host remotePos x span {seen:.2f}")
        check("host copy ends on the guest", abs(float(h["rx"]) - float(g["x"])) < 1.5,
              f"axis delta {abs(float(h['rx']) - float(g['x'])):.2f}")
    else:
        own = span([float(r["x"]) for r in host])
        seen = span([float(r["rx"]) for r in guest])
        check("host walked (its own x moved)", own > 1.0, f"host pos x span {own:.2f}")
        check("guest's copy of the host moved", seen > 1.0, f"guest remotePos x span {seen:.2f}")
        check("guest copy ends on the host", abs(float(g["rx"]) - float(h["x"])) < 1.5,
              f"axis delta {abs(float(g['rx']) - float(h['x'])):.2f}")

    failures = [name for name, ok, _ in results if not ok]
    print(f"RESULT: {'PASS' if not failures else 'FAIL'} ({len(results) - len(failures)}/{len(results)})")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
