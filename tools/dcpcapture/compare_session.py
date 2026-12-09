"""Compare device state after each action: official capture vs our replay.

usage: python compare_session.py official.log replay.log START [END]
Both streams are seeded with the official traffic before START (our start-up already matches
it). The official stream is cut into actions at gaps of >= 0.6 s; after each action the full
device state (every key/sub ever written) of both streams is compared.
"""
import struct
import sys
from datetime import datetime, timedelta

sys.path.insert(0, __import__("os").path.dirname(__file__))
from decode import frames, NAMES  # noqa: E402


def t(s):
    return datetime.strptime(s, "%H:%M:%S.%f")


def apply(state, cmd, sub, payload):
    if cmd in (0x800, 0x80c, 0x80f, -1, 0, 3, 4):
        return
    p = bytes.fromhex(payload) if payload and payload[0] != "(" else b""
    if cmd in (0x801, 0x80b):
        for i in range(0, len(p) - 7, 8):
            k, v = struct.unpack_from("<Ii", p, i)
            state[(cmd, k)] = v
    else:
        state[(cmd, sub)] = payload


def label(key):
    cmd, sub = key
    return f"{NAMES.get(cmd, hex(cmd))}{'.key' if cmd in (0x801, 0x80b) else '/'}{sub:#x}"


def main():
    off_path, ours_path, start = sys.argv[1], sys.argv[2], t(sys.argv[3])
    end = t(sys.argv[4]) if len(sys.argv) > 4 else None
    off = [(t(a), c, s, p) for a, c, s, p in frames(off_path)]
    ours = [(t(a), c, s, p) for a, c, s, p in frames(ours_path)]

    base = {}
    for ts, c, s, p in off:
        if ts < start:
            apply(base, c, s, p)
    acts = [(ts, c, s, p) for ts, c, s, p in off if ts >= start and (end is None or ts < end) and c not in (0x800, 0x80c)]

    # group official frames into actions
    groups, cur = [], []
    for f in acts:
        if cur and (f[0] - cur[-1][0]).total_seconds() >= 0.6:
            groups.append(cur)
            cur = []
        cur.append(f)
    if cur:
        groups.append(cur)

    so, su = dict(base), dict(base)
    oi = ui = 0
    ours_acts = [f for f in ours if f[0] >= start and (end is None or f[0] < end)]
    total_bad = 0
    for g in groups:
        cutoff = g[-1][0] + timedelta(seconds=0.5)
        for f in g:
            apply(so, *f[1:])
        while ui < len(ours_acts) and ours_acts[ui][0] <= cutoff:
            apply(su, *ours_acts[ui][1:])
            ui += 1
        kinds = sorted({NAMES.get(f[1], hex(f[1])) for f in g})
        diffs = [(k, so.get(k), su.get(k)) for k in sorted(set(so) | set(su)) if so.get(k) != su.get(k)]
        total_bad += bool(diffs)
        print(f"\n[{g[0][0]:%H:%M:%S}] official sent {len(g)} frames ({', '.join(kinds)}) -> "
              + ("MATCH" if not diffs else f"{len(diffs)} differences"))
        for k, a, b in diffs[:12]:
            print(f"    {label(k)}: official={a} ours={b}")
        if len(diffs) > 12:
            print(f"    ... {len(diffs) - 12} more")
    print(f"\n{len(groups)} actions, {total_bad} with differences")


if __name__ == "__main__":
    main()
