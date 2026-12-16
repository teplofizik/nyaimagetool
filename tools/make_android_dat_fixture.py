#!/usr/bin/env python3
"""Generate Android block-OTA (`*.new.dat.br` + `*.transfer.list`) fixtures.

The transfer list is v4 (block size 4096, end-exclusive ranges). The target
image is the existing ext4 default-profile fixture; data is grouped into 1024
block chunks, non-zero ranges become `new` commands, zero ranges become `zero`
commands (and the final all-zero tail uses `erase`).
"""
import gzip
import os
import struct

try:
    import brotli
except ImportError:
    brotli = None

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXT4_FIXTURE = os.path.join(ROOT, "NyaFsTests", "Fixtures", "ext4", "ext4-default.img.gz")
OUT_DIR = os.path.join(ROOT, "NyaFsTests", "Fixtures", "androiddat")
BLOCK = 4096
CHUNK_BLOCKS = 1024


def raw_ranges(ranges):
    data = []
    for begin, end in ranges:
        data.extend((begin, end))
    return str(len(data)) + "," + ",".join(str(x) for x in data)


def main():
    if brotli is None:
        raise SystemExit("Python 'brotli' package is required")

    os.makedirs(OUT_DIR, exist_ok=True)
    with gzip.open(EXT4_FIXTURE, "rb") as f:
        image = f.read()
    if len(image) % BLOCK:
        raise SystemExit("ext4 fixture is not block aligned")
    total_blocks = len(image) // BLOCK

    commands = []
    new_data = bytearray()
    new_blocks = 0
    zero_blocks = 0
    erase_blocks = 0

    for chunk_start in range(0, total_blocks, CHUNK_BLOCKS):
        chunk_end = min(total_blocks, chunk_start + CHUNK_BLOCKS)
        nonzero = []
        zero = []
        for block in range(chunk_start, chunk_end):
            raw = image[block * BLOCK:(block + 1) * BLOCK]
            if any(raw):
                nonzero.append(block)
            else:
                zero.append(block)

        def blocks_to_ranges(blocks):
            out = []
            for b in blocks:
                if out and out[-1][1] == b:
                    out[-1] = (out[-1][0], b + 1)
                else:
                    out.append((b, b + 1))
            return out

        nz_ranges = blocks_to_ranges(nonzero)
        z_ranges = blocks_to_ranges(zero)
        if nz_ranges:
            commands.append("new " + raw_ranges(nz_ranges))
            for b in nonzero:
                new_data.extend(image[b * BLOCK:(b + 1) * BLOCK])
            new_blocks += len(nonzero)
        if z_ranges:
            last_chunk = chunk_end == total_blocks
            if last_chunk and (chunk_start > 0):
                commands.append("erase " + raw_ranges(z_ranges))
                erase_blocks += len(zero)
            else:
                commands.append("zero " + raw_ranges(z_ranges))
                zero_blocks += len(zero)

    header = [
        "4",
        str(new_blocks + zero_blocks + erase_blocks),
        "0",
        "0",
    ]
    transfer = "\n".join(header + commands) + "\n"
    with open(os.path.join(OUT_DIR, "system.transfer.list"), "w", encoding="ascii", newline="\n") as f:
        f.write(transfer)

    compressed = brotli.compress(bytes(new_data), quality=5)
    with gzip.open(os.path.join(OUT_DIR, "system.new.dat.br.gz"), "wb", compresslevel=9) as f:
        f.write(compressed)

    print("system.transfer.list:", len(transfer), "bytes,",
          len(commands), "commands")
    print("image:", len(image), "bytes,", total_blocks, "blocks")
    print("new blocks:", new_blocks, "zero:", zero_blocks, "erase:", erase_blocks)
    print("new.dat:", len(new_data), "bytes; new.dat.br:", len(compressed), "bytes;",
          "gz:", os.path.getsize(os.path.join(OUT_DIR, "system.new.dat.br.gz")))


if __name__ == "__main__":
    main()
