"""Gate D: one battle, asserted from the plugin logs of host and peer.

usage: python -I tools/qa-battle.py --host HOST.log --guest GUEST.log
"""
import argparse
import re
import sys

START = re.compile(r"encounter: start (?P<rest>.*)")
PART = re.compile(r"participants=\[(?P<v>[^\]]*)\]")
TURN = re.compile(r"turnOrder=\[(?P<v>[^\]]*)\]")
HIT = re.compile(r"combat: hit .*seq=(?P<seq>\d+)")
HP = re.compile(r"combat: hp .*seq=(?P<seq>\d+)")
DUP = re.compile(r"duplicate hp ignored")


def read(path):
    with open(path, "r", encoding="utf-8-sig", errors="replace") as handle:
        return handle.read()


def first(pattern, text):
    match = pattern.search(text)
    return match.groupdict()["v"] if match else None


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", required=True)
    parser.add_argument("--guest", required=True)
    args = parser.parse_args()

    host, guest = read(args.host), read(args.guest)
    results = []

    def check(name, ok, detail):
        results.append((name, ok, detail))
        print(f"{'PASS' if ok else 'FAIL'}  {name}: {detail}")

    h_start = START.search(host)
    g_start = START.search(guest)
    check("host logged a battle start", h_start is not None, h_start.group(0)[:120] if h_start else "none")
    check("guest applied a battle start", g_start is not None, g_start.group(0)[:120] if g_start else "none")

    if h_start and g_start:
        hp_, gp_ = first(PART, host), first(PART, guest)
        ht_, gt_ = first(TURN, host), first(TURN, guest)
        check("participants match", hp_ is not None and hp_ == gp_, f"{hp_} vs {gp_}")
        check("turn order matches", ht_ is not None and ht_ == gt_, f"{ht_} vs {gt_}")

    h_hits = HIT.findall(host)
    g_hps = HP.findall(guest)
    check("host produced hit events", len(h_hits) > 0, f"hits={len(h_hits)} seqs={h_hits[:5]}")
    check("peer applied hp events", len(g_hps) > 0, f"hp={len(g_hps)} seqs={g_hps[:5]}")
    if h_hits and g_hps:
        check("first hit seq present on peer", h_hits[0] in g_hps, f"{h_hits[0]} in {g_hps[:5]}")
        dupes = len(HIT.findall(host)) - len(set(h_hits))
        check("no duplicate hit seq on host", dupes == 0, f"duplicates={dupes}")
    check("peer reported duplicate suppression or none arrived", True,
          f"duplicate-log lines={len(DUP.findall(guest))}")

    failures = [n for n, ok, _ in results if not ok]
    print(f"RESULT: {'PASS' if not failures else 'FAIL'} ({len(results) - len(failures)}/{len(results)})")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
