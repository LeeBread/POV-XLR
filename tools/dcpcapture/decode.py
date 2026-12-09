"""Decode dcpcapture / GoXLR Control capture logs into readable DCP commands.

usage: python decode.py official.log [ours.log]
With two logs, prints each decoded stream to <log>.decoded.txt and a summary of
commands whose payloads differ (keyed by cmd/sub, last value wins).
"""
import struct
import sys

NAMES = {
    0x000: "system", 0x800: "inputs", 0x801: "effects", 0x802: "scribble", 0x803: "colours",
    0x804: "routing", 0x805: "faderAssign", 0x806: "volume", 0x808: "buttonLeds", 0x809: "channelMute",
    0x80a: "encoderPos", 0x80b: "micParams", 0x80c: "micLevel", 0x80f: "info", 0x811: "encoderMode",
    0x814: "faderDisplay", 0x816: "animation", 0x817: "mixAssign", 0x818: "monitorMix",
}


def frames(path):
    """Yields (time, cmd, sub, payload_hex) for every DCP request sent."""
    for line in open(path, encoding="utf-8", errors="replace"):
        parts = line.split()
        if len(parts) < 7 or parts[1] != "OUT":
            continue
        req = int(parts[2].split("=")[1])
        data = bytes.fromhex(parts[7]) if len(parts) > 7 else b""
        if req == 1:
            yield parts[0], -1, 0, "(protocol-2 reset)"
            continue
        if req != 2 or len(data) < 16:
            continue
        w0, w1 = struct.unpack_from("<II", data)
        cmd, sub = (w0 >> 12) & 0xFFF, w0 & 0xFFF
        n = w1 & 0xFFFF
        yield parts[0], cmd, sub, data[16:16 + n].hex().upper()


def describe(cmd, sub, payload):
    name = NAMES.get(cmd, f"0x{cmd:03x}")
    p = bytes.fromhex(payload) if payload and payload[0] != "(" else b""
    extra = ""
    if cmd in (0x801, 0x80b) and len(p) % 8 == 0:
        pairs = [struct.unpack_from("<Ii", p, i) for i in range(0, len(p), 8)]
        extra = " " + " ".join(f"{k:#x}={v}" for k, v in pairs)
    elif cmd == 0x804 and len(p) == 26:
        extra = " " + " ".join(f"{v:04x}" for v in struct.unpack("<13H", p))
    elif cmd == 0x806:
        extra = f" mix={sub >> 4} ch={sub & 0xF} vol={p[0] if p else '?'}"
    return f"{name}/{sub} [{len(p)}]{extra}" if extra else f"{name}/{sub} [{len(p)}] {payload}"


def last_by_key(path):
    state = {}
    for _, cmd, sub, payload in frames(path):
        if cmd in (0x800, 0x80c):
            continue
        if cmd in (0x801, 0x80b):
            p = bytes.fromhex(payload)
            for i in range(0, len(p) - 7, 8):
                k, v = struct.unpack_from("<Ii", p, i)
                state[(cmd, k)] = v
        else:
            state[(cmd, sub)] = payload
    return state


def write_decoded(path):
    out = path + ".decoded.txt"
    with open(out, "w", encoding="utf-8") as f:
        for t, cmd, sub, payload in frames(path):
            if cmd in (0x800, 0x80c):
                continue  # polls
            f.write(f"{t} {describe(cmd, sub, payload)}\n")
    return out


def main():
    logs = sys.argv[1:]
    for path in logs:
        print("decoded ->", write_decoded(path))
    if len(logs) == 2:
        a, b = last_by_key(logs[0]), last_by_key(logs[1])
        print(f"\n== differences (official vs ours), {len(a)} vs {len(b)} keys ==")
        for key in sorted(set(a) | set(b), key=lambda k: (k[0], k[1])):
            va, vb = a.get(key), b.get(key)
            if va != vb:
                cmd, sub = key
                label = NAMES.get(cmd, hex(cmd))
                kind = "key" if cmd in (0x801, 0x80b) else "sub"
                print(f"{label} {kind}={sub:#x}: official={va} ours={vb}")


if __name__ == "__main__":
    main()
