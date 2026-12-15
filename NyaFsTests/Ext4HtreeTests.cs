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

namespace NyaFsTests
{
    /// <summary>
    /// ext4 dir_index (htree) writing and reading.
    ///
    /// The writer converts a directory into a hashed B-tree as soon as its dirents no longer fit
    /// one block: block 0 becomes a `dx_root` (fake "."/".." dirents + dx_root_info + dx_entry
    /// array), the names move into leaf blocks and, when more than 123 leaves are needed, a
    /// `dx_node` level is inserted. Entries are hashed with s_def_hash_version = 1 (half_md4,
    /// signed) and s_hash_seed, each index block carries the metadata_csum `dx_tail`.
    ///
    /// Everything is checked twice: against an independent re-implementation of the on-disk
    /// structures/crc32c/half_md4 below and, when WSL with e2fsprogs 1.47.2 is available, against
    /// e2fsck / debugfs / loop mounts (including e2fsck -D and a read-write mount).
    /// </summary>
    public class Ext4HtreeTests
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

        private static uint U16(byte[] D, long O) => (uint)(D[O] | (D[O + 1] << 8));
        private static uint U32(byte[] D, long O) => (uint)(D[O] | (D[O + 1] << 8) | (D[O + 2] << 16) | (D[O + 3] << 24));

        // ---- independent half_md4 (e2fsprogs ext2fs_dirhash, signed variant) ----

        private static readonly uint[] Md4DefaultSeed = { 0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476 };

        private static uint Rotl(uint V, int S) => (V << S) | (V >> (32 - S));

        private static uint Md4F(uint X, uint Y, uint Z) => Z ^ (X & (Y ^ Z));
        private static uint Md4G(uint X, uint Y, uint Z) => (X & Y) + ((X ^ Y) & Z);
        private static uint Md4H(uint X, uint Y, uint Z) => X ^ Y ^ Z;

        private static void Str2HashBuf(byte[] Msg, int Offset, int Len, uint[] Buf, int Num)
        {
            uint Pad = (uint)Len | ((uint)Len << 8);
            Pad |= Pad << 16;

            uint Val = Pad;
            int Count = Math.Min(Len, Num * 4);
            int Out = 0;

            for (int i = 0; i < Count; i++)
            {
                int C = (sbyte)Msg[Offset + i];
                Val = unchecked((uint)C + (Val << 8));

                if ((i % 4) == 3)
                {
                    Buf[Out++] = Val;
                    Val = Pad;
                    Num--;
                }
            }

            if (--Num >= 0)
                Buf[Out++] = Val;

            while (--Num >= 0)
                Buf[Out++] = Pad;
        }

        private static void HalfMd4(uint[] Buf, uint[] In)
        {
            const uint K2 = 0x5A827999;
            const uint K3 = 0x6ED9EBA1;

            uint A = Buf[0], B = Buf[1], C = Buf[2], D = Buf[3];

            A = Rotl(unchecked(A + Md4F(B, C, D) + In[0]), 3);
            D = Rotl(unchecked(D + Md4F(A, B, C) + In[1]), 7);
            C = Rotl(unchecked(C + Md4F(D, A, B) + In[2]), 11);
            B = Rotl(unchecked(B + Md4F(C, D, A) + In[3]), 19);
            A = Rotl(unchecked(A + Md4F(B, C, D) + In[4]), 3);
            D = Rotl(unchecked(D + Md4F(A, B, C) + In[5]), 7);
            C = Rotl(unchecked(C + Md4F(D, A, B) + In[6]), 11);
            B = Rotl(unchecked(B + Md4F(C, D, A) + In[7]), 19);

            A = Rotl(unchecked(A + Md4G(B, C, D) + In[1] + K2), 3);
            D = Rotl(unchecked(D + Md4G(A, B, C) + In[3] + K2), 5);
            C = Rotl(unchecked(C + Md4G(D, A, B) + In[5] + K2), 9);
            B = Rotl(unchecked(B + Md4G(C, D, A) + In[7] + K2), 13);
            A = Rotl(unchecked(A + Md4G(B, C, D) + In[0] + K2), 3);
            D = Rotl(unchecked(D + Md4G(A, B, C) + In[2] + K2), 5);
            C = Rotl(unchecked(C + Md4G(D, A, B) + In[4] + K2), 9);
            B = Rotl(unchecked(B + Md4G(C, D, A) + In[6] + K2), 13);

            A = Rotl(unchecked(A + Md4H(B, C, D) + In[3] + K3), 3);
            D = Rotl(unchecked(D + Md4H(A, B, C) + In[7] + K3), 9);
            C = Rotl(unchecked(C + Md4H(D, A, B) + In[2] + K3), 11);
            B = Rotl(unchecked(B + Md4H(C, D, A) + In[6] + K3), 15);
            A = Rotl(unchecked(A + Md4H(B, C, D) + In[1] + K3), 3);
            D = Rotl(unchecked(D + Md4H(A, B, C) + In[5] + K3), 9);
            C = Rotl(unchecked(C + Md4H(D, A, B) + In[0] + K3), 11);
            B = Rotl(unchecked(B + Md4H(C, D, A) + In[4] + K3), 15);

            Buf[0] = unchecked(Buf[0] + A);
            Buf[1] = unchecked(Buf[1] + B);
            Buf[2] = unchecked(Buf[2] + C);
            Buf[3] = unchecked(Buf[3] + D);
        }

        private static uint HalfMd4Hash(byte[] Name, uint[] Seed)
        {
            var Buf = new uint[4];
            bool Zero = (Seed == null) || ((Seed[0] | Seed[1] | Seed[2] | Seed[3]) == 0);
            Array.Copy(Zero ? Md4DefaultSeed : Seed, Buf, 4);

            var In = new uint[8];
            int Offset = 0;
            int Left = Name.Length;

            while (Left > 0)
            {
                Str2HashBuf(Name, Offset, Math.Min(Left, 32), In, 8);
                HalfMd4(Buf, In);
                Offset += 32;
                Left -= 32;
            }

            return Buf[1] & ~1u;
        }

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
            public readonly uint Seed;
            public readonly uint[] HashSeed;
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
                Seed = U32(Image, 0x670);
                GdtOffset = (long)(FirstDataBlock + 1) * BlockSize;

                HashSeed = new uint[4];
                for (int i = 0; i < 4; i++)
                    HashSeed[i] = U32(Image, 0x4EC + i * 4);
            }

            public long GroupOffset(uint Group) => GdtOffset + (long)Group * DescSize;

            public ulong INodeTable(uint Group) => U32(Image, GroupOffset(Group) + 8) | ((ulong)U32(Image, GroupOffset(Group) + 0x28) << 32);

            public byte[] Block(ulong Block) => Image.Skip(checked((int)(Block * (ulong)BlockSize))).Take(BlockSize).ToArray();

            public byte[] INode(uint Id)
            {
                var Group = (Id - 1) / InodesPerGroup;
                var Index = (Id - 1) % InodesPerGroup;
                var Offset = checked((int)(INodeTable(Group) * (ulong)BlockSize + Index * (ulong)InodeSize));
                return Image.Skip(Offset).Take(InodeSize).ToArray();
            }

            /// <summary>Physical blocks of an inode, in logical order (extents only).</summary>
            public List<ulong> Blocks(uint Id)
            {
                var Node = INode(Id);
                var Res = new List<ulong>();
                ReadExtentNode(Node, 0x28, Res);
                return Res;
            }

            private void ReadExtentNode(byte[] Node, int Offset, List<ulong> Out)
            {
                Assert.Equal(0xF30Au, U16(Node, Offset));
                int Entries = (int)U16(Node, Offset + 2);
                int Depth = (int)U16(Node, Offset + 6);

                for (int i = 0; i < Entries; i++)
                {
                    int E = Offset + 12 + i * 12;
                    if (Depth == 0)
                    {
                        uint Len = U16(Node, E + 4);
                        ulong Phys = U32(Node, E + 8) | ((ulong)U16(Node, E + 6) << 32);
                        for (uint b = 0; b < Len; b++)
                            Out.Add(Phys + b);
                    }
                    else
                    {
                        var Child = U32(Node, E + 4) | ((ulong)U16(Node, E + 8) << 32);
                        ReadExtentNode(Block(Child), 0, Out);
                    }
                }
            }
        }

        // ---- tree builders ----

        private static readonly byte[] Hello = Encoding.ASCII.GetBytes("hello htree\n");

        private static byte[] Build(IFilesystemBuilder Builder, LinuxFilesystem Fs)
        {
            BaseFsWriter.Populate(Builder, Fs);
            return Builder.GetFilesystemImage();
        }

        /// <summary>Root directory plus one subdirectory with <paramref name="Count"/> empty files.</summary>
        private static LinuxFilesystem ManyTree(long Size, string DirName, int Count, string Prefix = "e")
        {
            var Fs = new LinuxFilesystem { FsSize = Size };
            Fs.Fs.Root.Mode = 0x1ED;

            var Dir = new FDir(DirName, 0, 0, 0x1ED);
            for (int i = 0; i < Count; i++)
                Dir.Items.Add(new FFile($"{DirName}/{Prefix}{i}.txt", 0, 0, 0x1A4, Array.Empty<byte>()));

            Fs.Fs.Root.Items.Add(Dir);
            return Fs;
        }

        private static uint INodeOf(Layout L, Ext4FsReader Reader, string Path)
        {
            if (Path == "/")
                return 2;

            var Parent = NyaFs.Filesystem.Universal.Helper.FsHelper.GetParentDirPath(Path);
            var Name = NyaFs.Filesystem.Universal.Helper.FsHelper.GetName(Path);
            var Entry = Reader.ReadDir(Parent).First(E => E.ShortName == Name);
            return (uint)Entry.InodeId.Value;
        }

        // ---- structural verification of a single htree directory ----

        private sealed class HtreeInfo
        {
            public uint INode;
            public int Levels;
            public int Leaves;
            public int Nodes;
            public long Size;
            public long BlockCount;
        }

        /// <summary>
        /// Walk the on-disk htree of a directory: verify the dx_root/dx_node layout, the sorted
        /// dx_entry hashes (each index hash must equal the hash of the first name of its child),
        /// the dx_tail checksums and the per-leaf dirent tails.
        /// </summary>
        private static HtreeInfo VerifyHtree(Layout L, Ext4FsReader Reader, string Path, int ExpectedLevels, int ExpectedLeaves)
        {
            uint Ino = INodeOf(L, Reader, Path);
            var Node = L.INode(Ino);
            var Blocks = L.Blocks(Ino);

            Assert.True((U32(Node, 0x20) & 0x1000) != 0, $"{Path}: EXT4_INDEX_FL must be set");
            Assert.True((U32(Node, 0x20) & 0x80000) != 0, $"{Path}: extents");

            long Size = U32(Node, 0x04) | ((long)U32(Node, 0x6C) << 32);
            Assert.Equal((long)Blocks.Count * L.BlockSize, Size);
            Assert.Equal(Blocks.Count * (L.BlockSize / 512), (long)U32(Node, 0x1C));

            var Root = L.Block(Blocks[0]);
            Assert.Equal(Ino, U32(Root, 0));
            Assert.Equal(12u, U16(Root, 4));
            Assert.Equal(1u, (uint)Root[6]);
            Assert.Equal(2u, (uint)Root[7]);
            Assert.Equal((byte)'.', Root[8]);
            Assert.Equal((uint)(L.BlockSize - 12), U16(Root, 16));
            Assert.Equal(2u, (uint)Root[18]);
            Assert.Equal(2u, (uint)Root[19]);
            Assert.Equal((byte)'.', Root[20]);
            Assert.Equal((byte)'.', Root[21]);

            Assert.Equal(0u, U32(Root, 24));           // dx_root_info.reserved_zero
            Assert.Equal(1u, (uint)Root[28]);          // hash_version = half_md4
            Assert.Equal(8u, (uint)Root[29]);          // info_length
            Assert.Equal((uint)ExpectedLevels, (uint)Root[30]);
            Assert.Equal(0u, (uint)Root[31]);          // unused_flags

            int RootLimit = (L.BlockSize - 32 - 8) / 8;
            int NodeLimit = (L.BlockSize - 8 - 8) / 8;

            int RootCount = (int)U16(Root, 0x22);
            Assert.Equal((uint)RootLimit, U16(Root, 0x20));
            VerifyDxTail(L, Root, Ino, U32(Node, 0x64), 32, RootCount);

            var Info = new HtreeInfo
            {
                INode = Ino,
                Levels = ExpectedLevels,
                Leaves = ExpectedLeaves,
                Nodes = (ExpectedLevels == 0) ? 0 : RootCount,
                Size = Size,
                BlockCount = Blocks.Count
            };

            if (ExpectedLevels == 0)
            {
                // Every root entry points at a leaf; the leaves cover the whole directory.
                Assert.Equal(ExpectedLeaves, RootCount);
                Assert.Equal(Blocks.Count, 1 + RootCount);

                var Seen = new HashSet<int>();
                uint Previous = 0;
                for (int i = 0; i < RootCount; i++)
                {
                    var Block = (int)U32(Root, 0x20 + i * 8 + 4);
                    Assert.InRange(Block, 1, Blocks.Count - 1);
                    Assert.True(Seen.Add(Block), $"{Path}: leaf block {Block} referenced twice");

                    uint Hash = (i == 0) ? 0 : U32(Root, 0x20 + i * 8);
                    Assert.True((Hash & 1) == 0, $"{Path}: dx hash {i} must be even");
                    Assert.True(Hash >= Previous, $"{Path}: dx hashes must be non-decreasing");
                    Previous = Hash;

                    CheckLeaf(L, L.Block(Blocks[Block]), Ino, U32(Node, 0x64), (i == 0) ? null : Hash);
                }

                Assert.Equal(Blocks.Count - 1, Seen.Count);
                return Info;
            }

            // One extra index level (the writer never needs three levels for these volumes).
            Assert.Equal(1, ExpectedLevels);

            int Nodes = (ExpectedLeaves + NodeLimit - 1) / NodeLimit;
            Assert.Equal(Nodes, RootCount);
            Assert.Equal(Blocks.Count, 1 + Nodes + ExpectedLeaves);

            // Both our writer and the kernel allocate node/leaf blocks in allocation order, so
            // the logical block pointers are not necessarily sequential: require every block to
            // be referenced exactly once instead.
            var SeenBlocks = new HashSet<int>();
            var LeafBase = 0;
            uint RootPrevious = 0;

            for (int n = 0; n < RootCount; n++)
            {
                int NodeBlock = (int)U32(Root, 0x20 + n * 8 + 4);
                Assert.InRange(NodeBlock, 1, Blocks.Count - 1);
                Assert.True(SeenBlocks.Add(NodeBlock), $"{Path}: index block {NodeBlock} referenced twice");

                uint Hash = (n == 0) ? 0 : U32(Root, 0x20 + n * 8);
                Assert.True(Hash >= RootPrevious, $"{Path}: root dx hashes must be non-decreasing");
                RootPrevious = Hash;

                var DxNode = L.Block(Blocks[NodeBlock]);
                Assert.Equal(0u, U32(DxNode, 0));
                Assert.Equal((uint)L.BlockSize, U16(DxNode, 4));
                Assert.Equal(0u, (uint)DxNode[6]);
                Assert.Equal(0u, (uint)DxNode[7]);
                Assert.Equal((uint)NodeLimit, U16(DxNode, 8));

                int Count = (int)U16(DxNode, 10);
                Assert.InRange(Count, 1, NodeLimit);
                VerifyDxTail(L, DxNode, Ino, U32(Node, 0x64), 8, Count);

                uint NodePrevious = 0;
                for (int k = 0; k < Count; k++)
                {
                    var Block = (int)U32(DxNode, 8 + k * 8 + 4);
                    Assert.InRange(Block, 1, Blocks.Count - 1);
                    Assert.True(SeenBlocks.Add(Block), $"{Path}: leaf block {Block} referenced twice");

                    uint LeafHash = (k == 0) ? 0 : U32(DxNode, 8 + k * 8);
                    Assert.True(LeafHash >= NodePrevious, $"{Path}: node dx hashes must be non-decreasing");
                    NodePrevious = LeafHash;

                    CheckLeaf(L, L.Block(Blocks[Block]), Ino, U32(Node, 0x64), (k == 0) ? null : LeafHash);
                }

                LeafBase += Count;
            }

            Assert.Equal(ExpectedLeaves, LeafBase);
            Assert.Equal(Blocks.Count - 1, SeenBlocks.Count);
            return Info;
        }

        /// <summary>dx_tail at entries + limit*8: DT_RESERVED (4 bytes, stale/zero) + crc32c.</summary>
        private static void VerifyDxTail(Layout L, byte[] Buf, uint Ino, uint Generation, int CountOffset, int Count)
        {
            int Tail = Buf.Length - 8;

            var DxCrc = CrcLe32(CrcLe32(L.Seed, Ino), Generation);
            DxCrc = Crc(DxCrc, Buf, 0, CountOffset + Count * 8);
            DxCrc = Crc(DxCrc, Buf, Tail, 4);
            DxCrc = CrcLe32(DxCrc, 0);

            Assert.Equal(DxCrc, U32(Buf, Tail + 4));
        }

        /// <summary>
        /// Check one leaf: the first name hash must equal the dx_entry hash of this leaf and the
        /// dirent tail checksum must be valid.
        /// </summary>
        private static void CheckLeaf(Layout L, byte[] Block, uint Ino, uint Generation, uint? ExpectedHash)
        {
            int Offset = 0;
            uint First = 0;
            bool HasFirst = false;

            while (Offset + 8 <= L.BlockSize)
            {
                var EntryInode = U32(Block, Offset);
                if (EntryInode == 0)
                    break;

                int RecLen = (int)U16(Block, Offset + 4);
                int NameLen = Block[Offset + 6];
                Assert.InRange(RecLen, 8, L.BlockSize - Offset);
                Assert.InRange(NameLen, 0, 255);

                var Name = new byte[NameLen];
                Array.Copy(Block, Offset + 8, Name, 0, NameLen);

                if (!HasFirst)
                {
                    First = HalfMd4Hash(Name, L.HashSeed);
                    HasFirst = true;
                }

                Offset += RecLen;
            }

            Assert.True(HasFirst, "a leaf block must contain at least one name");

            // Index entry 0 carries the countlimit in its hash field (the kernel/e2fsck treat it
            // as the implicit hash 0); every other index entry must hold the real first hash.
            if (ExpectedHash.HasValue)
                Assert.Equal(ExpectedHash.Value, First);

            int Tail = L.BlockSize - 12;
            Assert.Equal(0u, U32(Block, Tail));
            Assert.Equal(12u, U16(Block, Tail + 4));
            Assert.Equal(0u, (uint)Block[Tail + 6]);
            Assert.Equal(0xDEu, (uint)Block[Tail + 7]);
            Assert.Equal(Crc(CrcLe32(CrcLe32(L.Seed, Ino), Generation), Block, 0, Tail), U32(Block, Tail + 8));
        }

        // ---- tests: entry counts / linear vs indexed ----

        [Fact]
        public void Ext4_Htree_DirectorySizes_LinearThenIndexed()
        {
            long Size = 8L << 20;
            var Fs = new LinuxFilesystem { FsSize = Size };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4, Hello));

            var Counts = new[] { 0, 1, 2, 10, 100, 500 };
            foreach (var Count in Counts)
            {
                var Dir = new FDir($"d{Count}", 0, 0, 0x1ED);
                for (int i = 0; i < Count; i++)
                    Dir.Items.Add(new FFile($"d{Count}/name{i}.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
                Fs.Fs.Root.Items.Add(Dir);
            }

            // Boundary: the names alone fit into one 1012-byte block, but together with "." and
            // ".." the directory needs a second block, so it becomes a one-leaf htree.
            var Edge = new FDir("edge", 0, 0, 0x1ED);
            for (int i = 0; i < 50; i++)
                Edge.Items.Add(new FFile($"edge/e{i:D11}", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(Edge);

            var Image = Build(new Ext4FsBuilder((uint)Size), Fs);
            var L = new Layout(Image);
            var Reader = new Ext4FsReader(Image);

            Assert.Equal(Hello, Reader.Read("/hello.txt"));
            Assert.Equal(0u, U32(L.INode(2), 0x20) & 0x1000); // the root itself fits one block

            Assert.Equal(50, Reader.ReadDir("/edge").Length);
            Assert.True((U32(L.INode(INodeOf(L, Reader, "/edge")), 0x20) & 0x1000) != 0,
                "a directory that overflows one block only because of ./.. must still be indexed");
            var EdgeInfo = VerifyHtree(L, Reader, "/edge", 0, 1);
            Assert.Equal(1, EdgeInfo.Leaves);
            Assert.Equal(2, EdgeInfo.BlockCount);

            foreach (var Count in Counts)
            {
                var Path = $"/d{Count}";
                var Entries = Reader.ReadDir(Path);
                Assert.Equal(Count, Entries.Length);
                Assert.Equal(
                    Enumerable.Range(0, Count).Select(i => $"name{i}.txt").OrderBy(N => N).ToArray(),
                    Entries.Select(E => E.ShortName).OrderBy(N => N).ToArray());

                var Ino = INodeOf(L, Reader, Path);
                var Node = L.INode(Ino);
                bool Indexed = (U32(Node, 0x20) & 0x1000) != 0;

                if (Count <= 10)
                {
                    Assert.False(Indexed, $"{Path} must stay a linear directory");
                    Assert.Equal((uint)L.BlockSize, U32(Node, 0x04));
                    continue;
                }

                Assert.True(Indexed, $"{Path} must be an indexed (htree) directory");
                int Leaves = (int)(U32(Node, 0x04) / L.BlockSize) - 1;
                var Info = VerifyHtree(L, Reader, Path, 0, Leaves);
                Assert.True(Info.Leaves >= 2);
            }

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("sizes", "d500"), Image);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains("COUNT_D500=502", Result);
        }

        // ---- tests: root-level and node-level trees ----

        [Fact]
        public void Ext4_Htree_RootLevel_5000Entries()
        {
            long Size = 48L << 20;
            var Image = Build(new Ext4FsBuilder((uint)Size), ManyTree(Size, "big", 5000));
            var L = new Layout(Image);
            var Reader = new Ext4FsReader(Image);

            var Entries = Reader.ReadDir("/big");
            Assert.Equal(5000, Entries.Length);

            var Actual = Entries.Select(E => E.ShortName).OrderBy(N => N, StringComparer.Ordinal).ToArray();
            var Expected = Enumerable.Range(0, 5000).Select(i => $"e{i}.txt").OrderBy(N => N, StringComparer.Ordinal).ToArray();
            Assert.Equal(Expected, Actual);

            var Ino = INodeOf(L, Reader, "/big");
            var Node = L.INode(Ino);
            int Blocks = (int)(U32(Node, 0x04) / L.BlockSize);
            Assert.True(Blocks > 50, $"a 5000-entry directory must use many blocks, got {Blocks}");

            var Info = VerifyHtree(L, Reader, "/big", 0, Blocks - 1);
            Assert.Equal(0, Info.Levels);
            Assert.True(Info.Leaves <= 123);
            Assert.Equal(Blocks - 1, Info.Leaves);

            // Spot-check lookups through the reader.
            Assert.Empty(Reader.Read("/big/e0.txt"));
            Assert.Empty(Reader.Read("/big/e4999.txt"));
            Assert.Equal(5000, Reader.ReadDir("/big").Length);
        }

        [Fact]
        public void Ext4_Htree_TwoLevels_20000Entries()
        {
            long Size = 128L << 20;
            var Image = Build(new Ext4FsBuilder((uint)Size), ManyTree(Size, "huge", 20000));
            var L = new Layout(Image);
            var Reader = new Ext4FsReader(Image);

            var Entries = Reader.ReadDir("/huge");
            Assert.Equal(20000, Entries.Length);

            var Actual = Entries.Select(E => E.ShortName).OrderBy(N => N, StringComparer.Ordinal).ToArray();
            var Expected = Enumerable.Range(0, 20000).Select(i => $"e{i}.txt").OrderBy(N => N, StringComparer.Ordinal).ToArray();
            Assert.Equal(Expected, Actual);

            var Ino = INodeOf(L, Reader, "/huge");
            var Node = L.INode(Ino);
            int Blocks = (int)(U32(Node, 0x04) / L.BlockSize);
            int Leaves = Blocks - 1;
            Assert.True(Leaves > 123, "the 20000-entry directory must not fit a single index level");

            var Root = L.Block(L.Blocks(Ino)[0]);
            int Levels = Root[30];
            int Nodes = (int)U16(Root, 0x22);
            Leaves -= Nodes;

            Assert.Equal(1, Levels);
            var Info = VerifyHtree(L, Reader, "/huge", 1, Leaves);
            Assert.Equal(Nodes, Info.Nodes);
            Assert.True(Nodes >= 2);

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("huge", "huge"), Image, 1800000);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("Indirect levels: 1", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains("COUNT_HUGE=20002", Result);
            Assert.Contains("HUGE_FIRST_OK=1", Result);
            Assert.Contains("HUGE_LAST_OK=1", Result);
            Assert.Contains("D_FSCK_EXIT=0", Result);
        }

        // ---- tests: long and UTF-8 names ----

        [Fact]
        public void Ext4_Htree_LongAndUnicodeNames()
        {
            long Size = 8L << 20;
            var Fs = new LinuxFilesystem { FsSize = Size };
            Fs.Fs.Root.Mode = 0x1ED;

            var Names = new List<string>();
            for (int i = 0; i < 300; i++)
                Names.Add("long" + new string((char)('a' + (i % 26)), 200) + i.ToString("D4"));

            for (int i = 0; i < 40; i++)
                Names.Add($"файл{i:D2}.bin");

            for (int i = 0; i < 20; i++)
                Names.Add($"日本語{i:D2}.txt");

            for (int i = 0; i < 20; i++)
                Names.Add($"emoji-{i:D2}-😀.dat");

            // A 255-byte name and a few near the limit.
            Names.Add("n" + new string('z', 254));
            Names.Add(new string('q', 255));

            var Dir = new FDir("names", 0, 0, 0x1ED);
            foreach (var Name in Names)
                Dir.Items.Add(new FFile($"names/{Name}", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(Dir);

            var Image = Build(new Ext4FsBuilder((uint)Size), Fs);
            var L = new Layout(Image);
            var Reader = new Ext4FsReader(Image);

            var Entries = Reader.ReadDir("/names");
            Assert.Equal(Names.Count, Entries.Length);
            Assert.Equal(
                Names.OrderBy(N => N, StringComparer.Ordinal).ToArray(),
                Entries.Select(E => E.ShortName).OrderBy(N => N, StringComparer.Ordinal).ToArray());

            var Node = L.INode(INodeOf(L, Reader, "/names"));
            Assert.True((U32(Node, 0x20) & 0x1000) != 0);

            int Leaves = (int)(U32(Node, 0x04) / L.BlockSize) - 1;
            VerifyHtree(L, Reader, "/names", 0, Leaves);

            // Every name must also be resolvable through the reader's path lookup.
            foreach (var Name in new[] { Names[0], Names[299], Names[300], Names[340], Names[360], Names[^2], Names[^1] })
                Assert.NotNull(Reader.ReadDir("/names").FirstOrDefault(E => E.ShortName == Name));

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("names", "names"), Image);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains("COUNT_NAMES=" + (Names.Count + 2), Result);
            Assert.Contains("LONG_OK=1", Result);
        }

        // ---- tests: inline_data still inlines small directories ----

        [Fact]
        public void Ext4_Htree_WorksWithInlineData()
        {
            long Size = 8L << 20;

            var Fs = new LinuxFilesystem { FsSize = Size };
            Fs.Fs.Root.Mode = 0x1ED;

            var Small = new FDir("inline", 0, 0, 0x1ED);
            for (int i = 0; i < 4; i++)
                Small.Items.Add(new FFile($"inline/i{i}.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(Small);

            var Linear = new FDir("linear", 0, 0, 0x1ED);
            for (int i = 0; i < 30; i++)
                Linear.Items.Add(new FFile($"linear/n{i:D2}.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(Linear);

            var Big = new FDir("big", 0, 0, 0x1ED);
            for (int i = 0; i < 500; i++)
                Big.Items.Add(new FFile($"big/e{i}.txt", 0, 0, 0x1A4, Array.Empty<byte>()));
            Fs.Fs.Root.Items.Add(Big);

            var Image = Build(new Ext4FsBuilder((uint)Size, true), Fs);
            var L = new Layout(Image);
            var Reader = new Ext4FsReader(Image);

            // Tiny directory: still inline (no block at all).
            var Inline = L.INode(INodeOf(L, Reader, "/inline"));
            Assert.True((U32(Inline, 0x20) & 0x10000000) != 0, "/inline must stay inline");
            Assert.Equal(0u, U32(Inline, 0x20) & 0x1000);
            Assert.Equal(4, Reader.ReadDir("/inline").Length);

            // 30 short names still fit one block: converted out of the inode, but linear.
            var LinearINode = L.INode(INodeOf(L, Reader, "/linear"));
            Assert.Equal(0u, U32(LinearINode, 0x20) & 0x10000000);
            Assert.Equal(0u, U32(LinearINode, 0x20) & 0x1000);
            Assert.Equal((uint)L.BlockSize, U32(LinearINode, 0x04));
            Assert.Equal(30, Reader.ReadDir("/linear").Length);

            // 500 names: inline -> linear -> htree.
            var BigINode = L.INode(INodeOf(L, Reader, "/big"));
            Assert.Equal(0u, U32(BigINode, 0x20) & 0x10000000);
            Assert.True((U32(BigINode, 0x20) & 0x1000) != 0);
            Assert.Equal(500, Reader.ReadDir("/big").Length);

            VerifyHtree(L, Reader, "/big", 0, (int)(U32(BigINode, 0x04) / L.BlockSize) - 1);

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("inline", "big"), Image);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains("COUNT_BIG=502", Result);
        }

        // ---- tests: oracle (e2fsck / debugfs / e2fsck -D / mounts) ----

        [Fact]
        public void Ext4_Htree_Oracle_E2fsck_Debugfs_E2fsckD_And_RwMount()
        {
            long Size = 48L << 20;

            var Fs = new LinuxFilesystem { FsSize = Size };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("hello.txt", 0, 0, 0x1A4, Hello));

            var Big = new FDir("big", 0, 0, 0x1ED);
            for (int i = 0; i < 5000; i++)
            {
                var Content = (i % 100 == 0) ? Encoding.ASCII.GetBytes($"payload {i}\n") : Array.Empty<byte>();
                Big.Items.Add(new FFile($"big/e{i}.txt", 0, 0, 0x1A4, Content));
            }
            Fs.Fs.Root.Items.Add(Big);

            var Image = Build(new Ext4FsBuilder((uint)Size), Fs);

            // The writer's own view first: all names, every content identical.
            var Reader = new Ext4FsReader(Image);
            Assert.Equal(5000, Reader.ReadDir("/big").Length);
            Assert.Equal("payload 4900\n", Encoding.ASCII.GetString(Reader.Read("/big/e4900.txt")));
            Assert.Equal(Hello, Reader.Read("/hello.txt"));

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("oracle", "big"), Image);

            // e2fsck must accept the image before and after the directory optimiser ran.
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.True(Result.Contains("D_EXIT=0") || Result.Contains("D_EXIT=1"),
                "e2fsck -D must finish without errors (0 = unchanged, 1 = directories reindexed)");
            Assert.Contains("D_FSCK_EXIT=0", Result);

            // debugfs sees a two-level-free hashed directory: INDEX_FL + dx_root.
            Assert.Contains("Flags: 0x81000", Result);
            Assert.Contains("Root node dump:", Result);
            Assert.Contains("Hash Version: 1", Result);
            Assert.Contains("Info length: 8", Result);
            Assert.Contains("Indirect levels: 0", Result);

            // Mounted read-only: same number of names and every name resolves.
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains("COUNT_BIG=5002", Result);
            Assert.Contains("MISSING=0", Result);
            Assert.Contains("CONTENT_OK=1", Result);

            // Read-write mount inside the indexed directory, then e2fsck again.
            Assert.Contains("RW_MOUNT_OK", Result);
            Assert.Contains("RW_RECREATE_OK", Result);
            Assert.Contains("RW_FSCK_EXIT=0", Result);
            Assert.Contains("D_COUNT_BIG=5002", Result);
        }

        // ---- tests: reading a kernel-created indexed image ----

        [Fact]
        public void Ext4_Htree_ReadsKernelCreatedImage_And_RoundTrips()
        {
            // Fixtures/ext4/ext4-htree.img.gz was created in WSL with e2fsprogs 1.47.2 and the
            // 6.18 kernel:
            //   truncate -s 32M ; mke2fs -q -t ext4 -b 1024 ; mount -o loop rw
            //   for i in 0..1499: echo "entry i" > /big/e$i.txt   (kernel builds the htree)
            //   /big/sub/note.txt, /utf8/{привет,日本語,plain}.txt ; umount ; e2fsck -fn (clean)
            var Image = ReadGzipFixture("ext4", "ext4-htree.img.gz");
            if (Image == null)
                return;

            var Reader = new Ext4FsReader(Image);
            var L = new Layout(Image);

            // The kernel really indexed /big.
            var Node = L.INode(INodeOf(L, Reader, "/big"));
            Assert.True((U32(Node, 0x20) & 0x1000) != 0, "the fixture /big must be indexed");

            // The independent verifier (crc32c, half_md4, dx layout) must accept the kernel's own
            // htree as well: this cross-checks our hash/tail/index conventions against e2fsprogs
            // and the Linux kernel rather than only against our writer.
            var FixtureBlocks = L.Blocks(INodeOf(L, Reader, "/big"));
            var FixtureRoot = L.Block(FixtureBlocks[0]);
            Assert.Equal(0, (int)FixtureRoot[30]);
            VerifyHtree(L, Reader, "/big", 0, (int)U16(FixtureRoot, 0x22));

            var Entries = Reader.ReadDir("/big");
            Assert.Equal(1501, Entries.Length);
            Assert.Equal(
                Enumerable.Range(0, 1500).Select(i => $"e{i}.txt").OrderBy(N => N, StringComparer.Ordinal).ToArray(),
                Entries.Where(E => E.ShortName != "sub").Select(E => E.ShortName).OrderBy(N => N, StringComparer.Ordinal).ToArray());

            Assert.Equal("entry 0\n", Encoding.ASCII.GetString(Reader.Read("/big/e0.txt")));
            Assert.Equal("entry 999\n", Encoding.ASCII.GetString(Reader.Read("/big/e999.txt")));
            Assert.Equal("entry 1499\n", Encoding.ASCII.GetString(Reader.Read("/big/e1499.txt")));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(Reader.Read("/big/sub/note.txt")));

            // The reader enumerates the index instead of the raw blocks: no dx metadata leaks in.
            Assert.DoesNotContain(Entries, E => E.ShortName.Length == 0);
            Assert.DoesNotContain(Entries, E => E.InodeId == 0);

            Assert.Equal("hello\n", Encoding.ASCII.GetString(Reader.Read("/utf8/привет.txt")));
            Assert.Equal("world\n", Encoding.ASCII.GetString(Reader.Read("/utf8/日本語.txt")));
            Assert.Equal("plain\n", Encoding.ASCII.GetString(Reader.Read("/utf8/plain.txt")));

            // load -> store -> read: same tree, same contents, and e2fsck still clean.
            var Loaded = new LinuxFilesystem();
            new NyaFs.ImageFormat.Elements.Fs.Reader.BaseFsReader(
                NyaFs.ImageFormat.Types.FsType.Ext4, new Ext4FsReader(Image)).ReadToFs(Loaded);

            var Stored = Build(new Ext4FsBuilder(32u << 20), Loaded);
            var ReReader = new Ext4FsReader(Stored);

            Assert.Equal(1501, ReReader.ReadDir("/big").Length);
            Assert.Equal("entry 1499\n", Encoding.ASCII.GetString(ReReader.Read("/big/e1499.txt")));
            Assert.Equal("nested\n", Encoding.ASCII.GetString(ReReader.Read("/big/sub/note.txt")));
            Assert.Equal("hello\n", Encoding.ASCII.GetString(ReReader.Read("/utf8/привет.txt")));

            var StoredLayout = new Layout(Stored);
            var StoredNode = StoredLayout.INode(INodeOf(StoredLayout, ReReader, "/big"));
            Assert.True((U32(StoredNode, 0x20) & 0x1000) != 0, "the rebuilt /big must be indexed again");

            foreach (var Name in new[] { "e0.txt", "e777.txt", "e1499.txt" })
            {
                Assert.Equal(
                    Sha256Hex(Reader.Read("/big/" + Name)),
                    Sha256Hex(ReReader.Read("/big/" + Name)));
            }

            if (!OracleAvailable())
                return;

            var Result = RunWsl(OracleScript("fixture", "big"), Stored);
            Assert.Contains("E2FSCK_EXIT=0", Result);
            Assert.Contains("MOUNT_OK", Result);
            Assert.Contains("MISSING=3500", Result); // the fixture only has e0..e1499
        }

        // ---- helpers: fixtures / hashes / WSL oracle ----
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
        /// One WSL run: the image on stdin, then e2fsck / debugfs / e2fsck -D on a copy / ro and rw
        /// loop mounts with per-name lookups on stdout. <paramref name="Dir"/> selects the indexed
        /// directory debugfs inspects and the read-write mount edits.
        /// </summary>
        private static string OracleScript(string Tag, string Dir)
        {
            var Upper = Dir.ToUpperInvariant();

            return $@"
IMG=/tmp/nyafs-htree-{Tag}-$$.img
MNT=/tmp/nyafs-htree-{Tag}-$$.mnt
DIR={Dir}
UPPER={Upper}
cat > ""$IMG""
chmod 644 ""$IMG""
echo E2FSCK_BEGIN
e2fsck -fn ""$IMG"" 2>&1
echo E2FSCK_EXIT=$?
echo STAT_BEGIN
debugfs -R ""stat /$DIR"" ""$IMG"" 2>/dev/null
echo HTREE_BEGIN
debugfs -R ""htree /$DIR"" ""$IMG"" 2>/dev/null | head -40
echo DUMPE2FS_BEGIN
dumpe2fs -h ""$IMG"" 2>/dev/null | grep -E 'Default directory hash|Directory Hash Seed|Filesystem features'
mkdir -p ""$MNT""
if mount -o loop,ro ""$IMG"" ""$MNT""; then
  echo MOUNT_OK
  echo COUNT_$UPPER=$(ls -f ""$MNT/$DIR"" | wc -l)
  if [ -d ""$MNT/big"" ]; then
    MISSING=0
    for i in $(seq 0 4999); do
      if [ -e ""$MNT/big/e$i.txt"" ]; then :; else MISSING=$((MISSING+1)); fi
    done
    echo MISSING=$MISSING
    if [ ""$(cat ""$MNT/big/e4900.txt"" 2>/dev/null)"" = ""payload 4900"" ]; then echo CONTENT_OK=1; else echo CONTENT_OK=0; fi
  fi
  if [ -d ""$MNT/huge"" ]; then
    [ -e ""$MNT/huge/e19999.txt"" ] && echo HUGE_LAST_OK=1 || echo HUGE_LAST_OK=0
    [ -e ""$MNT/huge/e0.txt"" ] && echo HUGE_FIRST_OK=1 || echo HUGE_FIRST_OK=0
  fi
  if [ -d ""$MNT/names"" ]; then
    LONGNAME=""n$(printf 'z%.0s' $(seq 1 254))""
    [ -e ""$MNT/names/$LONGNAME"" ] && echo LONG_OK=1 || echo LONG_OK=0
  fi
  umount ""$MNT""
  cp ""$IMG"" ""$IMG.d""
  e2fsck -fyD ""$IMG.d"" >/dev/null 2>&1
  echo D_EXIT=$?
  e2fsck -fn ""$IMG.d"" 2>&1
  echo D_FSCK_EXIT=$?
  debugfs -R ""stat /$DIR"" ""$IMG.d"" 2>/dev/null | head -4
  debugfs -R ""htree /$DIR"" ""$IMG.d"" 2>/dev/null | head -12
  if mount -o loop,ro ""$IMG.d"" ""$MNT""; then
    echo D_COUNT_$UPPER=$(ls -f ""$MNT/$DIR"" | wc -l)
    umount ""$MNT""
  fi
  rm -f ""$IMG.d""
  if mount -o loop,rw ""$IMG"" ""$MNT""; then
    echo RW_MOUNT_OK
    ( cd ""$MNT/$DIR"" && echo created > zz_created.txt && rm -f e1.txt && mkdir -p zzdir && echo x > zzdir/x.txt )
    umount ""$MNT""
    e2fsck -fn ""$IMG"" 2>&1
    echo RW_FSCK_EXIT=$?
    if mount -o loop,ro ""$IMG"" ""$MNT""; then
      if [ -f ""$MNT/$DIR/zz_created.txt"" ] && [ -d ""$MNT/$DIR/zzdir"" ] && [ ! -f ""$MNT/$DIR/e1.txt"" ]; then
        echo RW_RECREATE_OK
      fi
      umount ""$MNT""
    fi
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

        private static string RunWsl(string Script, byte[] Stdin, int TimeoutMs = 900000)
        {
            // The repository is checked out with CRLF on Windows (core.autocrlf=true),
            // but bash must receive LF; otherwise every command keeps a trailing '\r'.
            Script = Script.Replace("\r\n", "\n").Replace("\r", "");
            var Path = "/tmp/nyafs-htree-" + Guid.NewGuid().ToString("N") + ".sh";
            var Write = Run("wsl", "-e bash -c \"cat > " + Path + "\"", Encoding.UTF8.GetBytes(Script), 60000);
            if (Write == null)
                return null;

            var Result = Run("wsl", "-e bash " + Path, Stdin, TimeoutMs);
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
