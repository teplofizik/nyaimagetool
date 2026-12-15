#!/usr/bin/env python3
"""Text extraction helper for D-Link/BDCOM "BDCO" firmware payloads.

The BDCO payload is a vendor-compressed image whose codec is not reversed yet.
It does keep literals raw, so readable strings survive, but they are broken up
by short binary inserts. This tool extracts runs of printable text, tolerating
1-3 byte gaps, together with their offsets in the payload.

Usage:
    python bdco_strings.py di2630.bin
    python bdco_strings.py di2630.bin --min 8 --gap 3 --out strings.txt
"""

import argparse
import re
import sys


def parse_header(data):
    if data[:4] != b"BDCO":
        raise SystemExit("not a BDCO image")
    payload_size = int.from_bytes(data[0x10:0x14], "big")
    header_size = int.from_bytes(data[0x14:0x18], "big")
    if header_size < 0x30 or header_size + payload_size > len(data):
        raise SystemExit("inconsistent BDCO header")
    return header_size, payload_size, data[0x18:0x28].hex()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("image")
    parser.add_argument("--min", type=int, default=6, help="minimum run length")
    parser.add_argument("--gap", type=int, default=3, help="bytes tolerated inside a run")
    parser.add_argument("--out", help="write the extracted text to this file")
    args = parser.parse_args()

    sys.stdout.reconfigure(errors="replace")
    with open(args.image, "rb") as handle:
        data = handle.read()

    offset, size, digest = parse_header(data)
    payload = data[offset:offset + size]
    print(f"BDCO payload {size} bytes at 0x{offset:x}, digest {digest}")

    # A run is printable text, optionally continued after a short binary gap.
    pattern = re.compile(
        rb"[ -~]{%d,}(?:[\x00-\xff]{0,%d}[ -~]{%d,})*" % (args.min, args.gap, args.min))

    lines = []
    total = 0
    for match in pattern.finditer(payload):
        text = re.sub(rb"[^ -~]+", b" | ", match.group(0)).decode("latin1")
        lines.append(f"0x{match.start():06x}  {text}")
        total += len(match.group(0))

    print(f"{len(lines)} runs, {total} printable bytes")
    for line in lines:
        print(line)

    if args.out:
        with open(args.out, "w", encoding="utf-8") as handle:
            handle.write("\n".join(lines))
        print(f"written to {args.out}")


if __name__ == "__main__":
    main()
