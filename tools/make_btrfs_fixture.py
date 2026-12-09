#!/usr/bin/env python3
"""Builds the Btrfs test fixtures with mkfs.btrfs + loop mounts.

Run inside Linux (WSL Ubuntu) as root:

    python3 tools/make_btrfs_fixture.py

NYABTRFS_BASE selects the output directory (default /mnt/f/NYAFS/temp/btrfs);
the source/restore/mount scratch dirs live under /root because DrvFs does not
support device nodes.
"""
import hashlib
import json
import os
import random
import shutil
import stat
import subprocess
import sys

BASE = os.environ.get('NYABTRFS_BASE', '/mnt/f/NYAFS/temp/btrfs')
FIX = '/root/btrfs_fix'
OUT = os.path.join(BASE, 'fix')
SRC = '/root/btrfs_src'
MNT = '/root/btrfs_mnt'
OUT_FIX = '/mnt/f/NYAFS/../NYAFS/temp/btrfs/fix'  # same place


def run(*args, **kwargs):
    r = subprocess.run(args, capture_output=True, text=True, **kwargs)
    if r.returncode != 0:
        raise RuntimeError('%s failed: %s %s' % (' '.join(args), r.stdout, r.stderr))
    return r.stdout


def rnd(seed, n):
    return random.Random(seed).randbytes(n) if hasattr(random.Random(seed), 'randbytes') else bytes(
        random.Random(seed).getrandbits(8) for _ in range(n))


def write(path, data, mode=None):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'wb') as f:
        f.write(data)
    if mode is not None:
        os.chmod(path, mode)


def build_basic_source():
    root = os.path.join(SRC, 'basic')
    shutil.rmtree(root, ignore_errors=True)
    os.makedirs(root)
    write(os.path.join(root, 'hello.txt'), b'hello btrfs\n')
    write(os.path.join(root, 'empty.txt'), b'')
    write(os.path.join(root, 'sub', 'data.bin'),
          bytes(((i * 31 + 13) & 0xFF) for i in range(3000)))
    write(os.path.join(root, 'big.bin'), rnd(1234, 1_500_000))
    write(os.path.join(root, 'deep', 'a', 'b', 'c', 'd', 'deep.txt'), b'deep')
    for i in range(500):
        write(os.path.join(root, 'many', 'f%04d' % i), bytes([i & 0xFF]))
    write(os.path.join(root, 'n' * 250 + '.txt'), b'long name')
    write(os.path.join(root, 'тест.txt'), 'привет btrfs'.encode('utf-8'))
    write(os.path.join(root, 'ro.txt'), b'read only', 0o444)
    os.symlink('hello.txt', os.path.join(root, 'link'))
    os.link(os.path.join(root, 'hello.txt'), os.path.join(root, 'hard.txt'))
    # Sparse file: 1 MiB hole, 4 KiB data, 2 MiB hole.
    sparse = os.path.join(root, 'sparse.bin')
    with open(sparse, 'wb') as f:
        f.truncate(3 * 1024 * 1024 + 4096)
        f.seek(1024 * 1024)
        f.write(rnd(99, 4096))
    os.mknod(os.path.join(root, 'chardev'), stat.S_IFCHR | 0o644, os.makedev(1, 3))
    write(os.path.join(root, 'vol1', 'inside.txt'), b'subvol inside')
    return root


def build_mixed_source():
    root = os.path.join(SRC, 'mixed')
    shutil.rmtree(root, ignore_errors=True)
    os.makedirs(root)
    text = (b'abcdefghij' * 26215)[:262144]
    write(os.path.join(root, 'zlib.txt'), text)
    write(os.path.join(root, 'lzo.txt'), b'0123456789' * 26215 + b'0123')
    write(os.path.join(root, 'zstd.txt'), b'zyxwvutsrq' * 26215 + b'zyxw')
    write(os.path.join(root, 'plain.bin'), rnd(777, 200_000))
    write(os.path.join(root, 'small.txt'), b'small file')
    write(os.path.join(root, 'dir', 'one.txt'), b'one')
    write(os.path.join(root, 'dir', 'two.txt'), b'two')
    write(os.path.join(root, 'big2.bin'), rnd(888, 300_000))
    os.symlink('small.txt', os.path.join(root, 'link'))
    write(os.path.join(root, 'empty.txt'), b'')
    return root


def mount(img, opts):
    mnt = MNT
    os.makedirs(mnt, exist_ok=True)
    subprocess.run(['umount', mnt], capture_output=True)
    run('mount', '-o', 'loop,' + opts, img, mnt)
    return mnt


def umount(mnt):
    run('umount', mnt)


def make_image(img, size, mkopts):
    if os.path.exists(img):
        os.remove(img)
    with open(img, 'wb') as f:
        f.truncate(size)
    run('mkfs.btrfs', '-f', '-q', *mkopts, img)


def cp_tree(src, dst):
    run('cp', '-a', src + '/.', dst + '/')


def manifest(root, extra_links=None):
    entries = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames.sort()
        for name in list(dirnames):
            p = os.path.join(dirpath, name)
            st = os.lstat(p)
            entries.append(entry(p, root, st))
        dirnames.sort()
        for name in sorted(filenames):
            p = os.path.join(dirpath, name)
            st = os.lstat(p)
            entries.append(entry(p, root, st))
    entries.sort(key=lambda e: e['path'])
    return entries


def entry(p, root, st):
    rel = os.path.relpath(p, root).replace(os.sep, '/')
    e = {'path': '/' + rel, 'mode': stat.S_IMODE(st.st_mode)}
    if stat.S_ISDIR(st.st_mode):
        e['type'] = 'dir'
        e['size'] = 0
    elif stat.S_ISLNK(st.st_mode):
        e['type'] = 'link'
        e['target'] = os.readlink(p)
        e['size'] = 0
    elif stat.S_ISCHR(st.st_mode):
        e['type'] = 'char'
        e['major'] = os.major(st.st_rdev)
        e['minor'] = os.minor(st.st_rdev)
        e['size'] = 0
    else:
        e['type'] = 'file'
        with open(p, 'rb') as f:
            data = f.read()
        e['size'] = len(data)
        e['sha256'] = hashlib.sha256(data).hexdigest()
    return e


def oracle(img, src):
    restored = '/root/btrfs_restored'
    shutil.rmtree(restored, ignore_errors=True)
    os.makedirs(restored)
    run('btrfs', 'restore', '-i', img, restored)
    expected = {e['path']: e for e in manifest(src)}
    actual = {e['path']: e for e in manifest(restored)}
    problems = []
    for path, e in expected.items():
        a = actual.get(path)
        if a is None:
            problems.append('missing ' + path)
            continue
        if e['type'] != a['type']:
            problems.append('type %s %s != %s' % (path, e['type'], a['type']))
        elif e['type'] == 'file' and (e['sha256'] != a['sha256'] or e['size'] != a['size']):
            problems.append('content ' + path)
        elif e['type'] == 'link' and e['target'] != a['target']:
            problems.append('target ' + path)
    return problems


def main():
    os.makedirs(FIX, exist_ok=True)
    basic_src = build_basic_source()
    mixed_src = build_mixed_source()

    basic_img = os.path.join(FIX, 'btrfs-basic.img')
    make_image(basic_img, 128 * 1024 * 1024, ['-n', '16384', '-s', '4096'])
    mnt = mount(basic_img, '')
    # Copy everything except vol1, then create vol1 as a real subvolume.
    for name in sorted(os.listdir(basic_src)):
        if name == 'vol1':
            continue
        run('cp', '-a', os.path.join(basic_src, name), mnt + '/')
    run('btrfs', 'subvolume', 'create', os.path.join(mnt, 'vol1'))
    cp_tree(os.path.join(basic_src, 'vol1'), os.path.join(mnt, 'vol1'))
    run('cp', '--reflink=always', os.path.join(mnt, 'big.bin'), os.path.join(mnt, 'clone.bin'))
    run('btrfs', 'subvolume', 'snapshot', os.path.join(mnt, 'vol1'), os.path.join(mnt, 'snap1'))
    umount(mnt)

    mixed_img = os.path.join(FIX, 'btrfs-mixed.img')
    make_image(mixed_img, 32 * 1024 * 1024, ['-M', '-n', '4096', '-s', '4096'])
    mnt = mount(mixed_img, 'compress-force=zlib')
    cp_tree(mixed_src, mnt)
    umount(mnt)
    mnt = mount(mixed_img, 'compress-force=lzo')
    with open(os.path.join(mixed_src, 'lzo.txt'), 'rb') as f:
        data = f.read()
    with open(os.path.join(mnt, 'lzo.txt'), 'wb') as f:
        f.write(data)
    umount(mnt)
    mnt = mount(mixed_img, 'compress-force=zstd')
    with open(os.path.join(mnt, 'zstd.txt'), 'wb') as f:
        f.write(b'zyxwvutsrq' * 26215 + b'zyxw')
    umount(mnt)

    for img in (basic_img, mixed_img):
        run('btrfs', 'check', '--readonly', img)

    problems = oracle(basic_img, basic_src)
    print('basic oracle problems:', problems[:10], 'total', len(problems))

    entries = manifest(basic_src)
    bypath = {e['path']: e for e in entries}
    inside = bypath['/vol1/inside.txt']
    big = bypath['/big.bin']
    entries.append({'path': '/snap1', 'type': 'dir', 'mode': 0o755, 'size': 0})
    entries.append(dict(inside, path='/snap1/inside.txt'))
    entries.append(dict(big, path='/clone.bin'))
    entries.sort(key=lambda e: e['path'])

    doc = {
        'basic': {'image': 'btrfs-basic.img', 'entries': entries},
        'mixed': {'image': 'btrfs-mixed.img', 'entries': manifest(mixed_src)},
    }
    with open(os.path.join(FIX, 'manifest.json'), 'w') as f:
        json.dump(doc, f, indent=1, ensure_ascii=False)

    os.makedirs(OUT, exist_ok=True)
    for img in (basic_img, mixed_img):
        run('gzip', '-9', '-f', '-k', img)
        print(img, os.path.getsize(img), 'gz', os.path.getsize(img + '.gz'))
        shutil.copy2(img + '.gz', OUT)
    shutil.copy2(os.path.join(FIX, 'manifest.json'), OUT)
    shutil.copy2(basic_img, OUT)
    shutil.copy2(mixed_img, OUT)
    print('fixtures copied to', OUT)


if __name__ == '__main__':
    main()
