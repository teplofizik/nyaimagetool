#!/usr/bin/env python3
"""Create small Acorn DFS .ssd/.dsd images from the BeebWiki catalogue layout."""

import os
import sys

SECTOR = 256
SECTORS_PER_TRACK = 10
DIR_CHARS = "$ABCDEFGHIJKLMNOPQRSTUVWXYZ"


class File:
    def __init__(self, name, directory, data, load=0x3FFFF, ex=0x3FFFF, locked=False):
        self.name = name
        self.directory = directory
        self.data = data
        self.load = load
        self.exe = ex
        self.locked = locked


def pad_name(name):
    raw = name.encode("ascii")
    assert 1 <= len(raw) <= 7, name
    return raw.ljust(7, b" ")


def build_side(files, title, tracks):
    total = tracks * SECTORS_PER_TRACK
    sectors = [bytes(SECTOR) for _ in range(total)]

    s0 = bytearray(SECTOR)
    s1 = bytearray(SECTOR)

    title_raw = title.encode("ascii")
    assert len(title_raw) <= 12
    title_raw = title_raw.ljust(12, b"\x00")
    s0[0:8] = title_raw[0:8]
    s1[0:4] = title_raw[8:12]
    s1[4] = 0  # cycle
    sectors[0] = bytes(s0)
    sectors[1] = bytes(s1)

    next_free = total - 1
    placed = []
    for f in files:
        needed = (len(f.data) + SECTOR - 1) // SECTOR
        if len(f.data) == 0:
            start = 2
        else:
            start = next_free - needed + 1
            next_free = start - 1
        assert start > 1, f.name
        placed.append((start, f))

    s0 = bytearray(sectors[0])
    s1 = bytearray(sectors[1])
    s1[5] = 8 * len(placed)
    s1[6] = ((total >> 8) & 0x03)
    s1[7] = total & 0xFF

    for i, (start, f) in enumerate(placed):
        o = 8 + 8 * i
        s0[o:o + 7] = pad_name(f.name)
        s0[o + 7] = (ord(f.directory) & 0x7F) | (0x80 if f.locked else 0)

        length = len(f.data)
        s1[o] = f.load & 0xFF
        s1[o + 1] = (f.load >> 8) & 0xFF
        s1[o + 2] = f.exe & 0xFF
        s1[o + 3] = (f.exe >> 8) & 0xFF
        s1[o + 4] = length & 0xFF
        s1[o + 5] = (length >> 8) & 0xFF
        s1[o + 6] = (((f.load >> 16) & 3) << 2) | (((length >> 16) & 3) << 4) | \
                    (((f.exe >> 16) & 3) << 6) | ((start >> 8) & 3)
        s1[o + 7] = start & 0xFF

        for j in range((len(f.data) + SECTOR - 1) // SECTOR):
            chunk = f.data[j * SECTOR:(j + 1) * SECTOR]
            sectors[start + j] = chunk.ljust(SECTOR, b"\x00")

    sectors[0] = bytes(s0)
    sectors[1] = bytes(s1)
    return sectors


def write_ssd(path, files, title, tracks):
    sectors = build_side(files, title, tracks)
    with open(path, "wb") as f:
        for s in sectors:
            f.write(s)


def write_dsd(path, side_files, titles, tracks):
    sides = [build_side(side_files[i], titles[i], tracks) for i in range(2)]
    with open(path, "wb") as f:
        for track in range(tracks):
            for side in range(2):
                for r in range(SECTORS_PER_TRACK):
                    f.write(sides[side][track * SECTORS_PER_TRACK + r])


def main():
    out = sys.argv[1] if len(sys.argv) > 1 else "."
    os.makedirs(out, exist_ok=True)

    pattern = bytes((i * 7) & 0xFF for i in range(3000))
    write_ssd(os.path.join(out, "dfs-test.ssd"), [
        File("HELLO", "$", b"HELLO FROM ACORN DFS\n"),
        File("DATA", "$", pattern, load=0x1900, ex=0x8023, locked=True),
        File("!BOOT", "$", b"*EXEC HELLO\n"),
        File("NOTES", "A", b"Directory A notes, 100 bytes total.\n" * 3),
        File("EMPTY", "A", b""),
    ], "NYAFS DFS", 80)

    write_dsd(os.path.join(out, "dfs-test.dsd"), [
        [File("ZERO", "$", b"SIDE ZERO\n")],
        [File("ONE", "$", b"SIDE ONE\n")],
    ], ["SIDE ZERO", "SIDE ONE"], 40)


if __name__ == "__main__":
    main()
