using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using NyaFs.Filesystem.Ext2;
using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;
using FLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFsTests
{
    /// <summary>
    /// Modern ext4 writer/reader: 256-byte inodes, metadata_csum and 64bit.
    ///
    /// The checksum conventions are verified independently (crc32c re-implementation below) and,
    /// when WSL with e2fsprogs is available, against the real oracles:
    /// mke2fs / e2fsck -fn / dumpe2fs -h / tune2fs -l / debugfs / mount -o loop,ro.
    /// </summary>
    public class Ext4FeatureTests
    {
        // ---- crc32c (Castagnoli, reflected, raw update: no final xor) ----

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int B = 0; B < 8; B++)
                    C = ((C & 1) != 0) ? ((C >> 1) ^ 0x82F63B78) : (C >> 1);
                Table[I] = C;
            }
            return Table;
        }

        private static uint Crc(uint Value, byte[] Data, int Offset, int Length)
        {
            for (int I = 0; I < Length; I++)
                Value = (Value >> 8) ^ CrcTable[(Value ^ Data[Offset + I]) & 0xFF];
            return Value;
        }

        private static uint CrcLe32(uint Value, uint V) =>
            Crc(Value, new[] { (byte)V, (byte)(V >> 8), (byte)(V >> 16), (byte)(V >> 24) }, 0, 4);

        private static uint CrcLe64(uint Value, ulong V) =>
            Crc(Value, BitConverter.GetBytes(V), 0, 8);

        private static uint U16(byte[] D, long O) => (uint)(D[O] | (D[O + 1] << 8));
        private static uint U32(byte[] D, long O) => (uint)(D[O] | (D[O + 1] << 8) | (D[O + 2] << 16) | (D[O + 3] << 24));
        private static ulong U64(byte[] D, long O) => U32(D, O) | ((ulong)U32(D, O + 4) << 32);

        // ---- on-disk layout accessor ----

        private sealed class Layout
        {
            public readonly byte[] Image;
            public readonly int BlockSize;
            public readonly int InodeSize;
            public readonly int DescSize;
            public readonly uint InodesPerGroup;
            public readonly uint BlocksPerGroup;
            public readonly uint FirstDataBlock;
            public readonly uint BlocksCount;
            public readonly uint InodesCount;
            public readonly uint Compat;
            public readonly uint Incompat;
            public readonly uint RoCompat;
            public readonly uint Seed;
            public readonly long GdtOffset;

            public Layout(byte[] Image)
            {
                this.Image = Image;
                Assert.Equal(0xEF53u, U16(Image, 0x438));

                BlockSize = 1024 << (int)U32(Image, 0x418);
                InodeSize = (int)U16(Image, 0x458);
                DescSize = (int)U16(Image, 0x4FE);
                InodesPerGroup = U32(Image, 0x428);
                BlocksPerGroup = U32(Image, 0x420);
                FirstDataBlock = U32(Image, 0x414);
                BlocksCount = U32(Image, 0x404);
                InodesCount = U32(Image, 0x400);
                Compat = U32(Image, 0x45C);
                Incompat = U32(Image, 0x460);
                RoCompat = U32(Image, 0x464);
                Seed = U32(Image, 0x670);
                GdtOffset = (long)(FirstDataBlock + 1) * BlockSize;
            }

            public uint GroupCount => (BlocksCount + BlocksPerGroup - 1) / BlocksPerGroup;

            public long GroupOffset(uint Group) => GdtOffset + (long)Group * DescSize;

            public ulong BlockBitmap(uint Group) => U32(Image, GroupOffset(Group) + 0) | ((ulong)U32(Image, GroupOffset(Group) + 0x20) << 32);
            public ulong INodeBitmap(uint Group) => U32(Image, GroupOffset(Group) + 4) | ((ulong)U32(Image, GroupOffset(Group) + 0x24) << 32);
            public ulong INodeTable(uint Group) => U32(Image, GroupOffset(Group) + 8) | ((ulong)U32(Image, GroupOffset(Group) + 0x28) << 32);

            public byte[] Block(ulong Block) => Image.Skip(checked((int)(Block * (ulong)BlockSize))).Take(BlockSize).ToArray();

            public byte[] INode(uint Id)
            {
                var Group = (Id - 1) / InodesPerGroup;
                var Index = (Id - 1) % InodesPerGroup;
                var Offset = checked((int)(INodeTable(Group) * (ulong)BlockSize + Index * (ulong)InodeSize));
                return Image.Skip(Offset).Take(InodeSize).ToArray();
            }
        }

        // ---- tree/image builders ----

        private static byte[] Pattern(int Seed, int Length)
        {
            var Data = new byte[Length];
            new Random(Seed).NextBytes(Data);
            return Data;
        }

        private static readonly byte[] Hello = Encoding.ASCII.GetBytes("hello ext4 metadata_csum\n");
        private static readonly byte[] Inside = Pattern(11, 5000);
        private static readonly byte[] Big = Pattern(12, 30 * 1024 * 1024);
        private static readonly byte[] FixtureData = Enumerable.Range(0, 5000).Select(I => (byte)((I * 7 + 3) & 0xFF)).ToArray();

        private static LinuxFilesystem Tree(long Size, bool Large = true, byte[] BigContent = null)
        {
            var Fs = new LinuxFilesystem { FsSize = Size };
            Fs.Fs.Root.Mode = 0x1ED;

            var HelloFile = new FFile("hello.txt", 7, 8, 0x1A4, Hello)
            {
                Created = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc),
                Modified = new DateTime(2021, 6, 7, 8, 9, 10, DateTimeKind.Utc)
            };
            HelloFile.Xattrs["user.tag"] = Encoding.ASCII.GetBytes("ext4");
            Fs.Fs.Root.Items.Add(HelloFile);

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/inside.bin", 0, 0, 0x1A4, Inside));
            Fs.Fs.Root.Items.Add(Dir);

            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "dir/inside.bin"));
            if (Large)
                Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, BigContent ?? Big));

            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int i = 0; i < 300; i++)
                Many.Items.Add(new FFile($"many/entry{i:D3}.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes($"entry {i}\n")));
            Fs.Fs.Root.Items.Add(Many);

            return Fs;
        }

        private static byte[] Build(IFilesystemBuilder Builder, LinuxFilesystem Fs)
        {
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        // ---- metadata verification (independent of the implementation) ----

        private static void VerifyMetadataChecksums(byte[] Image)
        {
            var L = new Layout(Image);

            // Superblock: crc32c(~0, sb[0..0x3FC]) with the field excluded.
            var Super = Image.Skip(0x400).Take(0x400).ToArray();
            Assert.Equal(U32(Super, 0x3FC), Crc(0xFFFFFFFF, Super, 0, 0x3FC));
            Assert.True((L.Compat & 0x4) != 0, "has_journal");           // HAS_JOURNAL
            Assert.True((L.Incompat & 0x2) != 0, "filetype");            // FILETYPE
            Assert.True((L.Incompat & 0x40) != 0, "extents");            // EXTENTS
            Assert.True((L.Incompat & 0x80) != 0, "64bit");              // 64BIT
            Assert.True((L.Incompat & 0x2000) != 0, "csum_seed");        // CSUM_SEED
            Assert.True((L.RoCompat & 0x40) != 0, "extra_isize");        // EXTRA_ISIZE
            Assert.True((L.RoCompat & 0x400) != 0, "metadata_csum");     // METADATA_CSUM
            Assert.Equal(1u, U16(Super, 0x174) >> 8);                     // s_checksum_type == 1
            Assert.Equal(32u, U16(Super, 0x15C));                         // s_min_extra_isize
            Assert.Equal(1u, U16(Super, 0x3A));                           // s_state: cleanly unmounted
            Assert.NotEqual(0u, L.Seed);
            Assert.Equal((uint)L.InodeSize, 256u);
            Assert.Equal((uint)L.DescSize, 64u);
            Assert.Equal(0u, U32(Super, 0x150));                          // s_blocks_count_hi

            // Group descriptors + bitmaps.
            for (uint G = 0; G < L.GroupCount; G++)
            {
                var Desc = Image.Skip((int)L.GroupOffset(G)).Take(L.DescSize).ToArray();
                Assert.Equal(0u, U32(Desc, 0x20)); // bg_block_bitmap_hi
                Assert.Equal(0u, U32(Desc, 0x24)); // bg_inode_bitmap_hi
                Assert.Equal(0u, U32(Desc, 0x28)); // bg_inode_table_hi

                var Stored = U16(Desc, 0x1E);
                var Copy = (byte[])Desc.Clone();
                Copy[0x1E] = 0;
                Copy[0x1F] = 0;
                Assert.Equal(Stored, Crc(CrcLe32(L.Seed, G), Copy, 0, Copy.Length) & 0xFFFF);

                var BlockMap = L.Block(L.BlockBitmap(G));
                var BlockCrc = Crc(L.Seed, BlockMap, 0, (int)(L.BlocksPerGroup / 8));
                Assert.Equal(BlockCrc, U16(Desc, 0x18) | (U16(Desc, 0x38) << 16));

                var INodeMap = L.Block(L.INodeBitmap(G));
                var INodeCrc = Crc(L.Seed, INodeMap, 0, (int)((L.InodesPerGroup + 7) / 8));
                Assert.Equal(INodeCrc, U16(Desc, 0x1A) | (U16(Desc, 0x3A) << 16));

                // Every in-use inode carries a valid checksum.
                for (uint I = 0; I < L.InodesPerGroup; I++)
                {
                    if ((INodeMap[I / 8] & (1 << (int)(I % 8))) == 0)
                        continue;

                    var Id = G * L.InodesPerGroup + I + 1;
                    var Raw = L.INode(Id);
                    var Generation = U32(Raw, 0x64);
                    int Extra = (int)U16(Raw, 0x80);

                    Raw[0x7C] = Raw[0x7D] = 0;
                    Raw[0x82] = Raw[0x83] = 0;

                    var CrcValue = Crc(CrcLe32(CrcLe32(L.Seed, Id), Generation), Raw, 0, Raw.Length);
                    Assert.Equal(CrcValue & 0xFFFF, U16(L.INode(Id), 0x7C));
                    if (Extra >= 4)
                        Assert.Equal(CrcValue >> 16, U16(L.INode(Id), 0x82));
                }
            }
        }

        /// <summary>
        /// Walk an extent tree, verifying the extent block tail checksums and returning the
        /// data runs (logical, length, physical).
        /// </summary>
        private static List<(uint Logical, uint Length, ulong Physical)> VerifyExtentTree(
            Layout L, byte[] Node, int Offset, uint Ino, uint Generation, bool IsBlock, uint MaxLen = 0)
        {
            var Res = new List<(uint, uint, ulong)>();

            Assert.Equal(0xF30Au, U16(Node, Offset));
            int Entries = (int)U16(Node, Offset + 2);
            int Max = (int)U16(Node, Offset + 4);
            int Depth = (int)U16(Node, Offset + 6);

            if (IsBlock)
            {
                int Tail = Offset + 12 + Max * 12;
                var Stored = U32(Node, Tail);
                var CrcValue = Crc(CrcLe32(CrcLe32(L.Seed, Ino), Generation), Node, Offset, Tail - Offset);
                Assert.Equal(CrcValue, Stored);
            }

            for (int i = 0; i < Entries; i++)
            {
                int E = Offset + 12 + i * 12;
                if (Depth == 0)
                {
                    uint Logical = U32(Node, E);
                    uint Len = U16(Node, E + 4);
                    ulong Phys = U32(Node, E + 8) | ((ulong)U16(Node, E + 6) << 32);
                    Res.Add((Logical, Len, Phys));
                }
                else
                {
                    var Child = U32(Node, E + 4) | ((ulong)U16(Node, E + 8) << 32);
                    Res.AddRange(VerifyExtentTree(L, L.Block(Child), 0, Ino, Generation, true));
                }
            }

            return Res;
        }

        private static void VerifyDirectoryBlocks(Layout L, uint Ino, List<(uint Logical, uint Length, ulong Physical)> Runs)
        {
            var Raw = L.INode(Ino);
            var Generation = U32(Raw, 0x64);
            bool Indexed = (U32(Raw, 0x20) & 0x1000) != 0;
            int Tail = L.BlockSize - 12;
            int Logical = 0;

            foreach (var Run in Runs)
            {
                for (uint B = 0; B < Run.Length; B++)
                {
                    var Block = L.Block(Run.Physical + B);

                    bool IsRoot = Indexed && (Logical == 0);
                    bool IsNode = Indexed && !IsRoot && (U32(Block, 0) == 0) &&
                                  (U16(Block, 4) == (uint)L.BlockSize) && (Block[6] == 0);

                    if (IsRoot || IsNode)
                    {
                        // dx_root (countlimit after the fake "."/"..") or a dx_node (after the
                        // 8-byte fake dirent); the dx_tail is DT_RESERVED + crc32c (8 bytes).
                        int CountOffset = IsRoot ? 32 : 8;
                        int Limit = (int)U16(Block, CountOffset);
                        int Count = (int)U16(Block, CountOffset + 2);
                        int Tail8 = L.BlockSize - 8;

                        Assert.Equal((uint)((L.BlockSize - CountOffset - 8) / 8), (uint)Limit);
                        Assert.InRange(Count, 1, Limit);
                        Assert.Equal(12u, U16(Block, Tail8));
                        Assert.Equal(0xDE, Block[Tail8 + 3]);

                        var DxCrc = Crc(CrcLe32(CrcLe32(L.Seed, Ino), Generation), Block, 0, CountOffset + Count * 8);
                        DxCrc = Crc(DxCrc, Block, Tail8, 4);
                        DxCrc = CrcLe32(DxCrc, 0);
                        Assert.Equal(DxCrc, U32(Block, Tail8 + 4));
                    }
                    else
                    {
                        // ext4_dir_entry_tail
                        Assert.Equal(0u, U32(Block, Tail));
                        Assert.Equal(12u, U16(Block, Tail + 4));
                        Assert.Equal(0, Block[Tail + 6]);
                        Assert.Equal(0xDE, Block[Tail + 7]);

                        var CrcValue = Crc(CrcLe32(CrcLe32(L.Seed, Ino), Generation), Block, 0, Tail);
                        Assert.Equal(CrcValue, U32(Block, Tail + 8));
                    }

                    Logical++;
                }
            }
        }

        private static int CountExtentTreeBlocks(Layout L, byte[] Node, int Offset, uint Ino, uint Generation, bool IsBlock)
        {
            int Entries = (int)U16(Node, Offset + 2);
            int Depth = (int)U16(Node, Offset + 6);
            int Count = IsBlock ? 1 : 0;

            if (Depth > 0)
            {
                for (int i = 0; i < Entries; i++)
                {
                    int E = Offset + 12 + i * 12;
                    var Child = U32(Node, E + 4) | ((ulong)U16(Node, E + 8) << 32);
                    Count += CountExtentTreeBlocks(L, L.Block(Child), 0, Ino, Generation, true);
                }
            }

            return Count;
        }

        // ---- tests ----

        [Fact]
        public void Ext4_Writer_SetsModernFeatures()
        {
            var Image = Build(new Ext4FsBuilder(8u << 20), Tree(8L << 20, Large: false));
            var L = new Layout(Image);

            Assert.Equal(1024, L.BlockSize);
            Assert.Equal(256, L.InodeSize);
            Assert.Equal(64, L.DescSize);
            Assert.Equal(1u, L.FirstDataBlock);

            Assert.True((L.Incompat & 0x2) != 0);
            Assert.True((L.Incompat & 0x40) != 0);
            Assert.True((L.Incompat & 0x80) != 0);
            Assert.True((L.Incompat & 0x200) != 0, "flex_bg");
            Assert.True((L.Incompat & 0x2000) != 0);
            Assert.True((L.RoCompat & 0x1) != 0, "sparse_super");
            Assert.True((L.RoCompat & 0x2) != 0, "large_file");
            Assert.True((L.RoCompat & 0x8) != 0, "huge_file");
            Assert.True((L.RoCompat & 0x20) != 0, "dir_nlink");
            Assert.True((L.RoCompat & 0x40) != 0);
            Assert.True((L.RoCompat & 0x400) != 0);
            Assert.True((L.Compat & 0x4) != 0, "has_journal");
            Assert.True((L.Compat & 0x8) != 0, "ext_attr");
            Assert.True((L.Compat & 0x10) != 0, "resize_inode");
            Assert.True((L.Compat & 0x20) != 0, "dir_index");
            Assert.True((L.Compat & 0x1000) != 0, "orphan_file");
            Assert.False((L.RoCompat & 0x10) != 0, "GDT_CSUM must be clear when METADATA_CSUM is set");

            VerifyMetadataChecksums(Image);
        }

        [Fact]
        public void Ext4_Writer_Checksums_Directories_Extents_And_Xattrs()
        {
            // 96 MiB / 12 block groups; the 74 MiB file is interrupted by the sparse_super backup
            // areas of groups 1, 3, 5, 7 and 9, so the extent tree gets an index block;
            // "many" is a multi-block directory.
            var Huge = Pattern(13, 74 * 1024 * 1024);
            var Image = Build(new Ext4FsBuilder(96u << 20), Tree(96L << 20, BigContent: Huge));
            var L = new Layout(Image);

            Assert.True(L.GroupCount >= 3);
            VerifyMetadataChecksums(Image);

            // Root inode (2) and the 300-entry directory: dirent tails and checksums.
            var Root = L.INode(2);
            var RootRuns = VerifyExtentTree(L, Root, 0x28, 2, U32(Root, 0x64), false);
            VerifyDirectoryBlocks(L, 2, RootRuns);

            // Find "many" inode through the root directory blocks.
            uint ManyIno = 0;
            foreach (var Run in RootRuns)
            {
                for (uint B = 0; B < Run.Length; B++)
                {
                    var Block = L.Block(Run.Physical + B);
                    int Off = 0;
                    while (Off + 8 <= L.BlockSize - 12)
                    {
                        var Ino = U32(Block, Off);
                        int RecLen = (int)U16(Block, Off + 4);
                        if (RecLen <= 0)
                            break;
                        int NameLen = Block[Off + 6];
                        if ((Ino != 0) && (NameLen > 0))
                        {
                            var Name = Encoding.ASCII.GetString(Block, Off + 8, NameLen);
                            if (Name == "many")
                                ManyIno = Ino;
                        }
                        Off += RecLen;
                    }
                }
            }
            Assert.NotEqual(0u, ManyIno);
            var Many = L.INode(ManyIno);
            var ManyRuns = VerifyExtentTree(L, Many, 0x28, ManyIno, U32(Many, 0x64), false);
            Assert.True(ManyRuns.Count >= 1);
            Assert.True(U32(Many, 0x04) > 1024, "the 300-entry directory must span several blocks");
            VerifyDirectoryBlocks(L, ManyIno, ManyRuns);

            // The reader must walk every block (the dirent tail of block N must not stop it).
            var Reader = new Ext4FsReader(Image);
            Assert.Equal(300, Reader.ReadDir("/many").Length);
            Assert.Equal("entry 299\n", Encoding.ASCII.GetString(Reader.Read("/many/entry299.txt")));

            // big.bin: extent index block + leaf blocks, all checksummed.
            uint BigIno = 0;
            foreach (var Run in RootRuns)
            {
                for (uint B = 0; B < Run.Length; B++)
                {
                    var Block = L.Block(Run.Physical + B);
                    int Off = 0;
                    while (Off + 8 <= L.BlockSize - 12)
                    {
                        int RecLen = (int)U16(Block, Off + 4);
                        if (RecLen <= 0)
                            break;
                        int NameLen = Block[Off + 6];
                        if ((U32(Block, Off) != 0) && (NameLen > 0) &&
                            (Encoding.ASCII.GetString(Block, Off + 8, NameLen) == "big.bin"))
                            BigIno = U32(Block, Off);
                        Off += RecLen;
                    }
                }
            }
            Assert.NotEqual(0u, BigIno);

            var BigInode = L.INode(BigIno);
            Assert.True(U16(BigInode, 0x28 + 6) > 0, "a fragmented 20 MiB file must use an extent index root");
            int ExtentBlocks = CountExtentTreeBlocks(L, BigInode, 0x28, BigIno, U32(BigInode, 0x64), false);
            Assert.True(ExtentBlocks >= 1, "the extent tree must have on-disk blocks");
            var BigRuns = VerifyExtentTree(L, BigInode, 0x28, BigIno, U32(BigInode, 0x64), false);
            ulong Total = 0;
            foreach (var Run in BigRuns)
                Total += Run.Length;
            Assert.Equal((ulong)(Huge.Length / 1024), Total);

            // hello.txt: 256-byte inode with a real extra area, i_crtime, external xattr block.
            uint HelloIno = 0;
            foreach (var Run in RootRuns)
            {
                for (uint B = 0; B < Run.Length; B++)
                {
                    var Block = L.Block(Run.Physical + B);
                    int Off = 0;
                    while (Off + 8 <= L.BlockSize - 12)
                    {
                        int RecLen = (int)U16(Block, Off + 4);
                        if (RecLen <= 0)
                            break;
                        int NameLen = Block[Off + 6];
                        if ((U32(Block, Off) != 0) && (NameLen > 0) &&
                            (Encoding.ASCII.GetString(Block, Off + 8, NameLen) == "hello.txt"))
                            HelloIno = U32(Block, Off);
                        Off += RecLen;
                    }
                }
            }
            Assert.NotEqual(0u, HelloIno);

            var HelloInode = L.INode(HelloIno);
            Assert.Equal(32u, U16(HelloInode, 0x80));                       // i_extra_isize
            Assert.NotEqual(0u, U32(HelloInode, 0x90));                     // i_crtime
            Assert.Equal("ext4", Encoding.ASCII.GetString(ReadXattrValue(L, HelloInode, "user.tag")));

            // The external xattr block checksum: crc32c(seed, block u64) over the block.
            var XattrBlock = U32(HelloInode, 0x68); // i_file_acl_lo
            Assert.NotEqual(0u, XattrBlock);
            var BlockData = L.Block(XattrBlock);
            Assert.Equal(0xEA020000u, U32(BlockData, 0));
            var StoredXattrCrc = U32(BlockData, 16);
            BlockData[16] = BlockData[17] = BlockData[18] = BlockData[19] = 0;
            Assert.Equal(StoredXattrCrc, Crc(CrcLe64(L.Seed, XattrBlock), BlockData, 0, BlockData.Length));
        }

        [Fact]
        public void Ext2_Ext3_KeepLegacyLayout()
        {
            foreach (var Legacy in new[] { "ext2", "ext3" })
            {
                Ext2FsBuilder Builder = (Legacy == "ext2") ? new Ext2FsBuilder(8u << 20) : new Ext3FsBuilder(8u << 20);
                var Fs = new LinuxFilesystem { FsSize = 8L << 20 };
                Fs.Fs.Root.Mode = 0x1ED;
                Fs.Fs.Root.Items.Add(new FFile("f.txt", 0, 0, 0x1A4, Hello));
                var Image = Build(Builder, Fs);

                // ext2 keeps s_inode_size = 0 (original fixed format), ext3 writes 128.
                Assert.Equal(Legacy == "ext2" ? 0u : 128u, U16(Image, 0x458));

                var Compat = U32(Image, 0x45C);
                var Incompat = U32(Image, 0x460);
                var RoCompat = U32(Image, 0x464);

                Assert.Equal(0u, Incompat);            // no extents/64bit/filetype
                Assert.Equal(0u, RoCompat);            // no metadata_csum/extra_isize
                Assert.Equal(0u, U16(Image, 0x4FE));   // no 64-byte descriptors
                Assert.Equal(0u, U16(Image, 0x43A));   // legacy s_state stays 0
                Assert.Equal(Legacy == "ext3" ? 0x4u : 0u, Compat & 0x4u); // journal only for ext3

                // Original 32-byte descriptor layout: bitmaps/tables at blocks 3/4/5.
                Assert.Equal(3u, U32(Image, 0x800));
                Assert.Equal(4u, U32(Image, 0x804));
                Assert.Equal(5u, U32(Image, 0x808));
                Assert.Equal(0u, U32(Image, 0x820)); // no high halves read as garbage

                // Legitimate directory entries still use a zero type byte (no FILETYPE).
                long RootInode = 5 * 1024 + 128;
                long RootBlock = U32(Image, RootInode + 0x28) * 1024L;
                Assert.Equal(0, Image[RootBlock + 7]);

                var Reader = (Legacy == "ext2") ? (NyaFs.Filesystem.Universal.IFilesystemReader)new Ext2FsReader(Image)
                                                : new Ext3FsReader(Image);
                Assert.Equal(Hello, Reader.Read("/f.txt"));
            }
        }

        [Fact]
        public void Ext4_GroupDescriptors_SpanMultipleBlocks()
        {
            // 144 MiB = 18 groups -> 18 * 64 = 1152 bytes of descriptors, i.e. two 1 KiB GDT blocks.
            var Fs = new LinuxFilesystem { FsSize = 144L << 20 };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4, Hello));

            var Image = Build(new Ext4FsBuilder(144u << 20), Fs);
            var L = new Layout(Image);

            Assert.Equal(18u, L.GroupCount);
            Assert.Equal(64, L.DescSize);
            Assert.True(L.GroupOffset(17) >= L.GdtOffset + L.BlockSize, "group 17 lives in the second GDT block");

            VerifyMetadataChecksums(Image);

            // Backup superblocks and the backup GDT copy (group 1) must be checksummed too.
            long Backup = (long)L.BlocksPerGroup * L.BlockSize;
            var BackupSuper = Image.Skip((int)(Backup + 0x400)).Take(0x400).ToArray();
            Assert.Equal(1u, U16(BackupSuper, 0x5A)); // s_block_group_nr
            Assert.Equal(U32(BackupSuper, 0x3FC), Crc(0xFFFFFFFF, BackupSuper, 0, 0x3FC));

            var PrimaryGdt = Image.Skip((int)L.GdtOffset).Take(2 * L.BlockSize).ToArray();
            var BackupGdt = Image.Skip((int)(Backup + 0x800)).Take(2 * L.BlockSize).ToArray();
            Assert.Equal(PrimaryGdt, BackupGdt);

            Assert.Equal(Hello, new Ext4FsReader(Image).Read("/hello.txt"));

            if (!OracleAvailable())
                return;

            var Script = @"
IMG=/tmp/nyafs-ext4-multigdt-$$.img
cat > ""$IMG""
echo E2FSCK_BEGIN
e2fsck -fn ""$IMG"" 2>&1
echo E2FSCK_EXIT=$?
dumpe2fs ""$IMG"" 2>/dev/null | grep -E '^Group [0-9]+:' | wc -l
rm -f ""$IMG""
echo ORACLE_DONE
";
            var Result = RunWsl(Script, Image);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("18", Result);
            Assert.Contains("ORACLE_DONE", Result);
        }

        [Fact]
        public void Ext4_E2fsck_Dumpe2fs_Debugfs_Mount()
        {
            if (!OracleAvailable())
                return;

            var Image = Build(new Ext4FsBuilder(48u << 20), Tree(48L << 20));
            var Script = OracleScript("48m");
            var Result = RunWsl(Script, Image);

            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("metadata_csum", Result);
            Assert.Contains("64bit", Result);
            Assert.Contains("Inode size:               256", Result);
            Assert.Contains("Group descriptor size:    64", Result);
            Assert.Contains("hello.txt", Result);
            Assert.Contains("big.bin", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.DoesNotContain("MOUNT_FAIL", Result);

            Assert.Contains(Sha256Hex(Hello) + "  ./hello.txt", Result);
            Assert.Contains(Sha256Hex(Inside) + "  ./dir/inside.bin", Result);
            Assert.Contains(Sha256Hex(Big) + "  ./big.bin", Result);
            Assert.Contains(Sha256Hex(Encoding.ASCII.GetBytes("entry 299\n")) + "  ./many/entry299.txt", Result);
        }

        [Fact]
        public void Ext4_RoundTrip_RealMke2fsMetadataCsumImage()
        {
            // Fixtures/ext4/ext4-modern.img.gz was produced by the reference tools:
            //   truncate -s 25165824 img
            //   mke2fs -q -t ext4 -b 1024 -O metadata_csum,64bit -N 160 -d root -F img 24576
            //   debugfs -w -R "ea_set /hello.txt user.tag fx" img ; e2fsck -fn img (clean)
            // root = hello.txt, dir/data.bin (5000 bytes), dir/sub/note.txt, link -> dir/data.bin,
            //        many/e000..e119.txt. 3 block groups, 56 inodes/group: e060/e119 force the
            //        reader through group descriptors 1 and 2 (flex_bg keeps the inode tables in
            //        block group 0, so the descriptors must be honoured, not the group range).
            var Image = ReadGzipFixture("ext4", "ext4-modern.img.gz");
            if (Image == null)
                return;

            var Reader = new Ext4FsReader(Image);
            Assert.Equal(Hello, Reader.Read("/hello.txt"));
            Assert.Equal(FixtureData, Reader.Read("/dir/data.bin"));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/dir/sub/note.txt")));
            Assert.Equal("dir/data.bin", Reader.ReadLink("/link"));
            Assert.Equal("entry 0\n", Encoding.ASCII.GetString(Reader.Read("/many/e000.txt")));
            Assert.Equal("entry 60\n", Encoding.ASCII.GetString(Reader.Read("/many/e060.txt")));
            Assert.Equal("entry 119\n", Encoding.ASCII.GetString(Reader.Read("/many/e119.txt")));
            Assert.Equal(120, Reader.ReadDir("/many").Length);

            var Entries = Reader.ReadDir("/");
            var HelloEntry = Array.Find(Entries, E => E.ShortName == "hello.txt");
            Assert.NotNull(HelloEntry);
            Assert.Equal(0x1A4u, HelloEntry.Mode & 0xFFF);

            var Loaded = new LinuxFilesystem();
            new NyaFs.ImageFormat.Elements.Fs.Reader.BaseFsReader(
                NyaFs.ImageFormat.Types.FsType.Ext4, new Ext4FsReader(Image)).ReadToFs(Loaded);

            var Stored = Build(new Ext4FsBuilder(8u << 20), Loaded);
            VerifyMetadataChecksums(Stored);

            var ReReader = new Ext4FsReader(Stored);
            Assert.Equal(Hello, ReReader.Read("/hello.txt"));
            Assert.Equal(FixtureData, ReReader.Read("/dir/data.bin"));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(ReReader.Read("/dir/sub/note.txt")));
            Assert.Equal("dir/data.bin", ReReader.ReadLink("/link"));

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("rt"), Stored);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains(Sha256Hex(Hello) + "  ./hello.txt", Result);
            Assert.Contains(Sha256Hex(FixtureData) + "  ./dir/data.bin", Result);
        }

        // ---- helpers ----

        private static string XattrPrefix(byte Index) => Index switch
        {
            1 => "user.",
            4 => "trusted.",
            6 => "security.",
            7 => "system.",
            _ => ""
        };

        private static byte[] ReadXattrValue(Layout L, byte[] Inode, string Name)
        {            // External xattr block (i_file_acl_lo): entries relative to the block start.
            var BlockNumber = U32(Inode, 0x68);
            if (BlockNumber != 0)
            {
                var Block = L.Block(BlockNumber);
                Assert.Equal(0xEA020000u, U32(Block, 0));

                int Off = 32;
                while (Off + 16 <= Block.Length)
                {
                    if (U32(Block, Off) == 0)
                        break;

                    int NameLen = Block[Off];
                    int ValueOff = (int)U16(Block, Off + 2);
                    int ValueSize = (int)U32(Block, Off + 8);
                    var EntryName = XattrPrefix(Block[Off + 1]) + Encoding.ASCII.GetString(Block, Off + 16, NameLen);
                    if (EntryName == Name)
                    {
                        var Value = new byte[ValueSize];
                        Array.Copy(Block, ValueOff, Value, 0, ValueSize);
                        return Value;
                    }

                    Off += 16 + ((NameLen + 3) & ~3);
                }

                return null;
            }

            // Inline (ibody) xattr: magic at 0x80 + i_extra_isize, values relative to the first entry.
            int Extra = (int)U16(Inode, 0x80);
            int Header = 0x80 + Extra;
            if (U32(Inode, Header) != 0xEA020000)
                return null;

            int First = Header + 4;
            int Position = First;
            while (Position + 16 <= Inode.Length)
            {
                if (U32(Inode, Position) == 0)
                    break;

                int NameLen = Inode[Position];
                int ValueOff = (int)U16(Inode, Position + 2);
                int ValueSize = (int)U32(Inode, Position + 8);
                var EntryName = XattrPrefix(Inode[Position + 1]) + Encoding.ASCII.GetString(Inode, Position + 16, NameLen);
                if (EntryName == Name)
                {
                    var Value = new byte[ValueSize];
                    Array.Copy(Inode, First + ValueOff, Value, 0, ValueSize);
                    return Value;
                }

                Position += 16 + ((NameLen + 3) & ~3);
            }

            return null;
        }

        private static string Sha256Hex(byte[] Data)
        {
            var Hash = SHA256.HashData(Data);
            var Sb = new StringBuilder();
            foreach (var B in Hash)
                Sb.Append(B.ToString("x2"));
            return Sb.ToString();
        }

        private static byte[] ReadGzipFixture(string Directory, string Name)
        {
            var Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", Directory, Name);
            if (!File.Exists(Path))
                return null;

            using (var Stream = File.OpenRead(Path))
            using (var Gzip = new GZipStream(Stream, CompressionMode.Decompress))
            using (var Output = new MemoryStream())
            {
                Gzip.CopyTo(Output);
                return Output.ToArray();
            }
        }

        /// <summary>
        /// One WSL run: image on stdin, e2fsck/dumpe2fs/tune2fs/debugfs/mount+sha256 on stdout.
        /// </summary>
        private static string OracleScript(string Tag)
        {
            return $@"
IMG=/tmp/nyafs-ext4-{Tag}-$$.img
MNT=/tmp/nyafs-ext4-{Tag}-$$.mnt
cat > ""$IMG""
chmod 644 ""$IMG""
echo E2FSCK_BEGIN
e2fsck -fn ""$IMG"" 2>&1
echo E2FSCK_EXIT=$?
echo DUMPE2FS_BEGIN
dumpe2fs -h ""$IMG"" 2>/dev/null
echo TUNE2FS_BEGIN
tune2fs -l ""$IMG"" 2>/dev/null
echo DEBUGFS_BEGIN
debugfs -R 'ls -l /' ""$IMG"" 2>/dev/null
mkdir -p ""$MNT""
if mount -o loop,ro ""$IMG"" ""$MNT""; then
  echo MOUNT_OK
  ( cd ""$MNT"" && find . -type f -print0 | sort -z | xargs -0 sha256sum )
  umount ""$MNT""
else
  echo MOUNT_FAIL
fi
rm -f ""$IMG""
rmdir ""$MNT"" 2>/dev/null
echo ORACLE_DONE
";
        }

        private static bool WslAvailable()
        {
            var Result = Run("wsl", "-e bash -c \"command -v e2fsck >/dev/null && command -v debugfs >/dev/null && echo WSL_OK\"", null, 60000);
            return (Result != null) && Result.Contains("WSL_OK");
        }

        /// <summary>
        /// The oracle tests need WSL with e2fsprogs (and root for loop mounts). They are skipped
        /// when unavailable; set NYAIMAGETOOL_EXT4_REQUIRE_ORACLE=1 (CI) to fail instead.
        /// </summary>
        private static bool OracleAvailable()
        {
            var Available = WslAvailable();
            if (!Available && (Environment.GetEnvironmentVariable("NYAIMAGETOOL_EXT4_REQUIRE_ORACLE") == "1"))
                Assert.Fail("WSL with e2fsprogs is required (NYAIMAGETOOL_EXT4_REQUIRE_ORACLE=1) because WSL/e2fsck/debugfs was not found.");

            return Available;
        }

        private static string RunWsl(string Script, byte[] Stdin)
        {
            // The repository is checked out with CRLF on Windows (core.autocrlf=true),
            // but bash must receive LF; otherwise every command keeps a trailing '\r'.
            Script = Script.Replace("\r\n", "\n").Replace("\r", "");
            // Two calls: store the script inside WSL via stdin, then run it with the image on stdin.
            var Path = "/tmp/nyafs-ext4-oracle-" + Guid.NewGuid().ToString("N") + ".sh";
            var Write = Run("wsl", "-e bash -c \"cat > " + Path + "\"", Encoding.UTF8.GetBytes(Script), 60000);
            if (Write == null)
                return null;

            var Result = Run("wsl", "-e bash " + Path, Stdin, 900000);
            Run("wsl", "-e bash -c \"rm -f " + Path + "\"", null, 60000);
            return Result ?? "";
        }

        private static string Run(string FileName, string Arguments, byte[] Stdin, int TimeoutMs)
        {
            try
            {
                var Info = new ProcessStartInfo
                {
                    FileName = FileName,
                    Arguments = Arguments,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var Proc = Process.Start(Info);
                if (Proc == null)
                    return null;

                var OutTask = Proc.StandardOutput.ReadToEndAsync();
                var ErrTask = Proc.StandardError.ReadToEndAsync();

                if (Stdin != null)
                {
                    Proc.StandardInput.BaseStream.Write(Stdin, 0, Stdin.Length);
                    Proc.StandardInput.BaseStream.Flush();
                }
                Proc.StandardInput.Close();

                if (!Proc.WaitForExit(TimeoutMs))
                {
                    try { Proc.Kill(true); } catch { }
                    return null;
                }

                Task.WaitAll(OutTask, ErrTask);
                return OutTask.Result + ErrTask.Result;
            }
            catch
            {
                return null;
            }
        }
    }
}
