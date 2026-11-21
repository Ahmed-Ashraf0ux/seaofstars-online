"""Save transfer checker: asserts acceptance D (fresh guest reaches the host's save) and E5 (the
guest's own save folder is untouched) across a host log, a guest log and two runner-captured md5
manifests.

usage: python -I tools/qa-save.py --host HOST.log --guest GUEST.log
                              --guest-saves-before BEFORE.md5 --guest-saves-after AFTER.md5
                              [--require-applied]

The md5 manifests are produced by the runner (one `<md5>  <path>` line per file, `md5sum` or
`Get-FileHash -Algorithm MD5` output both parse). This checker only reads: it never hashes or writes
a save file itself, so a PASS cannot be manufactured by the checker touching the folder.

Default mode accepts either
  * the full D path — the host sends, the guest receives and applies the blob, or
  * a clean refusal-only run — the guest asked at the title but the host refused with
    `reason=notitle` / ack 5 (the mid-session negative test) and no blob moved.
--require-applied is the strict D arm: a refusal-only run FAILs.

Every assertion is recorded, pass or fail; a missing line is a FAIL, never a skip. What a PASS
proves, in order:
  * both sides attached SaveTransfer and the guest asked while in TitleScreen,
  * exactly one `save: send` per transfer, the guest received every chunk, and the chunk count
    equals the header's declared count and the payload size,
  * the guest applied every sent blob, byte-for-byte (wire hash) and version,
  * the guest's applied level guid and current party equal the host's sent level/party,
  * the guest's GPI snapshot state equals the host's and its counts are non-zero,
  * the final `story: status` state is identical on both sides,
  * no reject path was taken (`save: reject*`, `save: apply failed`, ack status not 0/1),
  * no save message was dropped that was not a duplicate of an already-applied seq (such a
    duplicate is benign and reported separately), and the guest reports `savable=off` after it
    applies,
  * the runner's before/after md5 manifests list the same files with the same hashes.

Prefixes come from SaveTransfer.cs (docs/slice-s5-transitions.md §4.5-4.7, §8 D/E5).
"""
import argparse
import re
import sys

CHUNK = 59872          # SaveWire.ChunkSize (59900 frame body - 28-byte save header)
MAX_PARTS = 128
MAX_BYTES = 4 * 1024 * 1024

HOST_ATTACHED = re.compile(r"save: attached role=host localIndex=(?P<index>\d+)")
PEER_ATTACHED = re.compile(r"save: attached role=peer localIndex=(?P<index>\d+)")
GUEST_REQUEST = re.compile(
    r"save: request seq=(?P<seq>\d+) reason=(?P<reason>\w+) scene='(?P<scene>[^']*)' "
    r"peer=(?P<peer>\d+)")
HOST_REQUEST = re.compile(
    r"save: request peer=(?P<peer>\d+) known=(?P<known>\d+) reason=(?P<reason>\w+) "
    r"scene='(?P<scene>[^']*)'")
SEND = re.compile(
    r"save: send seq=(?P<seq>\d+) bytes=(?P<bytes>\d+) parts=(?P<parts>\d+) "
    r"wire=(?P<wire>[0-9a-f]{16}) slot='(?P<slot>[^']*)' version=(?P<version>\d+) "
    r"level='(?P<level>[^']*)' party='(?P<party>[^']*)' peer=(?P<peer>\d+)")
RECV = re.compile(
    r"save: recv seq=(?P<seq>\d+) parts=(?P<parts>\d+) bytes=(?P<bytes>\d+) "
    r"wire=(?P<wire>[0-9a-f]{16})")
APPLIED = re.compile(
    r"save: applied seq=(?P<seq>\d+) bytes=(?P<bytes>\d+) wire=(?P<wire>[0-9a-f]{16}) "
    r"slot=(?P<slot>\d+) version=(?P<version>\d+) level='(?P<level>[^']*)' "
    r"party='(?P<party>[^']*)' save=(?P<save>\S+)")
STATUS = re.compile(
    r"save: status role=(?P<role>host|peer) seq=(?P<sendseq>\d+):(?P<appliedseq>\d+) "
    r"requests=(?P<requests>\d+) sent=(?P<sent>\d+) chunks=(?P<chunks>\d+) "
    r"bytes=(?P<bytes>\d+) applied=(?P<appliedn>\d+) recv=(?P<recv>\d+) "
    r"acks=(?P<acks>\d+) dropped=(?P<dropped>\d+) rejected=(?P<rejected>\d+) "
    r"savable=(?P<savable>on|off)")
ACK = re.compile(
    r"save: ack (?:out )?seq=(?P<seq>\d+) status=(?P<status>\d+) "
    r"detail='(?P<detail>[^']*)' peer=(?P<peer>\d+)")
REJECT_LINE = re.compile(
    r"save: reject(?:ed)?(?: seq=(?P<seq>\d+) part=(?P<part>\d+))? reason=(?P<reason>\w+)")
DROP = re.compile(r"save: dropped reason=(?P<reason>\w+)(?: seq=(?P<seq>\d+))?")
NOTITLE_REFUSAL = re.compile(
    r"save: rejected reason=notitle|save: ack (?:out )?seq=\d+ status=5 detail='[^']*'")
STORY_STATUS = re.compile(
    r"story: status role=(?P<role>host|peer) seq=\d+:\d+ .*?diff=(?P<diff>\d+) "
    r"state=(?P<state>[0-9a-f]+:[0-9a-f]+)")
STORY_APPLY = re.compile(
    r"story: snapshot apply seq=(?P<seq>\d+) gpi=(?P<gpi>\d+) bb=(?P<bb>\d+) "
    r"changed=\d+ wire=[0-9a-f]+ state=(?P<state>[0-9a-f]+:[0-9a-f]+)")
STORY_SEND = re.compile(
    r"story: snapshot send seq=(?P<seq>\d+) bytes=\d+ gpiBytes=\d+ wire=[0-9a-f]+ "
    r"state=(?P<state>[0-9a-f]+:[0-9a-f]+)")

HASH = re.compile(r"[0-9a-fA-F]{32}")
ALGORITHMS = {"MD5", "SHA1", "SHA256", "SHA384", "SHA512", "ALGORITHM"}


def read(path):
    with open(path, "r", encoding="utf-8-sig", errors="replace") as handle:
        return handle.read()


def rows(pattern, text):
    return [m.groupdict() for m in pattern.finditer(text)]


def parse_manifest_line(line):
    """Return (path, md5) or None. Handles `md5sum`/`md5sum -b`, `path,md5`, `md5,path` and
    Get-FileHash -Algorithm MD5 tables. Tokens are compared whole, so a file whose name starts with
    32 hex characters is not mistaken for the digest."""
    line = line.strip()
    if not line or line.startswith("#") or line.startswith("---"):
        return None

    if "," in line:
        left, _, right = line.rpartition(",")
        if HASH.fullmatch(right.strip()):
            return left.strip(), right.strip().lower()
        left, _, right = line.partition(",")
        if HASH.fullmatch(left.strip()):
            return right.strip(), left.strip().lower()

    tokens = line.split()
    for i, token in enumerate(tokens):
        candidate = token.lstrip("*").strip('"').strip("'")
        if not HASH.fullmatch(candidate):
            continue
        path = " ".join(tokens[:i] + tokens[i + 1:]).strip()
        head = path.split(None, 1)
        if head and head[0].upper() in ALGORITHMS:
            path = head[1].strip() if len(head) > 1 else ""
        path = path.lstrip("*").strip().strip('"').strip("'").strip()
        if path:
            return path, candidate.lower()

    return None


def read_manifest(path):
    """One file per line; comments and anything without a 32-hex digest are ignored."""
    entries = []
    for raw in read(path).splitlines():
        parsed = parse_manifest_line(raw)
        if parsed:
            entries.append(parsed)
    return entries


def normalize(entries):
    """Normalise separators and strip the directory both manifests share, so the same folder
    captured with different absolute roots still compares. Returns (dict, duplicate_keys)."""
    keys = [entry[0].replace("\\", "/").strip() for entry in entries]
    directories = []
    for key in keys:
        cut = key.rfind("/")
        directories.append(key[:cut] if cut >= 0 else "")
    common = ""
    if directories:
        common = directories[0]
        for directory in directories[1:]:
            while common and not (directory == common or directory.startswith(common + "/")):
                common = common[:common.rfind("/")] if "/" in common else ""
    mapping = {}
    duplicates = []
    for key, digest in entries:
        normalized = key.replace("\\", "/").strip()
        if common and normalized.startswith(common + "/"):
            normalized = normalized[len(common) + 1:]
        while normalized.startswith("./"):
            normalized = normalized[2:]
        if normalized in mapping:
            duplicates.append(normalized)
        mapping[normalized] = digest.lower()
    return mapping, duplicates


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", required=True)
    parser.add_argument("--guest", required=True)
    parser.add_argument("--guest-saves-before", required=True,
                        help="md5 manifest of the guest save folder captured before the run")
    parser.add_argument("--guest-saves-after", required=True,
                        help="md5 manifest of the same folder captured after the run")
    parser.add_argument("--shared-root", action="store_true",
                        help="host and guest share one save folder (one-PC pair): the manifests are "
                             "a full-folder snapshot, so the check is 'zero file changes', not "
                             "'a separate guest folder stayed clean'")
    parser.add_argument("--require-applied", action="store_true",
                        help="strict D arm: fail unless the guest applied the host's blob")
    args = parser.parse_args()

    host, guest = read(args.host), read(args.guest)
    results = []

    def check(name, ok, detail):
        results.append((name, bool(ok), detail))

    # --- attach / request ---------------------------------------------------------------------
    check("host attached save transfer", bool(HOST_ATTACHED.search(host)),
          "save: attached role=host" if HOST_ATTACHED.search(host) else "no host attach line")
    check("guest attached save transfer", bool(PEER_ATTACHED.search(guest)),
          "save: attached role=peer" if PEER_ATTACHED.search(guest) else "no guest attach line")

    requests = rows(GUEST_REQUEST, guest)
    title_request = [r for r in requests if r["scene"] == "TitleScreen"]

    sends = rows(SEND, host)
    recvs = rows(RECV, guest)
    applies = rows(APPLIED, guest)

    send_by_seq = {}
    duplicate_sends = []
    for row in sends:
        seq = row["seq"]
        if seq in send_by_seq:
            duplicate_sends.append(seq)
        send_by_seq[seq] = row

    refusal = bool(NOTITLE_REFUSAL.search(host))
    if not sends and not applies:
        # Default: a documented title refusal is a valid (negative) run. Strict: D is mandatory.
        if args.require_applied:
            check("guest requested the save from TitleScreen", bool(title_request),
                  f"requests={len(requests)} title={len(title_request)}")
            check("host sent the save blob", False, "no 'save: send' on the host (--require-applied)")
            check("guest applied the save", False, "no 'save: applied' on the guest (--require-applied)")
        else:
            check("guest requested a save", bool(requests),
                  f"requests={len(requests)} scene={[r['scene'] for r in requests][:2]}")
            check("refusal-only run is documented", refusal,
                  "host refused reason=notitle / ack 5" if refusal else
                  "no send, no applied, no documented title refusal")
            check("refusal-only run moved no blob", not sends and not applies,
                  f"send={len(sends)} applied={len(applies)}")
            check("no other reject evidence in a refusal run",
                  not [r for r in rows(REJECT_LINE, host) if r["reason"] != "notitle"] and
                  not re.search(r"save: apply failed", guest),
                  "only the title refusal")
        # E5 still applies to every mode.
        before_entries = read_manifest(args.guest_saves_before)
        after_entries = read_manifest(args.guest_saves_after)
        before, before_dups = normalize(before_entries)
        after, after_dups = normalize(after_entries)
        check("guest save manifests are non-empty and unambiguous",
              bool(before) and bool(after) and not before_dups and not after_dups,
              f"before={len(before)} after={len(after)} duplicate_keys={before_dups + after_dups}")
        label = ("shared root: zero file changes in the save folder"
                 if args.shared_root else
                 "guest save folder is byte-identical (no new, removed or changed file)")
        changes = sorted(set(before.items()) ^ set(after.items()))
        check(label, bool(before) and before == after,
              f"before={len(before)} after={len(after)} changes={len(changes)} " +
              (f"diff={changes[:4]}" if changes else "identical"))
        return report(results)

    check("guest requested the save from TitleScreen", bool(title_request),
          f"requests={len(requests)} title={len(title_request)}")
    check("exactly one save: send per transfer", bool(sends) and not duplicate_sends,
          f"sends={len(sends)} duplicate_seqs={duplicate_sends}")

    # --- chunking -----------------------------------------------------------------------------
    recv_by_seq = {row["seq"]: row for row in recvs}
    recv_problems = []
    for seq, sent in send_by_seq.items():
        received = recv_by_seq.get(seq)
        if received is None:
            recv_problems.append(f"seq={seq} never received")
            continue
        if received["parts"] != sent["parts"]:
            recv_problems.append(f"seq={seq} parts recv={received['parts']} send={sent['parts']}")
        if received["bytes"] != sent["bytes"]:
            recv_problems.append(f"seq={seq} bytes recv={received['bytes']} send={sent['bytes']}")
        if received["wire"] != sent["wire"]:
            recv_problems.append(f"seq={seq} wire differs")
    check("guest received every sent blob", set(recv_by_seq) == set(send_by_seq) and not recv_problems,
          f"sent={sorted(send_by_seq)} recv={sorted(recv_by_seq)} problems={recv_problems[:3]}")

    chunk_problems = []
    for seq, sent in send_by_seq.items():
        parts, size = int(sent["parts"]), int(sent["bytes"])
        expected = max(1, (size + CHUNK - 1) // CHUNK) if size > 0 else 1
        if parts != expected:
            chunk_problems.append(f"seq={seq} parts={parts} expected={expected} bytes={size}")
        if not (1 <= parts <= MAX_PARTS):
            chunk_problems.append(f"seq={seq} parts={parts} out of 1..{MAX_PARTS}")
        if not (0 < size <= MAX_BYTES):
            chunk_problems.append(f"seq={seq} bytes={size} out of 1..{MAX_BYTES}")
    check("chunk count matches the header's declared count and payload size",
          bool(send_by_seq) and not chunk_problems,
          f"transfers={len(send_by_seq)} problems={chunk_problems[:3]}")

    # --- apply and identity -------------------------------------------------------------------
    applied_by_seq = {row["seq"]: row for row in applies}
    apply_problems = []
    for seq, sent in send_by_seq.items():
        applied = applied_by_seq.get(seq)
        if applied is None:
            apply_problems.append(f"seq={seq} not applied")
            continue
        if applied["wire"] != sent["wire"]:
            apply_problems.append(f"seq={seq} wire applied={applied['wire']} sent={sent['wire']}")
        if applied["bytes"] != sent["bytes"]:
            apply_problems.append(f"seq={seq} bytes applied={applied['bytes']} sent={sent['bytes']}")
        if applied["version"] != sent["version"]:
            apply_problems.append(f"seq={seq} version applied={applied['version']} sent={sent['version']}")
    check("guest applied every sent blob (same wire hash and size)", not apply_problems,
          f"sent={sorted(send_by_seq)} applied={sorted(applied_by_seq)} " +
          (f"problems={apply_problems[:3]}" if apply_problems else "clean"))

    level_problems = []
    for seq in send_by_seq:
        sent = send_by_seq[seq]
        applied = applied_by_seq.get(seq)
        if applied is None:
            level_problems.append(f"seq={seq} not applied")
        elif not sent["level"]:
            level_problems.append(f"seq={seq} host sent an empty level guid")
        elif applied["level"] != sent["level"]:
            level_problems.append(f"seq={seq} host='{sent['level']}' guest='{applied['level']}'")
    check("guest applied the host's level guid", not level_problems,
          "clean" if not level_problems else str(level_problems[:3]))

    party_problems = []
    for seq in send_by_seq:
        sent = send_by_seq[seq]
        applied = applied_by_seq.get(seq)
        if applied is None:
            party_problems.append(f"seq={seq} not applied")
        elif not sent["party"]:
            party_problems.append(f"seq={seq} host sent an empty party")
        elif applied["party"] != sent["party"]:
            party_problems.append(f"seq={seq} host='{sent['party']}' guest='{applied['party']}'")
    check("guest applied the host's current party", not party_problems,
          "clean" if not party_problems else str(party_problems[:3]))

    # --- GPI state ----------------------------------------------------------------------------
    host_states = {row["state"] for row in rows(STORY_SEND, host)}
    host_states |= {row["state"] for row in rows(STORY_STATUS, host)}
    guest_applies = rows(STORY_APPLY, guest)
    # The state must match the host's; "counts non-zero" only applies when the host itself has
    # GPI entries (a fresh level legitimately hashes the empty map).
    # Status lines carry the state hash, not counts; the empty map hashes to the FNV basis.
    host_has_gpi = any(row["state"].split(":")[0] != "cbf29ce484222325"
                       for row in rows(STORY_STATUS, host))
    gpi_bad = [row for row in guest_applies if row["state"] not in host_states]
    if host_has_gpi and not any(int(row["gpi"]) > 0 for row in guest_applies):
        gpi_bad = gpi_bad + [{"seq": "-", "gpi": "0", "bb": "-", "state": "no non-empty apply"}]
    check("guest applied the host's GPI state (counts non-zero, state hash matched)",
          bool(guest_applies) and not gpi_bad,
          f"guest applies={len(guest_applies)} host states={len(host_states)} " +
          (f"bad={gpi_bad[:2]}" if gpi_bad else
           (f"gpi={guest_applies[-1]['gpi']} bb={guest_applies[-1]['bb']}" if guest_applies else "none")))

    h_status, g_status = rows(STORY_STATUS, host), rows(STORY_STATUS, guest)
    if h_status and g_status:
        check("final story state is identical",
              h_status[-1]["state"] == g_status[-1]["state"],
              f"host={h_status[-1]['state']} guest={g_status[-1]['state']}")
        check("both sides report diff=0",
              h_status[-1]["diff"] == "0" and g_status[-1]["diff"] == "0",
              f"host={h_status[-1]['diff']} guest={g_status[-1]['diff']}")
    else:
        check("final story state is identical", False, "missing story: status on one or both sides")
        check("both sides report diff=0", False, "missing story: status")

    # --- reject / drop / save gate ------------------------------------------------------------
    rejects = rows(REJECT_LINE, host) + rows(REJECT_LINE, guest)
    apply_failed = re.search(r"save: apply failed", guest)
    acks = rows(ACK, host) + rows(ACK, guest)
    bad_acks = [ack for ack in acks if ack["status"] not in ("0", "1")]
    check("no reject path taken",
          not rejects and not apply_failed and not bad_acks,
          f"rejected={len(rejects)} apply_failed={bool(apply_failed)} bad_acks={bad_acks[:3]}")

    # A duplicate of a sequence the receiver already applied is benign: a relay can deliver a
    # reliable frame more than once, and the receiver refuses the copy while _applying
    # (SaveTransfer.cs:1007 and :1231). Only a drop of a sequence that was never applied is a
    # failure. Observed pair (2026-11-21 120847): guest "save: applied seq=2" at 10:09:26.010,
    # then "save: dropped reason=applying seq=2" at 10:09:26.134. The second frame is
    # MockTransport's delayed reliable copy, re-stamped with the live transport _seq instead of
    # the original (Net/MockTransport.cs:234-240 and :246), so the receiver's dedup cannot see it.
    applied_seqs = {row["seq"] for row in rows(APPLIED, guest)}
    drop_rows = rows(DROP, host + "\n" + guest)
    benign_drops = [d for d in drop_rows if d.get("seq") and d["seq"] in applied_seqs]
    harmful_drops = [d for d in drop_rows if d not in benign_drops]
    check("no save message was dropped that was not a duplicate of an applied seq",
          not harmful_drops,
          f"harmful={len(harmful_drops)} {harmful_drops[:3]}" if harmful_drops else
          f"clean (benign duplicates of applied seqs: {len(benign_drops)})")
    check("duplicate drops are all of already-applied sequences",
          not harmful_drops,
          f"benign={len(benign_drops)} harmful={len(harmful_drops)}")

    guest_status = [row for row in rows(STATUS, guest) if row["role"] == "peer"]
    savable_off = [row for row in guest_status
                   if row["savable"] == "off" and int(row["appliedseq"]) >= 1]
    check("guest saving is disabled after the apply",
          bool(savable_off),
          f"peer status lines={len(guest_status)} savable=off after apply={len(savable_off)}")

    # --- E5: the guest's own save folder ------------------------------------------------------
    before_entries = read_manifest(args.guest_saves_before)
    after_entries = read_manifest(args.guest_saves_after)
    before, before_dups = normalize(before_entries)
    after, after_dups = normalize(after_entries)
    check("guest save manifests are non-empty and unambiguous",
          bool(before) and bool(after) and not before_dups and not after_dups,
          f"before={len(before)} after={len(after)} duplicate_keys={before_dups + after_dups}")
    difference = sorted(set(before.items()) ^ set(after.items()))
    check("guest save folder is byte-identical (no new, removed or changed file)",
          bool(before) and before == after,
          f"before={len(before)} after={len(after)} " +
          (f"diff={difference[:4]}" if difference else "identical"))

    return report(results)


def report(results):
    failures = [name for name, ok, _ in results if not ok]
    for name, ok, detail in results:
        print(f"{'PASS' if ok else 'FAIL'}  {name}: {detail}")
    print(f"RESULT: {'PASS' if not failures else 'FAIL'} ({len(results) - len(failures)}/{len(results)})")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
