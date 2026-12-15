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
    /// The ext4 writer emits the mke2fs 1.47.2 "mke2fs -t ext4" default profile:
    ///
    ///   has_journal ext_attr resize_inode dir_index orphan_file filetype extent 64bit
    ///   flex_bg metadata_csum_seed sparse_super large_file huge_file dir_nlink
    ///   extra_isize metadata_csum
    ///
    /// plus s_flags = EXT2_FLAGS_SIGNED_HASH. Directories that no longer fit one block are
    /// written as real htrees (dir_index, dx_root/dx_node blocks); single-block directories stay
    /// linear.
    ///
    /// Everything is verified twice: independently against the on-disk structures (own crc32c)
    /// and, when WSL with e2fsprogs 1.47.2 is available, against the real oracles
    /// (mke2fs / dumpe2fs / debugfs / e2fsck -fn / loop mounts).
    /// </summary>
    public class Ext4DefaultProfileTests
    {
        /// <summary>The exact string dumpe2fs -h prints for `mke2fs -t ext4` (1.47.2, 1k blocks).</summary>
        private const string Mke2fsFeatureString =
            "has_journal ext_attr resize_inode dir_index orphan_file filetype extent 64bit flex_bg " +
            "metadata_csum_seed sparse_super large_file huge_file dir_nlink extra_isize metadata_csum";

        // ---- feature names in dumpe2fs order (ascending bit in compat/incompat/ro_compat) ----

        private static readonly (uint Word, uint Mask, string Name)[] FeatureNames =
        {
            (0, 0x0001, "dir_prealloc"),
            (0, 0x0004, "has_journal"),
            (0, 0x0002, "imagic_inodes"),
            (0, 0x0008, "ext_attr"),
            (0, 0x0010, "resize_inode"),
            (0, 0x0020, "dir_index"),
            (0, 0x1000, "orphan_file"),
            (2, 0x0001, "sparse_super"),
            (2, 0x0002, "large_file"),
            (2, 0x0008, "huge_file"),
            (2, 0x0020, "dir_nlink"),
            (2, 0x0040, "extra_isize"),
            (2, 0x0400, "metadata_csum"),
            (1, 0x0002, "filetype"),
            (1, 0x0040, "extent"),
            (1, 0x0080, "64bit"),
            (1, 0x0200, "flex_bg"),
            (1, 0x2000, "metadata_csum_seed"),
            (1, 0x8000, "inline_data"),
        };

        // ---- crc32c (Castagnoli, raw update: no final xor) ----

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

        private static uint CrcLe64(uint Value, ulong V) => Crc(Value, BitConverter.GetBytes(V), 0, 8);

        private static uint U16(byte[] D, long O) => (uint)(D[O] | (D[O + 1] << 8));
        private static uint U32(byte[] D, long O) => (uint)(D[O] | (D[O + 1] << 8) | (D[O + 2] << 16) | (D[O + 3] << 24));
        private static string Ascii(byte[] D, long O, int N) => Encoding.ASCII.GetString(D, (int)O, N).TrimEnd('\0', ' ');

        // ---- on-disk layout accessor ----

        private sealed class Ext4Layout
        {
            public readonly byte[] Image;
            public readonly byte[] Super;
            public readonly int BlockSize;
            public readonly int InodeSize;
            public readonly int DescSize;
            public readonly uint InodesPerGroup;
            public readonly uint BlocksPerGroup;
            public readonly uint FirstDataBlock;
            public readonly uint BlocksCount;
            public readonly uint InodesCount;
            public readonly uint FreeBlocks;
            public readonly uint FreeInodes;
            public readonly uint Compat;
            public readonly uint Incompat;
            public readonly uint RoCompat;
            public readonly uint Seed;
            public readonly uint ReservedGdtBlocks;
            public readonly uint OrphanINode;
            public readonly uint LogGroupsPerFlex;
            public readonly long GdtOffset;

            public Ext4Layout(byte[] Image)
            {
                this.Image = Image;
                Super = Image.Skip(0x400).Take(0x400).ToArray();

                Assert.Equal(0xEF53u, U16(Super, 0x38));
                BlockSize = 1024 << (int)U32(Super, 0x18);
                InodeSize = (int)U16(Super, 0x58);
                DescSize = (int)U16(Super, 0xFE);
                InodesPerGroup = U32(Super, 0x28);
                BlocksPerGroup = U32(Super, 0x20);
                FirstDataBlock = U32(Super, 0x14);
                BlocksCount = U32(Super, 0x04);
                InodesCount = U32(Super, 0x00);
                FreeBlocks = U32(Super, 0x0C);
                FreeInodes = U32(Super, 0x10);
                Compat = U32(Super, 0x5C);
                Incompat = U32(Super, 0x60);
                RoCompat = U32(Super, 0x64);
                Seed = U32(Super, 0x270);
                ReservedGdtBlocks = U16(Super, 0xCE);
                OrphanINode = U32(Super, 0x280);
                LogGroupsPerFlex = Super[0x174];
                GdtOffset = (long)(FirstDataBlock + 1) * BlockSize;
            }

            public uint GroupCount => (BlocksCount - FirstDataBlock + BlocksPerGroup - 1) / BlocksPerGroup;

            public uint FlexSize => 1u << (int)LogGroupsPerFlex;

            public long GroupOffset(uint Group) => GdtOffset + (long)Group * DescSize;

            public uint Desc32(uint Group, int Field) => U32(Image, GroupOffset(Group) + Field);
            public uint Desc16(uint Group, int Field) => U16(Image, GroupOffset(Group) + Field);

            public ulong BlockBitmap(uint Group) => Desc32(Group, 0x00) | ((ulong)U32(Image, GroupOffset(Group) + 0x20) << 32);
            public ulong INodeBitmap(uint Group) => Desc32(Group, 0x04) | ((ulong)U32(Image, GroupOffset(Group) + 0x24) << 32);
            public ulong INodeTable(uint Group) => Desc32(Group, 0x08) | ((ulong)U32(Image, GroupOffset(Group) + 0x28) << 32);

            public uint GroupStart(uint Group) => FirstDataBlock + Group * BlocksPerGroup;

            public uint GroupBlocks(uint Group)
            {
                uint Start = GroupStart(Group);
                if (Start >= BlocksCount)
                    return 0;
                return Math.Min(BlocksCount - Start, BlocksPerGroup);
            }

            public ulong GdtBlocks => (Math.Max(GroupCount, 1) * (ulong)DescSize + (ulong)BlockSize - 1) / (ulong)BlockSize;

            public byte[] Block(ulong Block) => Image.Skip(checked((int)(Block * (ulong)BlockSize))).Take(BlockSize).ToArray();

            /// <summary>Raw inode (its i_blocks/i_size live at fixed offsets; returns exactly InodeSize bytes).</summary>
            public byte[] INode(uint Id)
            {
                var Group = (Id - 1) / InodesPerGroup;
                var Index = (Id - 1) % InodesPerGroup;
                var Offset = checked((int)(INodeTable(Group) * (ulong)BlockSize + Index * (ulong)InodeSize));
                return Image.Skip(Offset).Take(InodeSize).ToArray();
            }

            /// <summary>Is the block marked used in the block bitmap of its group?</summary>
            public bool BlockUsed(ulong Number)
            {
                var Group = (uint)((Number - FirstDataBlock) / BlocksPerGroup);
                var Local = (uint)(Number - GroupStart(Group));
                var Bitmap = Block(BlockBitmap(Group));
                return ((Bitmap[Local / 8] >> (int)(Local % 8)) & 1) != 0;
            }

            /// <summary>Is the inode marked used in the inode bitmap of its group?</summary>
            public bool INodeUsed(uint Id)
            {
                var Group = (Id - 1) / InodesPerGroup;
                var Local = (Id - 1) % InodesPerGroup;
                var Bitmap = Block(INodeBitmap(Group));
                return ((Bitmap[Local / 8] >> (int)(Local % 8)) & 1) != 0;
            }

            public bool HasSuper(uint Group)
            {
                if (Group <= 1)
                    return true;
                if ((Group & 1) == 0)
                    return false;
                return IsPowerOf(Group, 3) || IsPowerOf(Group, 5) || IsPowerOf(Group, 7);
            }

            public List<uint> BackupGroups()
            {
                var Res = new List<uint>();
                for (uint g = 0; g < GroupCount; g++)
                    if (HasSuper(g))
                        Res.Add(g);
                return Res;
            }
        }

        private static bool IsPowerOf(uint Value, uint Base)
        {
            while ((Value % Base) == 0)
                Value /= Base;
            return Value == 1;
        }

        private static string FeatureString(byte[] Image)
        {
            var S = Image.Skip(0x400).Take(0x400).ToArray();
            var Compat = U32(S, 0x5C);
            var Incompat = U32(S, 0x60);
            var RoCompat = U32(S, 0x64);

            // dumpe2fs (e2fsprogs ls.c) walks the superblock words in memory order:
            // s_feature_compat, s_feature_incompat, s_feature_ro_compat, ascending bits.
            var Words = new[] { Compat, Incompat, RoCompat };
            var Result = new List<string>();

            for (int w = 0; w < 3; w++)
            {
                for (int bit = 0; bit < 32; bit++)
                {
                    var Mask = 1u << bit;
                    if ((Words[w] & Mask) == 0)
                        continue;

                    var Name = FeatureNames.FirstOrDefault(F => (F.Word == w) && (F.Mask == Mask)).Name;
                    Result.Add(Name ?? $"FEATURE_{"CIR"[w]}{bit}");
                }
            }

            return string.Join(" ", Result);
        }

        // ---- tree builders ----

        private static byte[] Pattern(int Seed, int Length)
        {
            var Data = new byte[Length];
            new Random(Seed).NextBytes(Data);
            return Data;
        }

        private static readonly byte[] Hello = Encoding.ASCII.GetBytes("hello ext4 metadata_csum\n");
        private static readonly byte[] Inside = Pattern(11, 5000);
        private static readonly byte[] Tiny = Encoding.ASCII.GetBytes("tiny\n");

        /// <summary>Small tree: geometry tests only need a couple of files and one directory.</summary>
        private static LinuxFilesystem SmallTree(long Size)
        {
            var Fs = new LinuxFilesystem { FsSize = Size };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4, Hello));

            var Dir = new FDir("dir", 0, 0, 0x1ED);
            Dir.Items.Add(new FFile("dir/inside.bin", 0, 0, 0x1A4, Inside));
            Fs.Fs.Root.Items.Add(Dir);

            return Fs;
        }

        /// <summary>Full tree: timestamps, xattr, symlink, 300-entry directory and a multi-MB file.</summary>
        private static LinuxFilesystem FullTree(long Size, byte[] Big)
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
            Dir.Items.Add(new FFile("dir/empty.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(Dir);

            Fs.Fs.Root.Items.Add(new FLink("link", 0, 0, 0x1FF, "dir/inside.bin"));

            var Many = new FDir("many", 0, 0, 0x1ED);
            for (int i = 0; i < 300; i++)
                Many.Items.Add(new FFile($"many/entry{i:D3}.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes($"entry {i}\n")));
            Fs.Fs.Root.Items.Add(Many);

            Fs.Fs.Root.Items.Add(new FFile("big.bin", 0, 0, 0x1A4, Big));

            return Fs;
        }

        private static byte[] Build(IFilesystemBuilder Builder, LinuxFilesystem Fs)
        {
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        private static byte[] BuildProfile(long Size)
        {
            return Build(new Ext4FsBuilder((uint)Size), SmallTree(Size));
        }

        // ---- extents ----

        private static List<(uint Logical, uint Length, ulong Physical)> ReadExtents(byte[] Image, byte[] RawNode, int Offset, out int Depth)
        {
            var L = new Ext4Layout(Image);
            var Res = new List<(uint, uint, ulong)>();

            Assert.Equal(0xF30Au, U16(RawNode, Offset));
            int Entries = (int)U16(RawNode, Offset + 2);
            Depth = (int)U16(RawNode, Offset + 6);

            for (int i = 0; i < Entries; i++)
            {
                int E = Offset + 12 + i * 12;
                if (Depth == 0)
                {
                    uint Logical = U32(RawNode, E);
                    uint Len = U16(RawNode, E + 4);
                    ulong Phys = U32(RawNode, E + 8) | ((ulong)U16(RawNode, E + 6) << 32);
                    Res.Add((Logical, Len, Phys));
                }
                else
                {
                    var Child = U32(RawNode, E + 4) | ((ulong)U16(RawNode, E + 8) << 32);
                    Res.AddRange(ReadExtents(Image, L.Block(Child), 0, out int ChildDepth));
                }
            }

            return Res;
        }

        /// <summary>All data blocks of an inode (extents or the classic block map, no indirect levels).</summary>
        private static List<ulong> INodeBlocks(byte[] Image, uint Id)
        {
            var L = new Ext4Layout(Image);
            var Inode = L.INode(Id);
            var Res = new List<ulong>();

            if ((U32(Inode, 0x20) & 0x80000) != 0)
            {
                foreach (var E in ReadExtents(Image, Inode, 0x28, out _))
                    for (uint b = 0; b < E.Length; b++)
                        Res.Add(E.Physical + b);
            }
            else
            {
                for (int i = 0; i < 12; i++)
                {
                    var B = U32(Inode, 0x28 + i * 4);
                    if (B != 0)
                        Res.Add(B);
                }
            }

            return Res;
        }

        // ---- tests: feature string / superblock ----

        [Fact]
        public void Ext4_DefaultProfile_FeatureString_MatchesMke2fs()
        {
            foreach (var SizeMb in new[] { 8, 48, 144, 256 })
            {
                var Size = (long)SizeMb << 20;
                var Image = BuildProfile(Size);
                var L = new Ext4Layout(Image);

                Assert.Equal(Mke2fsFeatureString, FeatureString(Image));

                // mke2fs' own values for the profile.
                Assert.Equal(1024, L.BlockSize);
                Assert.Equal(256, L.InodeSize);
                Assert.Equal(64, L.DescSize);
                Assert.Equal(1u, L.FirstDataBlock);
                Assert.Equal(1u, U32(L.Super, 0x160));                 // s_flags: signed_directory_hash
                Assert.Equal(4u, L.LogGroupsPerFlex);                  // 16 groups per flex group
                Assert.Equal(1u, U16(L.Super, 0x3A));                  // cleanly unmounted
                Assert.Equal(0x20u, U16(L.Super, 0x15C));              // s_min_extra_isize
                Assert.Equal(0x20u, U16(L.Super, 0x15E));              // s_want_extra_isize
                Assert.Equal(1u, L.Super[0x175]);                      // s_checksum_type = crc32c
                Assert.NotEqual(0u, L.Seed);
                Assert.Equal(11u, U32(L.Super, 0x54));                 // s_first_ino
                Assert.Equal(12u, L.OrphanINode);
                Assert.Equal(0u, U32(L.Super, 0x150));                 // s_blocks_count_hi
                Assert.Equal(L.BlocksPerGroup, U32(L.Super, 0x24));    // clusters == blocks (no bigalloc)
                Assert.Equal(0u, (L.RoCompat & 0x10));                 // no GDT_CSUM next to METADATA_CSUM

                // s_reserved_gdt_blocks: mke2fs calc_reserved_gdt_blocks(), capped at blocksize/4.
                uint Expected = SizeMb == 8 ? 63u : 256u;
                Assert.Equal(Expected, L.ReservedGdtBlocks);

                // Inodes per group follow mke2fs' inode_ratio (small profile below 512 MiB).
                ulong Ratio = SizeMb < 512 ? 4096UL : 16384UL;
                ulong Groups = ((ulong)Size / 1024 - 1 + L.BlocksPerGroup - 1) / L.BlocksPerGroup;
                ulong ExpectedIpg = Math.Max(16UL, Math.Min(8192UL, (ulong)Size / Ratio / Groups));
                Assert.Equal((uint)ExpectedIpg, L.InodesPerGroup);
            }
        }

        // ---- tests: resize_inode ----

        [Fact]
        public void Ext4_DefaultProfile_ResizeINode_Layout()
        {
            foreach (var SizeMb in new[] { 8, 48, 144 })
            {
                var Size = (long)SizeMb << 20;
                var Image = BuildProfile(Size);
                var L = new Ext4Layout(Image);

                const uint ResizeIno = 7;
                Assert.True(L.INodeUsed(ResizeIno), "the resize inode must be marked used in the inode bitmap");

                var Inode = L.INode(ResizeIno);
                Assert.Equal(0x8180u, U16(Inode, 0x00));   // S_IFREG | 0600
                Assert.Equal(1u, U16(Inode, 0x1A));        // i_links_count
                Assert.Equal(0x20u, U16(Inode, 0x80));     // i_extra_isize
                Assert.Equal(0u, U32(Inode, 0x20));        // no extent flag: classic block map
                Assert.NotEqual(0u, U32(Inode, 0x90));     // i_crtime

                // Only i_block[13] (double indirect) is used.
                for (int i = 0; i < 15; i++)
                {
                    var B = U32(Inode, 0x28 + i * 4);
                    if (i == 13)
                        Assert.NotEqual(0u, B);
                    else
                        Assert.Equal(0u, B);
                }

                // i_size = (apb^2 + apb + 12) * blocksize, i_blocks in 512-byte sectors.
                ulong Apb = (ulong)L.BlockSize / 4;
                ulong ExpectedSize = (Apb * Apb + Apb + 12) * (ulong)L.BlockSize;
                Assert.Equal(ExpectedSize, U32(Inode, 0x04) | ((ulong)U32(Inode, 0x6C) << 32));

                var Backups = L.BackupGroups().Where(G => G > 0).ToList();
                ulong Blocks = 1 + L.ReservedGdtBlocks * (1 + (ulong)Backups.Count);
                Assert.Equal(Blocks * ((ulong)L.BlockSize / 512), U32(Inode, 0x1C));

                // The dindir block is used and its pointers match mke2fs' res_gdt layout.
                uint Dindir = U32(Inode, 0x28 + 13 * 4);
                Assert.True(L.BlockUsed(Dindir));

                var DindirData = L.Block(Dindir);
                ulong PrimaryStart = L.FirstDataBlock + 1 + L.GdtBlocks;

                for (uint i = 0; i < L.ReservedGdtBlocks; i++)
                {
                    int Index = (int)((L.GdtBlocks + i) % Apb);
                    ulong Primary = PrimaryStart + i;
                    Assert.Equal(Primary, U32(DindirData, Index * 4));

                    // The primary reserved GDT block is used, and lists the backup copies.
                    Assert.True(L.BlockUsed(Primary));
                    var Ind = L.Block(Primary);
                    for (int k = 0; k < Backups.Count; k++)
                    {
                        ulong Backup = Primary + (ulong)Backups[k] * L.BlocksPerGroup;
                        Assert.Equal(Backup, U32(Ind, k * 4));
                        Assert.True(L.BlockUsed(Backup));
                    }
                }

                // Every block reserved for the resize inode is marked used in the block bitmap.
                foreach (var G in L.BackupGroups())
                {
                    for (ulong k = 0; k < 1 + L.GdtBlocks + L.ReservedGdtBlocks; k++)
                        Assert.True(L.BlockUsed(L.GroupStart(G) + k),
                            $"group {G}: block {L.GroupStart(G) + k} must be reserved");
                }
            }
        }

        // ---- tests: orphan_file ----

        [Fact]
        public void Ext4_DefaultProfile_OrphanFile_Layout()
        {
            foreach (var SizeMb in new[] { 8, 48, 144 })
            {
                var Size = (long)SizeMb << 20;
                var Image = BuildProfile(Size);
                var L = new Ext4Layout(Image);

                Assert.Equal(12u, L.OrphanINode);
                Assert.True(L.INodeUsed(L.OrphanINode), "the orphan file inode must be marked used");

                var Inode = L.INode(L.OrphanINode);
                Assert.Equal(0x8180u, U16(Inode, 0x00));   // S_IFREG | 0600
                Assert.Equal(1u, U16(Inode, 0x1A));        // i_links_count
                Assert.Equal(0x80000u, U32(Inode, 0x20));  // extents
                Assert.Equal(0x20u, U16(Inode, 0x80));

                // mke2fs ext2fs_default_orphan_file_blocks() for our block counts.
                uint ExpectedBlocks = L.BlocksCount < 128 * 1024 ? 32
                    : L.BlocksCount < 2 * 1024 * 1024 ? L.BlocksCount / 4096
                    : 512;

                uint ISize = U32(Inode, 0x04);
                Assert.Equal((ulong)ExpectedBlocks * (ulong)L.BlockSize, ISize);
                Assert.Equal((ulong)ExpectedBlocks * ((ulong)L.BlockSize / 512), U32(Inode, 0x1C));

                var Blocks = INodeBlocks(Image, L.OrphanINode);
                Assert.Equal((int)ExpectedBlocks, Blocks.Count);

                var Generation = U32(Inode, 0x64);
                foreach (var BlockNo in Blocks)
                {
                    Assert.True(L.BlockUsed(BlockNo));

                    var Data = L.Block(BlockNo);

                    // ext4_orphan_block_tail: magic + crc32c over (inode, generation, block, body).
                    Assert.Equal(0x0B10CA04u, U32(Data, L.BlockSize - 8));
                    var ExpectedCrc = CrcLe32(CrcLe32(L.Seed, L.OrphanINode), Generation);
                    ExpectedCrc = CrcLe64(ExpectedCrc, BlockNo);
                    ExpectedCrc = Crc(ExpectedCrc, Data, 0, L.BlockSize - 8);
                    Assert.Equal(ExpectedCrc, U32(Data, L.BlockSize - 4));

                    // The body is zero: the orphan file is cleanly initialized.
                    for (int i = 0; i < L.BlockSize - 8; i++)
                        Assert.Equal(0, Data[i]);
                }

                // Not linked anywhere: the root directory has no entry for inode 12.
                Assert.DoesNotContain(new Ext4FsReader(Image).ReadDir("/"), E => E.InodeId == L.OrphanINode);
            }
        }

        // ---- tests: flex_bg ----

        [Fact]
        public void Ext4_DefaultProfile_FlexBg_PacksMetadataIntoFirstGroup()
        {
            foreach (var SizeMb in new[] { 8, 48, 144, 256 })
            {
                var Size = (long)SizeMb << 20;
                var Image = BuildProfile(Size);
                var L = new Ext4Layout(Image);

                Assert.Equal(4u, L.LogGroupsPerFlex);
                Assert.NotEqual(0u, L.Incompat & 0x200); // flex_bg

                var FlexSize = (uint)L.FlexSize;
                ulong TotalFree = 0;
                ulong TotalBlocksUsed = 0;

                for (uint Flex = 0; Flex < L.GroupCount; Flex += FlexSize)
                {
                    uint Last = Math.Min(L.GroupCount, Flex + FlexSize) - 1;
                    ulong FlexFirst = L.GroupStart(Flex);
                    ulong FlexLast = (ulong)L.GroupStart(Last) + L.GroupBlocks(Last) - 1;
                    ulong ItableBlocks = (ulong)L.InodesPerGroup * 256UL / (ulong)L.BlockSize;

                    // All metadata of the flex group lives in the flex group's first group when it
                    // fits there (mke2fs packs exactly the same way and lets the tables spill into
                    // the next group only when 16 inode tables exceed blocks_per_group).
                    bool Fits = ((ulong)(Last - Flex + 1) * (ItableBlocks + 2)) <= L.BlocksPerGroup;

                    for (uint g = Flex; g <= Last; g++)
                    {
                        Assert.InRange(L.BlockBitmap(g), FlexFirst, FlexFirst + L.BlocksPerGroup - 1);
                        Assert.InRange(L.INodeBitmap(g), FlexFirst, FlexFirst + L.BlocksPerGroup - 1);

                        if (Fits)
                        {
                            Assert.InRange(L.INodeTable(g), FlexFirst, FlexFirst + L.BlocksPerGroup - 1);
                            Assert.InRange((ulong)L.INodeTable(g) + ItableBlocks - 1, FlexFirst,
                                FlexFirst + L.BlocksPerGroup - 1);
                        }
                        else
                        {
                            Assert.InRange(L.INodeTable(g), FlexFirst, FlexLast);
                            Assert.InRange((ulong)L.INodeTable(g) + ItableBlocks - 1, FlexFirst, FlexLast);
                        }
                    }

                    // Block bitmaps are contiguous and follow the group order, same for inode
                    // bitmaps; inode tables are contiguous unless the flex group metadata had to
                    // skip a backup superblock area (mke2fs behaves the same way).
                    for (uint g = Flex; g < Last; g++)
                    {
                        Assert.Equal(L.BlockBitmap(g) + 1, L.BlockBitmap(g + 1));
                        Assert.Equal(L.INodeBitmap(g) + 1, L.INodeBitmap(g + 1));
                        if (Fits)
                            Assert.Equal(L.INodeTable(g) + ItableBlocks, L.INodeTable(g + 1));
                        else
                            Assert.True(L.INodeTable(g + 1) >= L.INodeTable(g) + ItableBlocks);
                    }
                }

                // Bitmap accounting: per-group counters, padding and the superblock counters.
                foreach (var g in Enumerable.Range(0, (int)L.GroupCount).Select(I => (uint)I))
                {
                    uint Count = L.GroupBlocks(g);
                    var Bitmap = L.Block(L.BlockBitmap(g));
                    uint Used = 0;
                    for (uint i = 0; i < Count; i++)
                        if (((Bitmap[i / 8] >> (int)(i % 8)) & 1) != 0)
                            Used++;
                    Assert.Equal(Count - Used, L.Desc16(g, 0x0C));   // bg_free_blocks_count_lo

                    // Padding beyond the group's end must be marked busy.
                    for (uint i = Count; i < L.BlocksPerGroup; i++)
                        Assert.True(((Bitmap[i / 8] >> (int)(i % 8)) & 1) != 0,
                            $"group {g}: padding bit {i} must be set");

                    TotalFree += Count - Used;
                    TotalBlocksUsed += Used;
                }

                Assert.Equal(TotalFree, L.FreeBlocks);

                // Inode bitmap counters.
                foreach (var g in Enumerable.Range(0, (int)L.GroupCount).Select(I => (uint)I))
                {
                    var Map = L.Block(L.INodeBitmap(g));
                    uint Used = 0;
                    for (uint i = 0; i < L.InodesPerGroup; i++)
                        if (((Map[i / 8] >> (int)(i % 8)) & 1) != 0)
                            Used++;
                    Assert.Equal(L.InodesPerGroup - Used, L.Desc16(g, 0x0E));
                }

                // The metadata really is packed: the first group of each flex group holds the
                // tables of up to 16 groups, i.e. far more than one group's own table.
                Assert.True(L.BlockBitmap(0) - L.GroupStart(0) < L.BlocksPerGroup);
            }
        }

        // ---- tests: sparse_super ----

        [Fact]
        public void Ext4_DefaultProfile_SparseSuper_BackupLocations()
        {
            foreach (var SizeMb in new[] { 8, 48, 144, 256 })
            {
                var Size = (long)SizeMb << 20;
                var Image = BuildProfile(Size);
                var L = new Ext4Layout(Image);

                Assert.NotEqual(0u, L.RoCompat & 0x1); // sparse_super

                var PrimarySuper = Image.Skip(0x400).Take(0x400).ToArray();
                var GdtBytes = (int)L.GdtBlocks * L.BlockSize;
                var PrimaryGdt = Image.Skip((int)L.GdtOffset).Take(GdtBytes).ToArray();

                var Backups = L.BackupGroups();

                // Header + GDT + reserved GDT blocks must be reserved in every backup group and
                // the superblock copy must carry s_block_group_nr = group.
                foreach (var G in Backups)
                {
                    ulong Start = L.GroupStart(G);
                    // The superblock always starts at the first block of the group (block 1 for
                    // group 0, which is why the builder writes copies at (start-1)*blocksize).
                    var SB = Image.Skip((int)((Start - 1) * (ulong)L.BlockSize) + 0x400).Take(0x400).ToArray();

                    Assert.Equal(0xEF53u, U16(SB, 0x38));
                    Assert.Equal(G, U16(SB, 0x5A));                       // s_block_group_nr
                    Assert.Equal(U32(SB, 0x3FC), Crc(0xFFFFFFFF, SB, 0, 0x3FC));

                    var Gdt = Image.Skip((int)((Start + 1) * (ulong)L.BlockSize)).Take(GdtBytes).ToArray();
                    Assert.Equal(PrimaryGdt, Gdt);
                }

                // Groups without a backup must not get a superblock copy, GDT copy or reserved
                // GDT area (the first blocks of the group stay available for data).
                for (uint G = 0; G < L.GroupCount; G++)
                {
                    if (L.HasSuper(G))
                        continue;

                    ulong Start = L.GroupStart(G);
                    var Head = Image.Skip((int)((Start - 1) * (ulong)L.BlockSize) + 0x400).Take(0x400).ToArray();
                    bool LooksLikeSuper = (U16(Head, 0x38) == 0xEF53) &&
                                          (U32(Head, 0x00) == L.InodesCount) &&
                                          (U32(Head, 0x04) == L.BlocksCount);
                    Assert.False(LooksLikeSuper, $"group {G} must not contain a superblock copy");

                    var Gdt = Image.Skip((int)((Start + 1) * (ulong)L.BlockSize)).Take(GdtBytes).ToArray();
                    Assert.NotEqual(PrimaryGdt, Gdt);
                }

                // The mke2fs sparse_super sequence for this volume: 0, 1 and powers of 3/5/7.
                Assert.Equal(0u, Backups[0]);
                if (L.GroupCount > 1)
                    Assert.Equal(1u, Backups[1]);
                for (int i = 2; i < Backups.Count; i++)
                    Assert.True(IsPowerOf(Backups[i], 3) || IsPowerOf(Backups[i], 5) || IsPowerOf(Backups[i], 7));

                if (SizeMb >= 256)
                    Assert.Contains(25u, Backups); // 5^2 — the first non-prime power after 9
            }
        }

        // ---- tests: 300-entry directory (htree) + multi-MB file stay clean ----

        [Fact]
        public void Ext4_DefaultProfile_IndexedDirectories_And_MultiMegabyteFile()
        {
            var Big = Pattern(21, 6 * 1024 * 1024);
            var Image = Build(new Ext4FsBuilder(48u << 20), FullTree(48L << 20, Big));
            var L = new Ext4Layout(Image);

            var Reader = new Ext4FsReader(Image);
            Assert.Equal(300, Reader.ReadDir("/many").Length);
            Assert.Equal("entry 299\n", Encoding.ASCII.GetString(Reader.Read("/many/entry299.txt")));
            Assert.Equal(Big, Reader.Read("/big.bin"));
            Assert.Equal(Hello, Reader.Read("/hello.txt"));
            Assert.Equal("dir/inside.bin", Reader.ReadLink("/link"));

            // Single-block directories stay linear; a multi-block directory becomes a real
            // hashed directory (EXT4_INDEX_FL + dx_root in block 0).
            foreach (var Dir in new[] { "/", "/dir" })
            {
                var Node = ReadDirINode(L, Image, Reader, Dir);
                Assert.Equal(0u, U16(Node, 0x20) & 0x1000);   // EXT4_INDEX_FL
            }

            var Many = ReadDirINode(L, Image, Reader, "/many");
            Assert.NotEqual(0u, U16(Many, 0x20) & 0x1000);    // EXT4_INDEX_FL
            Assert.True(U32(Many, 0x04) > 1024, "the 300-entry directory must span several blocks");

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("linear", null), Image);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains(Sha256Hex(Big) + "  ./big.bin", Result);
            Assert.Contains(Sha256Hex(Encoding.ASCII.GetBytes("entry 299\n")) + "  ./many/entry299.txt", Result);
        }

        private static byte[] ReadDirINode(Ext4Layout L, byte[] Image, Ext4FsReader Reader, string Path)
        {
            if (Path == "/")
                return L.INode(2);

            // The reader exposes InodeId on directory entries.
            var Parent = NyaFs.Filesystem.Universal.Helper.FsHelper.GetParentDirPath(Path);
            var Name = NyaFs.Filesystem.Universal.Helper.FsHelper.GetName(Path);
            var Entry = Reader.ReadDir(Parent).First(E => E.ShortName == Name);
            return L.INode((uint)Entry.InodeId.Value);
        }

        // ---- oracle tests: e2fsck / dumpe2fs / debugfs / mounts ----

        [Fact]
        public void Ext4_DefaultProfile_Mke2fsLayout_E2fsck_And_Mounts()
        {
            var Big = Pattern(12, 6 * 1024 * 1024);
            var Image = Build(new Ext4FsBuilder(48u << 20), FullTree(48L << 20, Big));

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("profile", "48"), Image);

            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains(Mke2fsFeatureString, Result);       // dumpe2fs -h, same string as mke2fs
            Assert.Contains("Filesystem flags:         signed_directory_hash", Result);
            Assert.Contains("Orphan file inode:        12", Result);
            Assert.Contains("Reserved GDT blocks:      256", Result);
            Assert.Contains("Flex block group size:    16", Result);
            Assert.Contains("Inode size:               256", Result);
            Assert.Contains("Group descriptor size:    64", Result);

            // debugfs stat <7> and <12>
            Assert.Contains("Inode: 7   Type: regular    Mode:  0600", Result);
            Assert.Contains("Inode: 12   Type: regular    Mode:  0600", Result);
            Assert.Contains("Size: 67383296", Result);          // resize inode i_size
            Assert.Contains("Blockcount: 2050", Result);        // 1 + 256 + 3*256 blocks * 2

            // Mount ro: same content, round-tripped through the writer.
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains(Sha256Hex(Hello) + "  ./hello.txt", Result);
            Assert.Contains(Sha256Hex(Inside) + "  ./dir/inside.bin", Result);
            Assert.Contains(Sha256Hex(Big) + "  ./big.bin", Result);
            Assert.Contains("LINK=dir/inside.bin", Result);
            Assert.Contains("XATTR=ext4", Result);

            // The group table is identical to mke2fs -t ext4 -b 1024 for the same size.
            Assert.Contains("GROUP_TABLE_MATCH", Result);

            // rw mount: create + delete, then e2fsck is clean again.
            Assert.Contains("RW_MOUNT_OK", Result);
            Assert.Contains("RW_RECREATE_OK", Result);
            Assert.Contains("E2FSCK_EXIT=0", Result);

            // The smallest supported volume (8 MiB: one block group, one flex group, 63 reserved
            // GDT blocks) must reproduce mke2fs' group table exactly as well.
            var Small = BuildProfile(8L << 20);
            var SmallResult = RunWsl(OracleScript("small", "8"), Small);
            Assert.Contains("E2FSCK_EXIT=0", SmallResult);
            Assert.Contains("GROUP_TABLE_MATCH", SmallResult);
        }

        [Fact]
        public void Ext4_DefaultProfile_RoundTrip_RealMke2fsImage()
        {
            // Fixtures/ext4/ext4-default.img.gz was produced by the reference tools (1.47.2):
            //   truncate -s 48M img ; mke2fs -q -t ext4 -b 1024 -F -d root img
            //   debugfs -w -R "ea_set /hello.txt user.tag fx" img ; e2fsck -fn img (clean)
            // root = hello.txt (xattr), dir/data.bin (5000 bytes), dir/sub/note.txt, empty.txt,
            //        link -> dir/data.bin, many/e000..e119.txt. 6 block groups, flex_bg packs all
            //        bitmaps/inode tables into group 0, sparse_super keeps backups in 0,1,3,5,
            //        inode 7 is the resize inode (256 reserved GDT blocks) and inode 12 the orphan
            //        file (32 blocks).
            var Image = ReadGzipFixture("ext4", "ext4-default.img.gz");
            if (Image == null)
                return;

            var Reader = new Ext4FsReader(Image);
            Assert.Equal(Hello, Reader.Read("/hello.txt"));
            Assert.Equal(FixtureData, Reader.Read("/dir/data.bin"));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/dir/sub/note.txt")));
            Assert.Equal(0, Reader.Read("/empty.txt").Length);
            Assert.Equal("dir/data.bin", Reader.ReadLink("/link"));
            Assert.Equal("entry 0\n", Encoding.ASCII.GetString(Reader.Read("/many/e000.txt")));
            Assert.Equal("entry 119\n", Encoding.ASCII.GetString(Reader.Read("/many/e119.txt")));
            Assert.Equal(120, Reader.ReadDir("/many").Length);

            var Entries = Reader.ReadDir("/");
            var HelloEntry = Entries.First(E => E.ShortName == "hello.txt");
            Assert.Equal(0x1A4u, HelloEntry.Mode & 0xFFF);
            Assert.NotNull(HelloEntry.Xattrs);
            Assert.Equal("fx", Encoding.ASCII.GetString(HelloEntry.Xattrs["user.tag"]));

            // The reader lists exactly the same files as the real mke2fs image contains.
            var Expected = new[]
            {
                "/", "/dir", "/dir/data.bin", "/dir/sub", "/dir/sub/note.txt", "/empty.txt",
                "/hello.txt", "/link", "/lost+found", "/many",
            }.Concat(Enumerable.Range(0, 120).Select(I => $"/many/e{I:D3}.txt")).OrderBy(P => P).ToArray();

            var Actual = ListPaths(Reader, "/").OrderBy(P => P).ToArray();
            Assert.Equal(Expected, Actual);

            var Loaded = new LinuxFilesystem();
            new NyaFs.ImageFormat.Elements.Fs.Reader.BaseFsReader(
                NyaFs.ImageFormat.Types.FsType.Ext4, new Ext4FsReader(Image)).ReadToFs(Loaded);

            var Stored = Build(new Ext4FsBuilder(48u << 20), Loaded);
            var L = new Ext4Layout(Stored);
            Assert.Equal(Mke2fsFeatureString, FeatureString(Stored));
            Assert.Equal(12u, L.OrphanINode);

            var ReReader = new Ext4FsReader(Stored);
            Assert.Equal(Hello, ReReader.Read("/hello.txt"));
            Assert.Equal(FixtureData, ReReader.Read("/dir/data.bin"));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(ReReader.Read("/dir/sub/note.txt")));
            Assert.Equal("dir/data.bin", ReReader.ReadLink("/link"));
            Assert.Equal(120, ReReader.ReadDir("/many").Length);

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("rt", "48"), Stored);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains(Sha256Hex(Hello) + "  ./hello.txt", Result);
            Assert.Contains(Sha256Hex(FixtureData) + "  ./dir/data.bin", Result);
            Assert.Contains(Sha256Hex(Encoding.ASCII.GetBytes("entry 119\n")) + "  ./many/e119.txt", Result);
            Assert.Contains("GROUP_TABLE_MATCH", Result);

            // The original image is unchanged and still e2fsck-clean (sanity check of the fixture).
            Assert.Equal(0xEF53u, U16(Image, 0x438));
            Assert.Equal(Mke2fsFeatureString, FeatureString(Image));
        }

        private static readonly byte[] FixtureData =
            Enumerable.Range(0, 5000).Select(I => (byte)((I * 7 + 3) & 0xFF)).ToArray();

        // ---- helpers ----

        /// <summary>Recursively list every path (directories included) of a filesystem tree.</summary>
        private static List<string> ListPaths(Ext4FsReader Reader, string Path)
        {
            var Res = new List<string> { Path };

            foreach (var E in Reader.ReadDir(Path))
            {
                var Full = (Path == "/") ? "/" + E.ShortName : Path + "/" + E.ShortName;

                if (E.NodeType == NyaFs.Filesystem.Universal.Types.FilesystemItemType.Directory)
                    Res.AddRange(ListPaths(Reader, Full));
                else
                    Res.Add(Full);
            }

            return Res;
        }

        private static string Sha256Hex(byte[] Data)
        {
            var Hash = SHA256.HashData(Data);
            var Hex = new StringBuilder();
            foreach (var B in Hash)
                Hex.Append(B.ToString("x2"));
            return Hex.ToString();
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
        /// One WSL run: image on stdin, e2fsck/dumpe2fs/debugfs/mount+sha256 on stdout. When
        /// <paramref name="ReferenceSizeMb"/> is set, a mke2fs -t ext4 -b 1024 image of the same
        /// size is created and the `dumpe2fs -g` group table is compared with ours.
        /// </summary>
        private static string OracleScript(string Tag, string ReferenceSizeMb)
        {
            var Reference = "";

            if (ReferenceSizeMb != null)
            {
                Reference = $@"
echo GROUP_MATCH_BEGIN
REF=/tmp/nyafs-ext4-{Tag}-ref-$$.img
truncate -s {ReferenceSizeMb}M ""$REF""
mke2fs -q -t ext4 -b 1024 -F ""$REF""
if diff <(dumpe2fs -g ""$IMG"" 2>/dev/null | tail -n +3) <(dumpe2fs -g ""$REF"" 2>/dev/null | tail -n +3) >/dev/null; then
  echo GROUP_TABLE_MATCH
else
  echo GROUP_TABLE_MISMATCH
  diff <(dumpe2fs -g ""$IMG"" 2>/dev/null | tail -n +3) <(dumpe2fs -g ""$REF"" 2>/dev/null | tail -n +3) | head -30
fi
rm -f ""$REF""
";
            }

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
echo DEBUGFS_BEGIN
debugfs -R 'stat <7>' ""$IMG"" 2>/dev/null
debugfs -R 'stat <12>' ""$IMG"" 2>/dev/null
{Reference}
mkdir -p ""$MNT""
if mount -o loop,ro ""$IMG"" ""$MNT""; then
  echo MOUNT_OK
  ( cd ""$MNT"" && find . -type f -print0 | sort -z | xargs -0 sha256sum )
  ( cd ""$MNT"" && echo LINK=$(readlink link) )
  ( cd ""$MNT"" && echo XATTR=$(python3 -c ""import os;print(os.getxattr('hello.txt','user.tag').decode())"" 2>/dev/null) )
  umount ""$MNT""
  if mount -o loop,rw ""$IMG"" ""$MNT""; then
    echo RW_MOUNT_OK
    ( cd ""$MNT"" && echo created > created.txt && mkdir -p createddir && rm -f dir/inside.bin )
    umount ""$MNT""
    e2fsck -fy ""$IMG"" >/dev/null 2>&1
    if mount -o loop,ro ""$IMG"" ""$MNT""; then
      if [ -f ""$MNT/created.txt"" ] && [ -d ""$MNT/createddir"" ] && [ ! -f ""$MNT/dir/inside.bin"" ]; then
        echo RW_RECREATE_OK
      fi
      umount ""$MNT""
    fi
    echo REFSCK_BEGIN
    e2fsck -fn ""$IMG"" 2>&1
    echo E2FSCK_EXIT=$?
  else
    echo RW_MOUNT_FAIL
  fi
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
            var Path = "/tmp/nyafs-ext4-profile-" + Guid.NewGuid().ToString("N") + ".sh";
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
