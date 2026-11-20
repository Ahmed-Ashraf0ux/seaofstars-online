#!/usr/bin/env python3
"""Lab-only save crafting for Sea of Stars.

The .sos format is a ULEB128-encoded length of the payload followed by UTF-8 JSON. The
"checksum" people report is that length: any edit that changes the payload size is silently
refused by the game (it falls back to another slot) unless the prefix is rewritten.

Sources: pROPs' notes on the save format (gist 3bb738b92e07e2db475bd2d463d4c080) and the
locations list in al2f/sea-of-stars-edit (data/locations.json).

Never run this against a player's save. Copies only, under local/.
"""
import argparse
import hashlib
import json
import sys


def read_varint(b):
    value = 0
    shift = 0
    i = 0
    while True:
        if i >= len(b):
            raise ValueError("truncated varint prefix")
        c = b[i]
        value |= (c & 0x7F) << shift
        i += 1
        shift += 7
        if not c & 0x80:
            return value, i


def write_varint(value):
    out = bytearray()
    while True:
        byte = value & 0x7F
        value >>= 7
        if value:
            out.append(byte | 0x80)
        else:
            out.append(byte)
            return bytes(out)


def load(path):
    raw = open(path, "rb").read()
    length, prefix_len = read_varint(raw)
    payload = raw[prefix_len:]
    ok = length == len(payload)
    try:
        data = json.loads(payload.decode("utf-8"))
        parsed = True
    except Exception as exc:  # noqa: BLE001 - report, do not raise on inspection
        data = None
        parsed = False
        print(f"payload is not valid JSON: {exc}", file=sys.stderr)
    return raw, length, prefix_len, payload, ok, parsed, data


def cmd_inspect(args):
    raw, length, prefix_len, payload, ok, parsed, data = load(args.file)
    print(f"file            {args.file}")
    print(f"size            {len(raw)}")
    print(f"prefix bytes    {prefix_len} (uleb128 value {length})")
    print(f"payload bytes   {len(payload)}")
    print(f"prefix correct  {ok}")
    print(f"json parsed     {parsed}")
    if parsed:
        cd = data.get("checkpointData") or {}
        level = (cd.get("level") or {}).get("levelDefinitionGuid")
        print(f"saveId          {data.get('saveId')}")
        print(f"slotIndex       {data.get('slotIndex')}")
        print(f"level           {level}")
        print(f"savepointId     {cd.get('savepointId')}")
        print(f"position        {cd.get('position')}")
        print(f"entrance        {data.get('lastUsedEntranceId')}")
    print(f"md5             {hashlib.md5(raw).hexdigest()}")
    return 0 if ok and parsed else 1


def cmd_set_level(args):
    raw, length, prefix_len, payload, ok, parsed, data = load(args.source)
    if not parsed:
        print("refusing: payload is not valid JSON", file=sys.stderr)
        return 1
    cd = data.get("checkpointData")
    if not isinstance(cd, dict):
        print("refusing: no checkpointData object", file=sys.stderr)
        return 1
    cd["level"] = {"levelDefinitionGuid": args.level}
    if args.checkpoint is not None:
        cd["savepointId"] = args.checkpoint
    pos = cd.get("position") or {}
    pos["x"] = args.x
    pos["y"] = args.y
    pos["z"] = args.z
    cd["position"] = pos
    if args.clear_entrance:
        data["lastUsedEntranceId"] = ""
    new_payload = json.dumps(data, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    out = write_varint(len(new_payload)) + new_payload
    open(args.dest, "wb").write(out)
    print(f"wrote           {args.dest}")
    print(f"payload bytes   {len(new_payload)} (was {len(payload)})")
    print(f"prefix bytes    {len(write_varint(len(new_payload)))} (was {prefix_len})")
    print(f"level           {args.level} checkpoint {cd.get('savepointId')}")
    print(f"entrance        {data.get('lastUsedEntranceId')!r}")
    print(f"md5             {hashlib.md5(out).hexdigest()}")
    return 0


def cmd_fix(args):
    raw, length, prefix_len, payload, ok, parsed, _ = load(args.file)
    if not parsed:
        print("refusing: payload is not valid JSON", file=sys.stderr)
        return 1
    out = write_varint(len(payload)) + payload
    if out == raw:
        print("prefix already correct; nothing written")
        return 0
    open(args.file, "wb").write(out)
    print(f"rewrote prefix: {length} -> {len(payload)}; size {len(raw)} -> {len(out)}")
    print(f"md5             {hashlib.md5(out).hexdigest()}")
    return 0


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="cmd", required=True)

    i = sub.add_parser("inspect", help="print prefix, level, checkpoint, entrance, md5")
    i.add_argument("file")
    i.set_defaults(func=cmd_inspect)

    s = sub.add_parser("set-level", help="write a copy pointing at another level/checkpoint")
    s.add_argument("source")
    s.add_argument("dest")
    s.add_argument("--level", required=True, help="levelDefinitionGuid, 32 hex chars")
    s.add_argument("--checkpoint", type=int, default=None, help="savepointId")
    s.add_argument("--x", type=float, required=True)
    s.add_argument("--y", type=float, required=True)
    s.add_argument("--z", type=float, required=True)
    s.add_argument("--clear-entrance", action="store_true", help="blank lastUsedEntranceId")
    s.set_defaults(func=cmd_set_level)

    f = sub.add_parser("fix", help="recompute the length prefix after a manual edit")
    f.add_argument("file")
    f.set_defaults(func=cmd_fix)

    args = p.parse_args()
    return args.func(args)


if __name__ == "__main__":
    sys.exit(main())
