#!/usr/bin/env python3
"""Builds NyaFsTests/Fixtures/ntfs/ntfs_symlink.img.gz.

The image is created and populated by ntfs-3g itself, so the fixture contains
the byte layout of a real Linux tool rather than of our own writer:

  * POSIX (Interix "IntxLNK") symlinks made with `ln -s`
  * Windows IO_REPARSE_TAG_SYMLINK points (absolute, relative, long target),
    written through the `system.ntfs_reparse_data` xattr of ntfs-3g
  * a directory junction (IO_REPARSE_TAG_MOUNT_POINT)
  * a WSL IO_REPARSE_TAG_LX_SYMLINK

Run inside Linux (or WSL) with ntfs-3g, mkfs.ntfs, ntfsfix installed:

    python3 tools/make_ntfs_symlink_fixture.py /tmp/ntfs_symlink
"""

import gzip
import os
import shutil
import struct
import subprocess
import sys

IMAGE = "ntfs_symlink.img"
SIZE = "32M"
LABEL = "NTFSLINK"

REPARSE_TAG_MOUNT_POINT = 0xA0000003
REPARSE_TAG_SYMLINK = 0xA000000C
REPARSE_TAG_LX_SYMLINK = 0xA000001D


def symlink_value(substitute: str, print_name: str, relative: bool = False) -> bytes:
    sub = substitute.encode("utf-16-le")
    prn = print_name.encode("utf-16-le")
    data = struct.pack("<HHHHI", 0, len(sub), len(sub), len(prn), 1 if relative else 0)
    data += sub + prn
    return struct.pack("<IHH", REPARSE_TAG_SYMLINK, len(data), 0) + data


def mount_point_value(substitute: str, print_name: str) -> bytes:
    sub = substitute.encode("utf-16-le")
    prn = print_name.encode("utf-16-le")
    data = struct.pack("<HHHH", 0, len(sub), len(sub), len(prn))
    data += sub + prn
    return struct.pack("<IHH", REPARSE_TAG_MOUNT_POINT, len(data), 0) + data


def lx_value(target: str) -> bytes:
    utf8 = target.encode("utf-8")
    return struct.pack("<IHHI", REPARSE_TAG_LX_SYMLINK, 4 + len(utf8), 0, 2) + utf8


def run(*args):
    subprocess.run(args, check=True)


def main():
    work = sys.argv[1] if len(sys.argv) > 1 else "/tmp/ntfs_symlink"
    shutil.rmtree(work, ignore_errors=True)
    os.makedirs(work)
    image = os.path.join(work, IMAGE)
    mnt = os.path.join(work, "mnt")

    with open(image, "wb") as f:
        f.truncate(32 << 20)
    run("mkfs.ntfs", "-F", "-Q", "-L", LABEL, image)
    os.makedirs(mnt)
    run("ntfs-3g", image, mnt)

    def p(*parts):
        return os.path.join(mnt, *parts)

    with open(p("target.txt"), "wb") as f:
        f.write(b"target file payload")
    with open(p("big.bin"), "wb") as f:
        f.write(bytes((i * 37 + 11) & 0xFF for i in range(100000)))
    os.makedirs(p("target_dir"))
    with open(p("target_dir", "inner.txt"), "wb") as f:
        f.write(b"inner payload")

    # POSIX symlinks (Interix block written by ntfs-3g itself).
    os.symlink("/target.txt", p("abs_link"))
    os.symlink("target.txt", p("rel_link"))
    os.symlink("/target_dir", p("dir_link"))
    os.symlink("../x/y", p("rel_deep"))
    os.symlink("/" + "u" * 4000, p("long_link"))

    # Windows reparse points through the ntfs-3g xattr interface. The placeholder
    # file is empty: the link is defined by $REPARSE_POINT alone.
    for name in ("win_abs", "win_rel", "win_long", "lx_link"):
        open(p(name), "wb").close()

    os.setxattr(p("win_abs"), "system.ntfs_reparse_data",
                symlink_value("\\??\\C:\\target.txt", "/target.txt"))
    os.setxattr(p("win_rel"), "system.ntfs_reparse_data",
                symlink_value("target.txt", "target.txt", relative=True))
    os.setxattr(p("win_long"), "system.ntfs_reparse_data",
                symlink_value("\\??\\C:\\" + "w" * 4000, "/" + "w" * 4000))
    os.setxattr(p("lx_link"), "system.ntfs_reparse_data", lx_value("/target_dir"))

    os.makedirs(p("junction"))
    os.setxattr(p("junction"), "system.ntfs_reparse_data",
                mount_point_value("\\??\\C:\\target_dir", "C:\\target_dir"))
    os.makedirs(p("win_dir"))
    os.setxattr(p("win_dir"), "system.ntfs_reparse_data",
                symlink_value("\\??\\C:\\target_dir", "/target_dir"))
    os.makedirs(p("win_rel_dir"))
    os.setxattr(p("win_rel_dir"), "system.ntfs_reparse_data",
                symlink_value("target_dir", "target_dir", relative=True))

    run("umount", mnt)
    run("ntfsfix", "-n", image)

    def gzip_to(src, dst):
        with open(src, "rb") as s, gzip.open(dst, "wb") as d:
            shutil.copyfileobj(s, d)
        print("wrote", dst, os.path.getsize(dst), "bytes")

    gzip_to(image, image + ".gz")

    # Second variant: mount it read-write and let ntfs-3g create POSIX symlinks
    # itself (this also fragments $MFT, which exercises the runlist reader).
    run("ntfs-3g", image, mnt)
    os.symlink("/target.txt", p("rw_abs"))
    os.symlink("target.txt", p("rw_rel"))
    os.symlink("/target_dir", p("rw_dir"))
    os.symlink("../../a/b", p("rw_deep"))
    with open(p("extra.txt"), "wb") as f:
        f.write(b"extra\n")
    run("umount", mnt)
    run("ntfsfix", "-n", image)
    gzip_to(image, image + ".rw.gz")


if __name__ == "__main__":
    main()
