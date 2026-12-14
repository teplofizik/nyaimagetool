#!/usr/bin/env python3
"""Builds NyaFsTests/Fixtures/ntfs/ntfs_compressed.img.gz.

The image is created and populated by ntfs-3g itself (mkntfs + ntfs-3g mount
with the `compression` option in a directory marked FILE_ATTRIBUTE_COMPRESSED
through the system.ntfs_attrib xattr).  This makes the fixture an independent
reference for the MS-XCA LZNT1 compressed-attribute layout, not output of our
own code.

Files (all in /cdir unless noted):
  rep20k.bin     20 KiB repetitive text (partial compression unit)
  rep64k.bin     64 KiB repetitive text (exactly one compression unit)
  rep130k.bin    130 KiB repetitive text (crosses compression units)
  random200k.bin 200 KiB SHA-256-stream data (incompressible units stored raw)
  mixed.bin      192 KiB: repetitive unit, raw unit, repetitive unit
  chunkmix.bin   64 KiB repetitive with one 4096-byte raw chunk (tests an
                 uncompressed 0x3FFF LZNT1 sub-block inside compressed data)
  sparse.bin     20 KiB data then a 200 KiB sparse/zero tail (compressed attr)
  zeros200k.bin  200 KiB of zeroes (all sparse compression units)
  empty.bin      zero-length file
  small.txt      33-byte resident file in a compressed directory
  sub/nested.bin 70 KiB repetitive text in a nested (inherited compressed) dir
  link           POSIX symlink to rep20k.bin
  hard.bin       hard link to rep20k.bin

The script then unmounts, runs `ntfsfix -n`, mounts the image read-only with
ntfs-3g and verifies the SHA-256 of every file read back by ntfs-3g against
the expected data before writing the .img.gz.

Run inside Linux (or WSL) with ntfs-3g, mkfs.ntfs and ntfsfix installed:

    python3 tools/make_ntfs_compressed_fixture.py /tmp/ntfs_compressed \
        NyaFsTests/Fixtures/ntfs/ntfs_compressed.img.gz
"""

import gzip
import hashlib
import os
import shutil
import struct
import subprocess
import sys

IMAGE = "ntfs_compressed.img"
SIZE = 64 << 20
LABEL = "NTFSCOMP"
REPEAT_UNIT = (
    b"The quick brown fox jumps over the lazy dog 0123456789. "
    b"NyaFs NTFS LZNT1 compression fixture.\n"
)


def raw_data(seed: str, length: int) -> bytes:
    """Deterministic incompressible (SHA-256 stream) bytes; mirrored in C#."""
    out = bytearray()
    i = 0
    while len(out) < length:
        out += hashlib.sha256(f"{seed}:{i}".encode("ascii")).digest()
        i += 1
    return bytes(out[:length])


def repeat_data(length: int) -> bytes:
    return (REPEAT_UNIT * ((length // len(REPEAT_UNIT)) + 1))[:length]


def run(*args):
    subprocess.run(args, check=True)


def expected_files():
    files = {
        "rep20k.bin": repeat_data(20 * 1024),
        "rep64k.bin": repeat_data(64 * 1024),
        "rep130k.bin": repeat_data(130 * 1024),
        "random200k.bin": raw_data("raw", 200 * 1024),
        "mixed.bin": repeat_data(64 * 1024) + raw_data("mix", 64 * 1024) + repeat_data(64 * 1024),
        "sparse.bin": repeat_data(20 * 1024) + bytes(200 * 1024 - 20 * 1024),
        "zeros200k.bin": bytes(200 * 1024),
        "empty.bin": b"",
        "small.txt": b"small resident payload " + b"x" * 10,
        "sub/nested.bin": repeat_data(70 * 1024),
    }
    chunk = bytearray(repeat_data(64 * 1024))
    chunk[16384:16384 + 4096] = raw_data("chunk", 4096)
    files["chunkmix.bin"] = bytes(chunk)
    return files


def main():
    work = sys.argv[1] if len(sys.argv) > 1 else "/tmp/ntfs_compressed"
    out = sys.argv[2] if len(sys.argv) > 2 else os.path.join(work, "ntfs_compressed.img.gz")

    files = expected_files()
    shutil.rmtree(work, ignore_errors=True)
    os.makedirs(work)
    image = os.path.join(work, IMAGE)
    mnt = os.path.join(work, "mnt")

    with open(image, "wb") as f:
        f.truncate(SIZE)
    run("mkfs.ntfs", "-F", "-Q", "-L", LABEL, image)
    os.makedirs(mnt)
    run("ntfs-3g", image, mnt)

    cdir = os.path.join(mnt, "cdir")
    os.makedirs(cdir)
    # FILE_ATTRIBUTE_COMPRESSED (0x800), LE u32 via ntfs-3g xattr.
    os.setxattr(cdir, "system.ntfs_attrib", struct.pack("<I", 0x800))

    for rel, data in files.items():
        path = os.path.join(cdir, rel)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "wb") as f:
            f.write(data)

    # Sparse tail: write the head, then extend with a hole (zeros via compression
    # or sparse run depending on what ntfs-3g decides).
    with open(os.path.join(cdir, "sparse.bin"), "wb") as f:
        f.write(files["sparse.bin"][:20 * 1024])
        f.truncate(len(files["sparse.bin"]))

    os.symlink("rep20k.bin", os.path.join(cdir, "link"))
    os.link(os.path.join(cdir, "rep20k.bin"), os.path.join(cdir, "hard.bin"))

    run("umount", mnt)
    run("ntfsfix", "-n", image)

    # Independent readback oracle: mount read-only and verify every file is
    # decompressed by ntfs-3g itself to the expected bytes.
    os.makedirs(mnt, exist_ok=True)
    run("ntfs-3g", "-o", "ro", image, mnt)
    try:
        check = dict(files)
        check["hard.bin"] = files["rep20k.bin"]
        for rel, data in sorted(check.items()):
            path = os.path.join(mnt, "cdir", rel)
            with open(path, "rb") as f:
                got = f.read()
            if got != data:
                raise SystemExit(
                    f"ntfs-3g readback mismatch for {rel}: {len(got)} bytes, "
                    f"sha256 {hashlib.sha256(got).hexdigest()}")
            print(f"ok {rel} {len(data)} {hashlib.sha256(data).hexdigest()}")
        with open(os.path.join(mnt, "cdir", "link"), "rb") as f:
            link = f.read()
        if link != files["rep20k.bin"]:
            raise SystemExit("ntfs-3g symlink readback mismatch")
    finally:
        run("umount", mnt)

    os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
    with open(image, "rb") as s, open(out, "wb") as raw:
        with gzip.GzipFile(filename="", mode="wb", fileobj=raw, mtime=0) as d:
            shutil.copyfileobj(s, d)
    print("wrote", out, os.path.getsize(out), "bytes")


if __name__ == "__main__":
    main()
