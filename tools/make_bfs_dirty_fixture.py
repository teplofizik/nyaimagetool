#!/usr/bin/env python3
"""Builds NyaFsTests/Fixtures/bfs/bfs-log-dirty.img.gz from the clean
bfs_tools_sample fixture.

The clean 8 MiB BFS image (2048-byte blocks) is a real Haiku bfs_shell image.
This script adds a spec-shaped dirty journal transaction:

  * log entry 1 (starts at ring position log_size-2, wraps):
      1 run_array block + 2 data blocks:
      new data block for /myfs/hello.txt (21 bytes) and its inode block with
      the updated data_stream.size;
  * log entry 2 (ring position 1):
      1 run_array block + 1 data block:
      new data block for /myfs/dir/nested.txt (12 bytes);

Then it sets flags=DIRT and log_start/log_end accordingly. The format follows
Haiku's src/add-ons/kernel/file_systems/bfs/Journal.cpp.

Usage (from repo root):
    python3 tools/make_bfs_dirty_fixture.py
"""
import gzip
import os
import struct

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BASE = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'bfs', 'bfs_tools_sample.img.gz')
OUT = os.path.join(ROOT, 'NyaFsTests', 'Fixtures', 'bfs', 'bfs-log-dirty.img.gz')

INODE_MAGIC = 0x3BBE0AD9
SUPER_BLOCK_OFFSET = 512
SUPER_BLOCK_DIRTY = 0x44495254  # 'DIRT'
INODE_SIZE_OFFSET = 0x48 + 0x88  # data_stream.size


def find_inode(data, block_size, ag_shift, num_blocks, reserved_end, name):
    needle = name.encode()
    for blk in range(reserved_end, num_blocks):
        raw = data[blk * block_size:(blk + 1) * block_size]
        if len(raw) < block_size or struct.unpack_from('<I', raw, 0)[0] != INODE_MAGIC:
            continue
        if needle not in raw:
            continue
        ag, start, length = struct.unpack_from('<iHH', raw, 4)
        if length != 1 or ((ag << ag_shift) | start) != blk:
            continue
        size = struct.unpack_from('<q', raw, INODE_SIZE_OFFSET)[0]
        dag, dstart, dlen = struct.unpack_from('<iHH', raw, 72)
        if length == 0 or dlen == 0:
            continue
        data_blk = (dag << ag_shift) | dstart
        return blk, raw, data_blk, size
    raise RuntimeError('inode not found: ' + name)


def run_for_block(block, ag_shift):
    ag = block >> ag_shift
    start = block & ((1 << ag_shift) - 1)
    return struct.pack('<iHH', ag, start, 1)


def run_array(block_size, max_runs, runs):
    raw = bytearray(block_size)
    struct.pack_into('<ii', raw, 0, len(runs), max_runs)
    for i, run in enumerate(runs):
        raw[8 + i * 8:16 + i * 8] = run
    return bytes(raw)


def main():
    data = bytearray(gzip.open(BASE, 'rb').read())
    sb = SUPER_BLOCK_OFFSET
    block_size = struct.unpack_from('<I', data, sb + 0x28)[0]
    num_blocks = struct.unpack_from('<q', data, sb + 0x30)[0]
    ag_shift = struct.unpack_from('<i', data, sb + 0x4C)[0]
    num_ags = struct.unpack_from('<i', data, sb + 0x50)[0]
    log_ag, log_start_blk, log_size = struct.unpack_from('<iHH', data, sb + 0x58)
    log_base = (log_ag << ag_shift) | log_start_blk
    reserved_end = log_base + log_size
    bitmap_blocks = (num_blocks + block_size * 8 - 1) // (block_size * 8)
    reserved_end = max(reserved_end, bitmap_blocks + 1 + log_size)
    max_runs = min((block_size - 8) // 8, 127)

    hello_inode, hello_raw, hello_data, hello_size = find_inode(
        data, block_size, ag_shift, num_blocks, reserved_end, 'hello.txt')
    nested_inode, nested_raw, nested_data, nested_size = find_inode(
        data, block_size, ag_shift, num_blocks, reserved_end, 'nested.txt')

    new_hello = b'journal replay works\n'
    new_nested = b'SECOND DATA\n'
    assert len(new_hello) <= block_size and len(new_nested) <= block_size
    assert len(new_hello) == 21 and len(new_nested) == 12

    hello_data_block = bytearray(block_size)
    hello_data_block[:len(new_hello)] = new_hello
    nested_data_block = bytearray(block_size)
    nested_data_block[:len(new_nested)] = new_nested

    hello_inode_block = bytearray(hello_raw)
    struct.pack_into('<q', hello_inode_block, INODE_SIZE_OFFSET, len(new_hello))

    # Entry 1 at log_size-2 wraps across the end of the journal ring:
    # run_array at (N-2), hello data at (N-1), hello inode at 0 -> next pos 1.
    # Entry 2 at ring pos 1: run_array at 1, nested data at 2 -> next pos 3.
    start_pos = log_size - 2
    end_pos = 3
    entries = [
        (start_pos, [hello_data, hello_inode], [bytes(hello_data_block), bytes(hello_inode_block)], 2),
        (1, [nested_data], [bytes(nested_data_block)], 1),
    ]
    for pos, targets, blocks, count in entries:
        arr = run_array(block_size, max_runs,
                        [run_for_block(target, ag_shift) for target in targets])
        log_pos = pos
        off = (log_base + log_pos) * block_size
        data[off:off + block_size] = arr
        log_pos = (log_pos + 1) % log_size
        for blk in blocks:
            off = (log_base + log_pos) * block_size
            data[off:off + block_size] = blk
            log_pos = (log_pos + 1) % log_size

    struct.pack_into('<I', data, sb + 0x54, SUPER_BLOCK_DIRTY)
    struct.pack_into('<q', data, sb + 0x60, start_pos)
    struct.pack_into('<q', data, sb + 0x68, end_pos)

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with gzip.open(OUT, 'wb', compresslevel=9) as gz:
        gz.write(data)
    print('blocks: hello inode/data', hello_inode, hello_data,
          'nested inode/data', nested_inode, nested_data,
          'log', log_base, 'size', log_size,
          'written', OUT, os.path.getsize(OUT))


if __name__ == '__main__':
    main()
