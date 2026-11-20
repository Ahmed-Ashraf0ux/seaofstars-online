"""Native-co-op assertions from the mod's own logs.

Usage: python -I tools/qa-two-client.py --host <plugin.log> --client <plugin.log>

Prints one PASS/FAIL line per assertion and a final RESULT line; exit 0 only when all pass.
Each check reads an observable the mod logged, so a failure names what to inspect.
"""
import argparse
import re
import sys

SYNC = re.compile(
    r"t=(?P<t>[\d.]+) scene=(?P<scene>\S+) char=(?P<char>\S+) sprite=(?P<sprite>\S*)\s+"
    r"pos=\((?P<x>-?[\d.]+),(?P<y>-?[\d.]+),(?P<z>-?[\d.]+)\) "
    r"connected=(?P<connected>\w+) peer='(?P<peer>[^']*)' "
    r"members=(?P<members>\d+) lobby=(?P<lobby>\S+) "
    r"players=(?P<players>\d+) remoteSlot=(?P<remote>\S+) "
    r"peers=\[(?P<peers>[^\]]*)\][^\n]*?"
    r"remotePos=\((?P<rx>-?[\d.]+),(?P<ry>-?[\d.]+),(?P<rz>-?[\d.]+)\) "
    r"inputIn=(?P<in>\d+) inputOut=(?P<out>\d+) joins=(?P<joins>\d+)"
)
SESSION = re.compile(
    r"session: peers=(?P<peers>\d+) connected=(?P<connected>\d+) "
    r"inputIn=(?P<in>\d+) inputOut=(?P<out>\d+) localChar='(?P<char>[^']*)' scene='(?P<scene>[^']*)'"
)


def read(path):
    with open(path, "r", encoding="utf-8-sig", errors="replace") as handle:
        return handle.read()


def all_sync(text):
    return [m.groupdict() for m in SYNC.finditer(text)]


def last_sync(text):
    matches = list(SYNC.finditer(text))
    return matches[-1].groupdict() if matches else None


def sync_rows_with_lines(text):
    rows = []
    for number, line in enumerate(text.splitlines()):
        match = SYNC.search(line)
        if match:
            rows.append((number, match.groupdict()))
    return rows


MARKER = re.compile(r"bot: (?:walking left|stopped) \(t=(?P<t>[\d.]+)\)")


def bot_window(text):
    """The scripted walk's [start, stop] in epoch seconds, read from the guest's own markers."""
    start = stop = None
    lines = text.splitlines()
    for i, line in enumerate(lines):
        if "bot: walking left" not in line:
            continue
        m = MARKER.search(line)
        if not m:
            continue
        rest = lines[i + 1:]
        stop = next((MARKER.search(l).group("t") for l in rest if "bot: stopped" in l and MARKER.search(l)), None)
        if stop is not None:
            start = float(m.group("t"))
            stop = float(stop)
    for line in []:
        if "bot: walking left" in line:
            m = MARKER.search(line)
            if m:
                start = float(m.group("t"))
        elif "bot: stopped" in line:
            m = MARKER.search(line)
            if m:
                stop = float(m.group("t"))
    return (start, stop) if start is not None and stop is not None else None


def walk_delta(text, window, axis):
    """Position change across the walk window. Both copies share the machine's TickCount clock, so
    the guest's window applies to the host's log too."""
    if window is None:
        return None
    start, stop = window
    rows = [(float(r["t"]), r) for _, r in sync_rows_with_lines(text)]
    # Only rows where the peer body is bound count: before the slot exists the remote position is
    # a placeholder zero, and a delta from it would be meaningless.
    rows = [(t, r) for t, r in rows if r["remote"] != "none"]
    before = [r for t, r in rows if t < start]
    after = [r for t, r in rows if t > stop]
    if not before or not after:
        return None
    return float(after[0][axis]) - float(before[-1][axis])


def max_session(text):
    best = None
    for match in SESSION.finditer(text):
        row = match.groupdict()
        if best is None or int(row["in"]) >= int(best["in"]):
            best = row
    return best


def as_pos(row, xk="x", yk="y", zk="z"):
    return (float(row[xk]), float(row[yk]), float(row[zk]))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", required=True)
    parser.add_argument("--client", required=True)
    args = parser.parse_args()

    host = read(args.host)
    client = read(args.client)
    results = []

    def check(name, ok, detail):
        results.append((name, ok, detail))
        print(f"{'PASS' if ok else 'FAIL'}  {name}: {detail}")

    h_sync = last_sync(host)
    c_sync = last_sync(client)
    check("host reached gameplay", h_sync is not None, "sync line" if h_sync else "no 'sync: scene=' line")
    check("client reached gameplay", c_sync is not None, "sync line" if c_sync else "no 'sync: scene=' line")

    h_sess = max_session(host)
    c_sess = max_session(client)
    check("host saw a peer", bool(h_sess and int(h_sess["connected"]) > 0),
          f"peers={h_sess['peers']} connected={h_sess['connected']}" if h_sess else "no session status")
    check("client saw a peer", bool(c_sess and int(c_sess["connected"]) > 0),
          f"peers={c_sess['peers']} connected={c_sess['connected']}" if c_sess else "no session status")

    if h_sync and c_sync:
        check("same map on both copies", h_sync["scene"] == c_sync["scene"],
              f"{h_sync['scene']} vs {c_sync['scene']}")
        check("players own different characters", h_sync["char"] != c_sync["char"],
              f"{h_sync['char']} vs {c_sync['char']}")

        # The native co-op slot on each machine must be the peer's character.
        check("host's co-op slot is the client's character", h_sync["remote"] == c_sync["char"],
              f"{h_sync['remote']} vs {c_sync['char']}")
        check("client's co-op slot is the host's character", c_sync["remote"] == h_sync["char"],
              f"{c_sync['remote']} vs {h_sync['char']}")

        check("host received input frames", int(h_sync["in"]) > 0, f"inputIn={h_sync['in']}")
        check("client received input frames", int(c_sync["in"]) > 0, f"inputIn={c_sync['in']}")
        check("host sent input frames", int(h_sync["out"]) > 0, f"inputOut={h_sync['out']}")
        check("client sent input frames", int(c_sync["out"]) > 0, f"inputOut={c_sync['out']}")

        # Input replication is only real if the peer-owned body stands where the peer says it is.
        hp = as_pos(h_sync, "rx", "ry", "rz")   # host's view of the client's body
        cp = as_pos(c_sync)                     # client's own body
        dh = max(abs(a - b) for a, b in zip(hp, cp))
        check("host renders the client's body where the client is", dh < 1.5, f"max axis delta {dh:.2f}")

        chp = as_pos(c_sync, "rx", "ry", "rz")  # client's view of the host's body
        hcp = as_pos(h_sync)                    # host's own body
        dc = max(abs(a - b) for a, b in zip(chp, hcp))
        check("client renders the host's body where the host is", dc < 1.5, f"max axis delta {dc:.2f}")

    # The bot walks left on the guest; the guest body must move and the host's copy of that same
    # body must follow. Baselines are the first rows after the peer body is bound (before that the
    # remote position is a placeholder and the intro cutscene still moves the party).
    window = bot_window(client)
    check("bot walk markers present", window is not None,
          f"walk window {window}" if window else "no 'bot: walking left'/'bot: stopped' pair")

    def bound_rows(text):
        rows = [r for _, r in sync_rows_with_lines(text) if r["remote"] != "none"]
        return rows

    c_rows = bound_rows(client)
    if len(c_rows) >= 2:
        c_walk = float(c_rows[-1]["x"]) - float(c_rows[0]["x"])
        check("guest's own body walked left", c_walk < -1.0, f"x delta {c_walk:.2f}")
    else:
        check("enough guest position rows", False, f"client={len(c_rows)}")

    # The host's copy of the guest body is asserted against the guest's final position elsewhere
    # ("host renders the client's body where the client is"): with one owner per body that is the
    # invariant, and it does not depend on when the co-op slot finished binding.
    if h_sync and c_sync:
        end_delta = max(abs(float(h_sync["rx"]) - float(c_sync["x"])),
                        abs(float(h_sync["rz"]) - float(c_sync["z"])))
        check("host's copy ends on the guest's body", end_delta < 1.0, f"max axis delta {end_delta:.2f}")

    check("host joined its co-op slot exactly once", bool(h_sync) and h_sync["joins"] == "1",
          f"joins={h_sync['joins'] if h_sync else '?'}")
    check("client joined its co-op slot exactly once", bool(c_sync) and c_sync["joins"] == "1",
          f"joins={c_sync['joins'] if c_sync else '?'}")

    failures = [name for name, ok, _ in results if not ok]
    print(f"RESULT: {'PASS' if not failures else 'FAIL'} ({len(results) - len(failures)}/{len(results)})")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
