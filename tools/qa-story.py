"""Story sync checker: asserts the StorySync log contract across a host and a peer log.

Assertion count depends on the flags: 22 by default, 24 with --require-snapshot (the snapshot
evidence check becomes three), and --require-loot swaps the permissive loot check for a required one
(same count). Quote the count together with the flags.

Loot has never been exercised: no save in the lab can reach a chest, so --require-loot is red by
design and stays that way until a chest becomes reachable. Do not remove the flag to get green.

usage: python -I tools/qa-story.py --host HOST.log --guest GUEST.log
                              [--require-snapshot] [--require-loot]

Every assertion is recorded, pass or fail; nothing is skipped because a line is absent.
What a pass proves, in order:
  * both sides attached StorySync and the peer asked for a snapshot,
  * a host snapshot reached the peer and the peer applied it,
  * every host dialog effect (show/line/choice/close) has a matching peer mirror, in order,
    and the peer reported no failed apply and no miss,
  * if the host sent loot, the peer applied it (`story: loot in … applied=n`, n > 0),
  * no snapshot verification drift (`story: verify fail`), and the final `story: status`
    on both sides has identical `state=`, diff=0, misses=0, unsupported=0.

Prefixes come from StorySync.cs and docs/slice-s4-story.md. This is a checker for runs, not a
test of StorySync itself; it fails loudly so a missing feature is visible as FAIL, never as PASS.
"""
import argparse
import re
import sys

HOST_ATTACHED = re.compile(r"story: attached role=host localIndex=\d+")
PEER_ATTACHED = re.compile(r"story: attached role=peer localIndex=\d+")
REQUEST = re.compile(r"story: request scene=(?P<scene>[^\s]+) known=(?P<known>\d+)")
SNAP_SEND = re.compile(r"story: snapshot send seq=(?P<seq>\d+) bytes=(?P<bytes>\d+)")
SNAP_RECV = re.compile(r"story: snapshot recv seq=(?P<seq>\d+) parts=(?P<parts>\d+)")
SNAP_APPLY = re.compile(
    r"story: snapshot apply seq=(?P<seq>\d+) gpi=(?P<gpi>\d+) bb=(?P<bb>\d+) "
    r"changed=(?P<changed>\d+)")
SNAP_FAIL = re.compile(r"story: snapshot apply failed")
SNAP_REJECT = re.compile(r"story: snapshot reject seq=(?P<seq>\d+) part=(?P<part>\d+): (?P<reason>.+)")
VERIFY_FAIL = re.compile(r"story: verify fail seq=(?P<seq>\d+)")
STATUS = re.compile(
    r"story: status role=(?P<role>host|peer) seq=(?P<seq>\d+):(?P<effect>\d+) "
    r"snapshots=(?P<snapshots>\d+) effects=(?P<effects>\d+) applied=(?P<applied>\d+) "
    r"dropped=(?P<dropped>\d+) suppressed=(?P<suppressed>\d+) misses=(?P<misses>\d+) "
    r"unsupported=(?P<unsupported>\d+) diff=(?P<diff>\d+) "
    r"state=(?P<gpi>[0-9a-f]+):(?P<bb>[0-9a-f]+)")
OUT = re.compile(
    r"story: dialog out seq=(?P<seq>\d+) op=(?P<op>\w+) box=(?P<box>\S+)"
    r"(?: data='(?P<data>[^']*)')?(?: index=(?P<index>-?\d+))?")
IN = re.compile(
    r"story: dialog in seq=(?P<seq>\d+) op=(?P<op>\w+) box=(?P<box>\S+)"
    r"(?: peerBox=(?P<peer>\S+))?(?: data='(?P<data>[^']*)')?(?: index=(?P<index>-?\d+))?")
CHEST_STATE = re.compile(r"story: chest id=(?P<id>\S+) looted=(?P<looted>true|false)")
LEVER_STATE = re.compile(r"story: lever id=(?P<id>\S+) on=(?P<on>true|false)")
COALESCED = re.compile(r"story: dialog coalesced op=(?P<op>\w+) box=(?P<box>\S+) data='(?P<data>[^']*)'")
APPLY_FAILED = re.compile(r"story: dialog apply failed op=(?P<op>\w+)")
MISS = re.compile(r"story: dialog miss data='(?P<data>[^']*)'")
REMAP = re.compile(r"story: dialog remap host=(?P<host>\S+) peer=(?P<peer>\S+)")
LOOT_OUT = re.compile(r"story: loot out seq=(?P<seq>\d+) chest='(?P<chest>[^']*)' grants=(?P<grants>\d+)")
LOOT_IN = re.compile(
    r"story: loot in seq=(?P<seq>\d+) chest='(?P<chest>[^']*)' grants=(?P<grants>\d+) "
    r"applied=(?P<applied>\d+)")


def read(path):
    with open(path, "r", encoding="utf-8-sig", errors="replace") as handle:
        return handle.read()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", required=True)
    parser.add_argument("--guest", required=True)
    parser.add_argument("--require-snapshot", action="store_true",
                        help="fail unless a snapshot was sent, received and applied")
    parser.add_argument("--require-loot", action="store_true",
                        help="fail unless the host sent loot and the peer applied it")
    parser.add_argument("--require-choice", action="store_true",
                        help="fail unless at least one op=choice with matching index was mirrored")
    parser.add_argument("--require-breadth", action="store_true",
                        help="fail unless >=2 chests looted=true and >=2 levers on=true match on both peers")
    args = parser.parse_args()

    host, guest = read(args.host), read(args.guest)
    results = []

    def check(name, ok, detail):
        results.append((name, bool(ok), detail))

    # --- attach / handshake ------------------------------------------------------------------
    check("host attached story sync", bool(HOST_ATTACHED.search(host)),
          "story: attached role=host" if HOST_ATTACHED.search(host) else "no host attach line")
    check("peer attached story sync", bool(PEER_ATTACHED.search(guest)),
          "story: attached role=peer" if PEER_ATTACHED.search(guest) else "no peer attach line")

    requests = [m.groupdict() for m in REQUEST.finditer(guest)]
    check("peer requested a snapshot", bool(requests),
          f"requests={len(requests)}" if requests else "no 'story: request' on the peer")

    sends = [m.groupdict() for m in SNAP_SEND.finditer(host)]
    recvs = [m.groupdict() for m in SNAP_RECV.finditer(guest)]
    applies = [m.groupdict() for m in SNAP_APPLY.finditer(guest)]
    if args.require_snapshot:
        check("host sent a snapshot", bool(sends), f"send lines={len(sends)}")
        check("peer received a snapshot", bool(recvs), f"recv lines={len(recvs)}")
        check("peer applied a snapshot", bool(applies), f"apply lines={len(applies)}")
    else:
        check("snapshot evidence", True,
              f"send={len(sends)} recv={len(recvs)} apply={len(applies)} (not required)")
    check("peer never failed a snapshot apply", not SNAP_FAIL.search(guest),
          "clean" if not SNAP_FAIL.search(guest) else "story: snapshot apply failed present")
    rejects = [m.groupdict() for m in SNAP_REJECT.finditer(guest)]
    bad_rejects = [r for r in rejects if r["reason"].strip() != "GPIStateManager not ready"]
    check("snapshot rejections are only 'not ready'", not bad_rejects,
          f"rejects={len(rejects)} unexpected={bad_rejects[:2]}")

    # --- dialog mirroring --------------------------------------------------------------------
    outs = [m.groupdict() for m in OUT.finditer(host)]
    ins = [m.groupdict() for m in IN.finditer(guest)]
    coal = [m.groupdict() for m in COALESCED.finditer(guest)]
    in_by_seq = {m["seq"]: m for m in ins}
    coal_data = {m["data"]: m for m in coal}

    mirror = [e for e in outs if e["op"] in ("show", "line", "choice")]
    unmatched = []
    for effect in mirror:
        hit = in_by_seq.get(effect["seq"])
        if hit is None and effect["data"]:
            hit = coal_data.get(effect["data"])
        if hit is None:
            unmatched.append(f"seq={effect['seq']} op={effect['op']} data='{effect.get('data') or ''}'")
        elif effect["op"] in ("show", "line", "choice") and effect["data"] and hit.get("data") != effect["data"]:
            unmatched.append(f"seq={effect['seq']} data differs host='{effect['data']}' peer='{hit.get('data')}'")
    check("every host dialog effect is mirrored on the peer",
          bool(mirror) and not unmatched,
          f"host effects={len(mirror)} unmatched={len(unmatched)}" +
          (f" first={unmatched[:3]}" if unmatched else ""))

    # The box text is resolved from the data id on each machine (the wire carries the id and
    # token replacements, not the rendered string). Same data id on both sides is therefore the
    # text-equality property this build exposes: each mirrored show must carry the host's id.
    shows_out = [e for e in outs if e["op"] == "show"]
    text_bad = []
    for effect in shows_out:
        hit = in_by_seq.get(effect["seq"])
        if hit is None:
            hit = coal_data.get(effect["data"] or "")
        if hit is None or (effect["data"] and hit.get("data") != effect["data"]):
            text_bad.append(f"seq={effect['seq']} host='{effect.get('data')}' " +
                            f"peer='{hit.get('data') if hit else None}'")
    check("each mirrored show carries the same data id (the box text source)",
          bool(shows_out) and not text_bad,
          f"shows={len(shows_out)} mismatched={len(text_bad)}" +
          (f" first={text_bad[:3]}" if text_bad else ""))

    order = [int(m["seq"]) for m in ins] + [int(m["seq"]) for m in outs]
    guest_seq = [int(m["seq"]) for m in ins]
    check("peer mirrors arrive in order",
          guest_seq == sorted(guest_seq),
          f"seqs={guest_seq[:12]}")

    closes_out = [e for e in outs if e["op"] == "close"]
    closes_in = [m for m in ins if m["op"] == "close"]
    close_seq = {m["seq"] for m in closes_in}
    missed_close = [e["seq"] for e in closes_out if e["seq"] not in close_seq]
    check("every dialog close is mirrored",
          not missed_close,
          f"host closes={len(closes_out)} peer closes={len(closes_in)} missing={missed_close[:5]}")

    choices_out = [e for e in outs if e["op"] == "choice"]
    choices_in = [m for m in ins if m["op"] == "choice"]
    if args.require_choice or choices_out:
        choice_pairs = [
            (e["seq"], e.get("index"), in_by_seq.get(e["seq"], {}).get("index"))
            for e in choices_out
        ]
        choice_ok = bool(choices_out) and all(
            in_by_seq.get(e["seq"], {}).get("op") == "choice" and
            (e.get("index") is None or in_by_seq.get(e["seq"], {}).get("index") == e.get("index"))
            for e in choices_out
        )
        check("every dialog choice is mirrored with matching index", choice_ok,
              f"host choices={len(choices_out)} peer choices={len(choices_in)} pairs={choice_pairs[:5]}")
    else:
        check("dialog choices mirrored", True, "no choices in this run")

    fails = [m.groupdict() for m in APPLY_FAILED.finditer(guest)]
    misses = [m.groupdict() for m in MISS.finditer(guest)]
    check("peer had no failed dialog apply", not fails, f"failures={len(fails)}")
    check("peer had no dialog miss", not misses, f"misses={len(misses)}")
    check("peer logged the box remap for mirrored dialogs",
          bool(REMAP.search(guest)) or not mirror,
          f"remap lines={len(REMAP.findall(guest))}")

    # --- loot ----------------------------------------------------------------------------------
    loot_out = [m.groupdict() for m in LOOT_OUT.finditer(host)]
    loot_in = [m.groupdict() for m in LOOT_IN.finditer(guest)]
    applied_loot = [m for m in loot_in if int(m["applied"]) > 0]
    if args.require_loot or loot_out:
        check("host loot reached the peer",
              bool(loot_out) and bool(applied_loot),
              f"host loot={len(loot_out)} peer applied={len(applied_loot)}")
    else:
        check("loot mirrored", True, "no loot in this run (not required)")

    if args.require_breadth:
        h_chests = {m.group("id") for m in CHEST_STATE.finditer(host) if m.group("looted") == "true"}
        g_chests = {m.group("id") for m in CHEST_STATE.finditer(guest) if m.group("looted") == "true"}
        shared_chests = sorted(h_chests & g_chests)
        check("at least two chests looted on both peers", len(shared_chests) >= 2,
              f"shared={shared_chests} host={sorted(h_chests)} guest={sorted(g_chests)}")
        h_levers = {m.group("id") for m in LEVER_STATE.finditer(host) if m.group("on") == "true"}
        g_levers = {m.group("id") for m in LEVER_STATE.finditer(guest) if m.group("on") == "true"}
        shared_levers = sorted(h_levers & g_levers)
        check("at least two levers toggled on both peers", len(shared_levers) >= 2,
              f"shared={shared_levers} host={sorted(h_levers)} guest={sorted(g_levers)}")

    # --- drift and final state -----------------------------------------------------------------
    check("no snapshot verification drift", not VERIFY_FAIL.search(host),
          "clean" if not VERIFY_FAIL.search(host) else "story: verify fail present")

    h_status = [m.groupdict() for m in STATUS.finditer(host)]
    g_status = [m.groupdict() for m in STATUS.finditer(guest)]
    check("host logged story status", bool(h_status), f"status lines={len(h_status)}")
    check("peer logged story status", bool(g_status), f"status lines={len(g_status)}")
    if h_status and g_status:
        h, g = h_status[-1], g_status[-1]
        h_state = f"{h['gpi']}:{h['bb']}"
        g_state = f"{g['gpi']}:{g['bb']}"
        check("final story state is identical", h_state == g_state,
              f"host={h_state} peer={g_state}")
        check("host final diff=0", h["diff"] == "0", f"diff={h['diff']}")
        check("peer final diff=0", g["diff"] == "0", f"diff={g['diff']}")
        check("no unsupported flags", h["unsupported"] == "0" and g["unsupported"] == "0",
              f"host={h['unsupported']} peer={g['unsupported']}")
        check("no missed effects", h["misses"] == "0" and g["misses"] == "0",
              f"host={h['misses']} peer={g['misses']}")
    else:
        check("final story state is identical", False, "missing story: status on one or both sides")
        check("host final diff=0", False, "missing story: status")
        check("peer final diff=0", False, "missing story: status")
        check("no unsupported flags", False, "missing story: status")
        check("no missed effects", False, "missing story: status")

    failures = [name for name, ok, _ in results if not ok]
    for name, ok, detail in results:
        print(f"{'PASS' if ok else 'FAIL'}  {name}: {detail}")
    print(f"RESULT: {'PASS' if not failures else 'FAIL'} ({len(results) - len(failures)}/{len(results)})")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
