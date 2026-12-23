#!/usr/bin/env python3
"""Regenerates NyaFsTests/Fixtures/btrfs/btrfs-logtree-dirty.img.gz.

Run inside Linux (WSL Ubuntu) as root (loop mount + btrfs kernel support):

    python3 tools/make_btrfs_logtree_fixture.py

The script creates a clean 128 MiB Btrfs image, mounts it, then performs
fsync-only changes (modify/append/truncate/delete/rename, new files and
directories, symlink, xattr, regular/inline extents) and copies the backing
file while still mounted. The copy has superblock log_root != 0 and is used as
the tree-log replay fixture; the original is unmounted cleanly.

NYABTRFS_LOG_GZ selects the output path (default under /mnt/f/NYAFS/temp).
"""
import gzip
import os
import shutil
import struct
import subprocess

D = '/root/btrfs_log_dirty'
OUT = os.environ.get('NYABTRFS_LOG_GZ',
                     '/mnt/f/NYAFS/temp/btrfs/btrfs-logtree-dirty.img.gz')


def run(*args):
    subprocess.run(args, check=True)


def fsync_path(path, is_dir=False):
    flags = os.O_RDONLY | (os.O_DIRECTORY if is_dir else 0)
    fd = os.open(path, flags)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def pattern(seed, length):
    return bytes(((i * 37 + seed) & 0xFF) for i in range(length))


def main():
    shutil.rmtree(D, ignore_errors=True)
    mnt = os.path.join(D, 'mnt')
    os.makedirs(mnt)
    img = os.path.join(D, 'dirty.img')
    with open(img, 'wb') as f:
        f.truncate(128 * 1024 * 1024)
    run('mkfs.btrfs', '-q', '-f', img)

    # Committed base tree.
    run('mount', '-o', 'loop', img, mnt)
    try:
        with open(os.path.join(mnt, 'keep.txt'), 'wb') as f:
            f.write(b'keep-old')
        with open(os.path.join(mnt, 'modify.txt'), 'wb') as f:
            f.write(b'modify-old')
        with open(os.path.join(mnt, 'delete.txt'), 'wb') as f:
            f.write(b'delete-me')
        with open(os.path.join(mnt, 'rename.txt'), 'wb') as f:
            f.write(b'rename-me')
        with open(os.path.join(mnt, 'trunc.txt'), 'wb') as f:
            f.write(b'0123456789' * 100)
        with open(os.path.join(mnt, 'big.bin'), 'wb') as f:
            f.write(pattern(3, 20000))
        with open(os.path.join(mnt, 'truncbig.bin'), 'wb') as f:
            f.write(pattern(5, 20000))
        with open(os.path.join(mnt, 'xattr_remove.txt'), 'wb') as f:
            f.write(b'xattr')
        os.setxattr(os.path.join(mnt, 'xattr_remove.txt'), b'user.old', b'oldval')
        os.mkdir(os.path.join(mnt, 'dir1'))
        with open(os.path.join(mnt, 'dir1', 'child.txt'), 'wb') as f:
            f.write(b'child-old')
        os.mkdir(os.path.join(mnt, 'dirA'))
        with open(os.path.join(mnt, 'dirA', 'large_inside.bin'), 'wb') as f:
            f.write(pattern(9, 16000))
        os.sync()
    finally:
        run('umount', mnt)

    # Dirty session: only fsync/committed tree-log changes, no unmount before copy.
    run('mount', '-o', 'loop', img, mnt)
    try:
        with open(os.path.join(mnt, 'modify.txt'), 'r+b') as f:
            f.write(b'MODIFY-NEW')
            f.flush()
            os.fsync(f.fileno())
        with open(os.path.join(mnt, 'new.txt'), 'wb') as f:
            f.write(b'brand new file')
            f.flush()
            os.fsync(f.fileno())
        fsync_path(mnt, True)
        os.mkdir(os.path.join(mnt, 'newdir'))
        with open(os.path.join(mnt, 'newdir', 'inside.txt'), 'wb') as f:
            f.write(b'inside newdir')
            f.flush()
            os.fsync(f.fileno())
        fsync_path(os.path.join(mnt, 'newdir'), True)
        fsync_path(mnt, True)
        os.unlink(os.path.join(mnt, 'delete.txt'))
        fsync_path(mnt, True)
        os.rename(os.path.join(mnt, 'rename.txt'), os.path.join(mnt, 'renamed.txt'))
        fsync_path(mnt, True)
        with open(os.path.join(mnt, 'trunc.txt'), 'r+b') as f:
            f.truncate(50)
            f.flush()
            os.fsync(f.fileno())
        os.setxattr(os.path.join(mnt, 'keep.txt'), b'user.test', b'xval')
        fsync_path(os.path.join(mnt, 'keep.txt'))
        os.symlink('keep.txt', os.path.join(mnt, 'sym'))
        fsync_path(mnt, True)
        with open(os.path.join(mnt, 'big.bin'), 'r+b') as f:
            f.seek(0, os.SEEK_END)
            f.write(b'+APPEND-DATA+')
            f.flush()
            os.fsync(f.fileno())
        with open(os.path.join(mnt, 'large_new.bin'), 'wb') as f:
            f.write(pattern(11, 9000))
            f.flush()
            os.fsync(f.fileno())
        fsync_path(mnt, True)
        with open(os.path.join(mnt, 'truncbig.bin'), 'r+b') as f:
            f.truncate(5000)
            f.flush()
            os.fsync(f.fileno())
        os.rename(os.path.join(mnt, 'dirA'), os.path.join(mnt, 'dirB'))
        fsync_path(mnt, True)
        with open(os.path.join(mnt, 'dirB', 'added.txt'), 'wb') as f:
            f.write(b'added in dirB')
            f.flush()
            os.fsync(f.fileno())
        fsync_path(os.path.join(mnt, 'dirB'), True)
        fsync_path(mnt, True)
        snap = os.path.join(D, 'dirty_snap.img')
        shutil.copyfile(img, snap)
    finally:
        run('umount', mnt)

    with open(snap, 'rb') as f:
        f.seek(0x10000)
        sb = f.read(4096)
    log_root = struct.unpack_from('<Q', sb, 0x60)[0]
    if log_root == 0:
        raise RuntimeError('snapshot has log_root == 0; dirty tree log was not captured')
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(snap, 'rb') as f:
        with gzip.open(OUT, 'wb', compresslevel=9) as gz:
            shutil.copyfileobj(f, gz)
    print('log_root', hex(log_root), 'written', OUT, os.path.getsize(OUT))


if __name__ == '__main__':
    main()
