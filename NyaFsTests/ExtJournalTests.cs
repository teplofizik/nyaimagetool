using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NyaFs.Filesystem.Ext2;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using Xunit;
using FDir = NyaFs.Filesystem.Universal.Items.Dir;
using FFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsTests
{
    /// <summary>
    /// JBD2 journal replay for ext3/ext4 (in-memory overlay, source image unchanged):
    /// clean journals, checksum v3 + 64-bit tags + UUID skipping + escaped blocks,
    /// no-checksum legacy journals, revoke blocks, uncommitted tail, checksum failures.
    /// </summary>
    public class ExtJournalTests
    {
        private const uint Jbd2Magic = 0xC03B3998;

        private static uint Crc32c(uint Crc, byte[] Data, int Offset, int Length)
        {
            for (int I = 0; I < Length; I++)
            {
                Crc ^= Data[Offset + I];
                for (int B = 0; B < 8; B++)
                    Crc = ((Crc & 1) != 0) ? ((Crc >> 1) ^ 0x82F63B78) : (Crc >> 1);
            }
            return Crc;
        }

        private static uint Crc32c(uint Crc, byte[] Data) => Crc32c(Crc, Data, 0, Data.Length);

        private static uint U16(byte[] D, long O) => (uint)(D[O] | (D[O + 1] << 8));
        private static uint U32(byte[] D, long O) =>
            (uint)(D[O] | (D[O + 1] << 8) | (D[O + 2] << 16) | (D[O + 3] << 24));

        private static void W16(byte[] D, long O, uint V)
        {
            D[O] = (byte)V;
            D[O + 1] = (byte)(V >> 8);
        }

        private static void W32(byte[] D, long O, uint V)
        {
            D[O] = (byte)V;
            D[O + 1] = (byte)(V >> 8);
            D[O + 2] = (byte)(V >> 16);
            D[O + 3] = (byte)(V >> 24);
        }

        private static void WBe16(byte[] D, int O, uint V)
        {
            D[O] = (byte)(V >> 8);
            D[O + 1] = (byte)V;
        }

        private static void WBe32(byte[] D, int O, uint V)
        {
            D[O] = (byte)(V >> 24);
            D[O + 1] = (byte)(V >> 16);
            D[O + 2] = (byte)(V >> 8);
            D[O + 3] = (byte)V;
        }

        private static void WBe64(byte[] D, int O, ulong V)
        {
            WBe32(D, O, (uint)(V >> 32));
            WBe32(D, O + 4, (uint)V);
        }

        private static uint Be32(byte[] D, int O) =>
            (uint)((D[O] << 24) | (D[O + 1] << 16) | (D[O + 2] << 8) | D[O + 3]);

        private static byte[] Fill(byte V, int Length)
        {
            var Res = new byte[Length];
            for (int I = 0; I < Length; I++) Res[I] = V;
            return Res;
        }

        private sealed class Layout
        {
            public readonly int BlockSize;
            public readonly int InodeSize;
            public readonly int DescSize;
            public readonly uint InodesPerGroup;
            public readonly uint BlocksPerGroup;
            public readonly uint FirstDataBlock;
            public readonly uint BlocksCount;
            public readonly long GdtOffset;
            public readonly byte[] Image;

            public Layout(byte[] Image)
            {
                this.Image = Image;
                Assert.Equal(0xEF53u, U16(Image, 0x438));
                BlockSize = 1024 << (int)U32(Image, 0x418);
                InodeSize = (int)U16(Image, 0x458);
                DescSize = (int)U16(Image, 0x4FE);
                if (DescSize == 0) DescSize = 32;
                InodesPerGroup = U32(Image, 0x428);
                BlocksPerGroup = U32(Image, 0x420);
                FirstDataBlock = U32(Image, 0x414);
                BlocksCount = U32(Image, 0x404);
                GdtOffset = (long)(FirstDataBlock + 1) * BlockSize;
            }

            public long GroupOffset(uint Group) => GdtOffset + (long)Group * DescSize;

            public ulong INodeTable(uint Group)
            {
                long O = GroupOffset(Group);
                ulong Res = U32(Image, O + 8);
                if (DescSize >= 0x2C)
                    Res |= (ulong)U32(Image, O + 0x28) << 32;
                return Res;
            }

            public long INodeOffset(uint Id)
            {
                uint Group = (Id - 1) / InodesPerGroup;
                uint Index = (Id - 1) % InodesPerGroup;
                return (long)INodeTable(Group) * BlockSize + (long)Index * InodeSize;
            }

            public byte[] INode(uint Id)
            {
                var Res = new byte[InodeSize];
                Array.Copy(Image, INodeOffset(Id), Res, 0, InodeSize);
                return Res;
            }
        }

        private static LinuxFilesystem BuildFs(byte[] A, byte[] B)
        {
            var Fs = new LinuxFilesystem { FsSize = 8L << 20 };
            Fs.Fs.Root.Mode = 0x1ED;
            Fs.Fs.Root.Items.Add(new FFile("a.bin", 0, 0, 0x1A4, A));
            Fs.Fs.Root.Items.Add(new FFile("b.bin", 0, 0, 0x1A4, B));
            return Fs;
        }

        private static byte[] BuildImage(byte[] A, byte[] B)
        {
            var Builder = new Ext4FsBuilder(8u << 20);
            BaseFsWriter.Populate(Builder, BuildFs(A, B));
            return Builder.GetFilesystemImage();
        }

        private static byte[] BuildExt3Image(byte[] A, byte[] B)
        {
            var Builder = new Ext3FsBuilder(8u << 20);
            BaseFsWriter.Populate(Builder, BuildFs(A, B));
            return Builder.GetFilesystemImage();
        }

        private static ulong ResolveExtentZero(Layout L, byte[] INode, out uint INodeNumber)
        {
            INodeNumber = 0;
            Assert.Equal(0x80000u, U32(INode, 0x20) & 0x80000u);
            Assert.Equal(0xF30Au, U16(INode, 0x28));
            Assert.Equal(0u, U16(INode, 0x28 + 6)); // depth 0
            int Entries = (int)U16(INode, 0x28 + 2);
            for (int I = 0; I < Entries; I++)
            {
                int E = 0x28 + 12 + I * 12;
                uint L0 = U32(INode, E);
                int Len = (int)U16(INode, E + 4);
                if (Len > 32768) Len -= 32768;
                if (L0 == 0 && Len > 0)
                    return U32(INode, E + 8) | ((ulong)U16(INode, E + 6) << 32);
            }
            Assert.Fail("no logical block 0 extent");
            return 0;
        }

        private static ulong FileBlockZero(Layout L, uint INodeNumber)
        {
            var INode = L.INode(INodeNumber);
            if ((U32(INode, 0x20) & 0x80000u) != 0)
                return ResolveExtentZero(L, INode, out _);

            // classic ext2/ext3 direct block 0
            return U32(INode, 0x28);
        }

        private static uint ReadPtr(byte[] Image, Layout L, uint Block, uint Index)
        {
            if (Block == 0) return 0;
            return U32(Image, (long)Block * L.BlockSize + (long)Index * 4);
        }

        private static ulong JournalBlockPhysical(Layout L, uint LogicalBlock)
        {
            var JournalINode = L.INode(8);
            if ((U32(JournalINode, 0x20) & 0x80000u) == 0)
            {
                uint Ptr(int I) => U32(JournalINode, 0x28 + I * 4);
                if (LogicalBlock < 12)
                    return Ptr((int)LogicalBlock);

                int Per = L.BlockSize / 4;
                uint N = LogicalBlock - 12;
                if (N < (uint)Per)
                    return ReadPtr(L.Image, L, Ptr(12), N);

                N -= (uint)Per;
                if (N < (uint)(Per * Per))
                {
                    uint Mid = ReadPtr(L.Image, L, Ptr(13), N / (uint)Per);
                    return ReadPtr(L.Image, L, Mid, N % (uint)Per);
                }

                Assert.Fail($"journal logical block {LogicalBlock} uses triple indirect (not needed in tests)");
                return 0;
            }

            Assert.Equal(0x80000u, U32(JournalINode, 0x20) & 0x80000u);
            Assert.Equal(0xF30Au, U16(JournalINode, 0x28));
            Assert.Equal(0u, U16(JournalINode, 0x28 + 6));
            int Entries = (int)U16(JournalINode, 0x28 + 2);
            for (int I = 0; I < Entries; I++)
            {
                int E = 0x28 + 12 + I * 12;
                uint L0 = U32(JournalINode, E);
                int Len = (int)U16(JournalINode, E + 4);
                if (Len > 32768) Len -= 32768;
                if (LogicalBlock >= L0 && LogicalBlock < (uint)(L0 + Len))
                {
                    ulong Phys = U32(JournalINode, E + 8) | ((ulong)U16(JournalINode, E + 6) << 32);
                    return Phys + (LogicalBlock - L0);
                }
            }
            Assert.Fail($"journal logical block {LogicalBlock} is not mapped");
            return 0;
        }

        private static uint RootInodeOf(byte[] Image, string Name)
        {
            var R = new Ext4FsReader(Image);
            return (uint)R.ReadDir("/").Single(E => E.ShortName == Name).InodeId.Value;
        }

        private static void WriteJournalBlock(Layout L, uint LogicalBlock, byte[] Data)
        {
            int Off = checked((int)(JournalBlockPhysical(L, LogicalBlock) * (ulong)L.BlockSize));
            Array.Copy(Data, 0, L.Image, Off, L.BlockSize);
        }

        private static byte[] ReadJournalBlock(Layout L, uint LogicalBlock)
        {
            var Res = new byte[L.BlockSize];
            int Off = checked((int)(JournalBlockPhysical(L, LogicalBlock) * (ulong)L.BlockSize));
            Array.Copy(L.Image, Off, Res, 0, L.BlockSize);
            return Res;
        }

        private static void SetNeedsRecovery(byte[] Image)
        {
            uint Incompat = U32(Image, 0x400 + 0x60);
            W32(Image, 0x400 + 0x60, Incompat | 0x4u);
            uint Calc = Crc32c(0xFFFFFFFF, Image, 0x400, 0x3FC);
            W32(Image, 0x400 + 0x3FC, Calc);
        }

        private sealed class JournalWriter
        {
            private readonly Layout L;
            private readonly bool CsumV3;
            private readonly bool Has64;
            private readonly byte[] Uuid;
            private readonly uint Seed;
            public uint NextBlock;

            public JournalWriter(Layout L, bool CsumV3, bool Has64, uint StartBlock = 1, uint Sequence = 1)
            {
                this.L = L;
                this.CsumV3 = CsumV3;
                this.Has64 = Has64;

                int Bs = L.BlockSize;
                byte[] Sb = ReadJournalBlock(L, 0);
                Assert.Equal(Jbd2Magic, Be32(Sb, 0));

                Uuid = new byte[16];
                Array.Copy(Sb, 0x30, Uuid, 0, 16);
                if (Uuid.All(B => B == 0))
                    for (int I = 0; I < 16; I++) Uuid[I] = (byte)(0x50 + I);

                uint MaxLen = Be32(Sb, 0x10);
                Assert.True(MaxLen > 16);

                WBe32(Sb, 0, Jbd2Magic);
                WBe32(Sb, 4, 4); // V2
                WBe32(Sb, 0x0C, (uint)Bs);
                WBe32(Sb, 0x10, MaxLen);
                WBe32(Sb, 0x14, 1); // s_first
                WBe32(Sb, 0x18, Sequence); // s_sequence
                WBe32(Sb, 0x1C, StartBlock); // s_start
                WBe32(Sb, 0x24, 0);
                WBe32(Sb, 0x28, (CsumV3 ? 0x10u : 0u) | (Has64 ? 0x02u : 0u));
                WBe32(Sb, 0x2C, 0);
                Array.Copy(Uuid, 0, Sb, 0x30, 16);
                Sb[0x50] = (byte)(CsumV3 ? 4 : 0);
                Sb[0x51] = Sb[0x52] = Sb[0x53] = 0;

                if (CsumV3)
                {
                    WBe32(Sb, 0xFC, 0);
                    uint Crc = Crc32c(0xFFFFFFFF, Sb, 0, 0xFC);
                    Crc = Crc32c(Crc, new byte[4], 0, 4);
                    Crc = Crc32c(Crc, Sb, 0x100, 1024 - 0x100);
                    WBe32(Sb, 0xFC, Crc);
                    Seed = Crc32c(0xFFFFFFFF, Uuid, 0, 16);
                }

                WriteJournalBlock(L, 0, Sb);
                NextBlock = StartBlock;
            }

            private uint TagChecksum(uint Sequence, byte[] Data)
            {
                byte[] Seq = new byte[4];
                WBe32(Seq, 0, Sequence);
                uint Crc = Crc32c(Seed, Seq, 0, 4);
                return Crc32c(Crc, Data, 0, Data.Length);
            }

            private void WriteBlock(byte[] Data)
            {
                Assert.True(NextBlock < 1024);
                WriteJournalBlock(L, NextBlock++, Data);
            }

            private byte[] MakeCommit(uint Tid)
            {
                var Block = new byte[L.BlockSize];
                WBe32(Block, 0, Jbd2Magic);
                WBe32(Block, 4, 2);
                WBe32(Block, 8, Tid);
                if (CsumV3)
                {
                    Block[0x0C] = 4;
                    Block[0x0D] = 4;
                    WBe32(Block, 0x10, 0);
                    uint Crc = Crc32c(Seed, Block);
                    WBe32(Block, 0x10, Crc);
                }
                return Block;
            }

            public void WriteTransaction(uint Tid, params (ulong Block, byte[] Data, bool Escape)[] Writes)
            {
                int Bs = L.BlockSize;
                var Desc = new byte[Bs];
                WBe32(Desc, 0, Jbd2Magic);
                WBe32(Desc, 4, 1);
                WBe32(Desc, 8, Tid);

                int Pos = 12;
                var Stored = new List<byte[]>();

                for (int I = 0; I < Writes.Length; I++)
                {
                    var W = Writes[I];
                    uint Flags = 0;
                    if (I != 0) Flags |= 0x2; // SAME_UUID
                    if (I == Writes.Length - 1) Flags |= 0x8; // LAST_TAG
                    if (W.Escape) Flags |= 0x1;

                    var Data = new byte[Bs];
                    Array.Copy(W.Data, Data, Math.Min(W.Data.Length, Bs));
                    if (W.Escape)
                    {
                        // On-disk escaped copy has the leading JBD2 magic zeroed.
                        Data[0] = Data[1] = Data[2] = Data[3] = 0;
                    }
                    Stored.Add(Data);

                    if (CsumV3)
                    {
                        WBe32(Desc, Pos, (uint)(W.Block & 0xFFFFFFFFUL));
                        WBe32(Desc, Pos + 4, Flags);
                        WBe32(Desc, Pos + 8, (uint)(W.Block >> 32));
                        WBe32(Desc, Pos + 12, TagChecksum(Tid, Data));
                        Pos += 16;
                    }
                    else
                    {
                        WBe32(Desc, Pos, (uint)(W.Block & 0xFFFFFFFFUL));
                        WBe16(Desc, Pos + 4, 0);
                        WBe16(Desc, Pos + 6, Flags);
                        if (Has64)
                        {
                            WBe32(Desc, Pos + 8, (uint)(W.Block >> 32));
                            Pos += 12;
                        }
                        else
                        {
                            Pos += 8;
                        }
                    }

                    if ((Flags & 0x2) == 0)
                    {
                        Array.Copy(Uuid, 0, Desc, Pos, 16);
                        Pos += 16;
                    }
                }

                if (CsumV3)
                {
                    WBe32(Desc, Bs - 4, 0);
                    uint Crc = Crc32c(Seed, Desc);
                    WBe32(Desc, Bs - 4, Crc);
                }

                WriteBlock(Desc);
                foreach (var S in Stored)
                    WriteBlock(S);
                WriteBlock(MakeCommit(Tid));
            }

            public void WriteRevoke(uint Tid, params ulong[] Blocks)
            {
                int Bs = L.BlockSize;
                var Revoke = new byte[Bs];
                WBe32(Revoke, 0, Jbd2Magic);
                WBe32(Revoke, 4, 5);
                WBe32(Revoke, 8, Tid);

                int RecordLength = Has64 ? 8 : 4;
                WBe32(Revoke, 12, (uint)(16 + Blocks.Length * RecordLength));
                for (int I = 0; I < Blocks.Length; I++)
                {
                    if (Has64)
                        WBe64(Revoke, 16 + I * 8, Blocks[I]);
                    else
                        WBe32(Revoke, 16 + I * 4, (uint)Blocks[I]);
                }

                if (CsumV3)
                {
                    WBe32(Revoke, Bs - 4, 0);
                    uint Crc = Crc32c(Seed, Revoke);
                    WBe32(Revoke, Bs - 4, Crc);
                }

                WriteBlock(Revoke);
                WriteBlock(MakeCommit(Tid));
            }

            /// <summary>Descriptor + data without a commit block (interrupted transaction).</summary>
            public void WriteUncommitted(uint Tid, ulong Block, byte[] Data)
            {
                int Bs = L.BlockSize;
                var Desc = new byte[Bs];
                WBe32(Desc, 0, Jbd2Magic);
                WBe32(Desc, 4, 1);
                WBe32(Desc, 8, Tid);

                var Stored = new byte[Bs];
                Array.Copy(Data, Stored, Math.Min(Data.Length, Bs));

                int Pos = 12;
                if (CsumV3)
                {
                    WBe32(Desc, Pos, (uint)(Block & 0xFFFFFFFFUL));
                    WBe32(Desc, Pos + 4, 0x8);
                    WBe32(Desc, Pos + 8, (uint)(Block >> 32));
                    WBe32(Desc, Pos + 12, TagChecksum(Tid, Stored));
                    Pos += 16;
                }
                else
                {
                    WBe32(Desc, Pos, (uint)(Block & 0xFFFFFFFFUL));
                    WBe16(Desc, Pos + 4, 0);
                    WBe16(Desc, Pos + 6, 0x8);
                    if (Has64)
                    {
                        WBe32(Desc, Pos + 8, (uint)(Block >> 32));
                        Pos += 12;
                    }
                    else
                    {
                        Pos += 8;
                    }
                }

                // The only tag has LAST_TAG and no SAME_UUID: UUID follows.
                Array.Copy(Uuid, 0, Desc, Pos, 16);
                Pos += 16;

                if (CsumV3)
                {
                    WBe32(Desc, Bs - 4, 0);
                    WBe32(Desc, Bs - 4, Crc32c(Seed, Desc));
                }

                WriteBlock(Desc);
                WriteBlock(Stored);
            }
        }

        private static (byte[] Image, Layout L, ulong ABlock, ulong BBlock, byte[] OldA, byte[] OldB) PrepareDirtyBase()
        {
            var OldA = Fill(0x41, 16);
            var OldB = Fill(0x42, 16);
            var Image = BuildImage(OldA, OldB);
            var L = new Layout(Image);
            var AIno = RootInodeOf(Image, "a.bin");
            var BIno = RootInodeOf(Image, "b.bin");
            var ABlock = FileBlockZero(L, AIno);
            var BBlock = FileBlockZero(L, BIno);
            Assert.NotEqual(0UL, ABlock);
            Assert.NotEqual(0UL, BBlock);
            return (Image, L, ABlock, BBlock, OldA, OldB);
        }

        [Fact]
        public void CleanExt4Journal_IsNotReplayed()
        {
            var Base = PrepareDirtyBase();
            var R = new Ext4FsReader(Base.Image);

            Assert.True(R.JournalPresent);
            Assert.False(R.JournalDirty);
            Assert.False(R.JournalReplayed);
            Assert.Equal(0, R.JournalReplayedBlocks);
            Assert.Null(R.JournalError);
            Assert.True(R.IsComplete);
            Assert.Equal(Base.OldA, R.Read("/a.bin"));
            Assert.Equal(Base.OldB, R.Read("/b.bin"));
        }

        [Fact]
        public void CsumV3Journal_ReplaysTransactionsWithUuidSkipAndEscape()
        {
            var Base = PrepareDirtyBase();
            var L = Base.L;
            var NewA = Fill(0x61, 16);

            // "new B" starts with the JBD2 magic, so the journal stores it escaped
            // (leading 4 bytes zeroed) and the tag carries JBD2_FLAG_ESCAPE.
            var NewB = Fill(0x62, 16);
            WBe32(NewB, 0, Jbd2Magic);

            var Jw = new JournalWriter(L, true, true);
            Jw.WriteTransaction(1, (Base.ABlock, NewA, false), (Base.BBlock, NewB, true));
            SetNeedsRecovery(Base.Image);

            var R = new Ext4FsReader(Base.Image);
            Assert.True(R.JournalPresent);
            Assert.True(R.JournalDirty);
            Assert.True(R.JournalReplayed, R.JournalError);
            Assert.Equal(2, R.JournalReplayedBlocks);
            Assert.Null(R.JournalError);
            Assert.True(R.IsComplete);

            Assert.Equal(NewA, R.Read("/a.bin"));
            Assert.Equal(NewB, R.Read("/b.bin"));
            Assert.True(R.VerifyMetadataChecksums(), string.Join(" | ", R.ChecksumErrors));

            // The source image was not modified by the replay.
            Assert.Equal(Base.OldA, Slice(Base.Image, (long)Base.ABlock * L.BlockSize, 16));
            Assert.Equal(Base.OldB, Slice(Base.Image, (long)Base.BBlock * L.BlockSize, 16));
        }

        [Fact]
        public void NoChecksumJournal_RevokeSemanticsAndUncommittedTail()
        {
            var Base = PrepareDirtyBase();
            var L = Base.L;
            var NewA1 = Fill(0x71, 16);
            var NewB1 = Fill(0x72, 16);
            var NewA3 = Fill(0x73, 16);

            var Jw = new JournalWriter(L, false, false);
            // tx 1 writes both blocks
            Jw.WriteTransaction(1, (Base.ABlock, NewA1, false), (Base.BBlock, NewB1, false));
            // tx 2 revokes A: the tx1 write of A must be skipped
            Jw.WriteRevoke(2, Base.ABlock);
            // tx 3 > revoke id writes A again: replay of tx3 must apply
            Jw.WriteTransaction(3, (Base.ABlock, NewA3, false));
            // tx 4 is interrupted (no commit): must be ignored, including its data block
            Jw.WriteUncommitted(4, Base.BBlock, Fill(0x7F, 16));
            SetNeedsRecovery(Base.Image);

            var R = new Ext4FsReader(Base.Image);
            Assert.True(R.JournalReplayed, R.JournalError);
            Assert.Equal(2, R.JournalReplayedBlocks); // tx1 B + tx3 A; tx1 A was revoked
            Assert.Null(R.JournalError);
            Assert.True(R.IsComplete);

            Assert.Equal(NewA3, R.Read("/a.bin"));
            Assert.Equal(NewB1, R.Read("/b.bin"));
        }

        [Fact]
        public void UncommittedOnlyJournal_ReplaysNothing()
        {
            var Base = PrepareDirtyBase();
            var Jw = new JournalWriter(Base.L, true, true);
            Jw.WriteUncommitted(1, Base.ABlock, Fill(0x65, 16));
            SetNeedsRecovery(Base.Image);

            var R = new Ext4FsReader(Base.Image);
            Assert.True(R.JournalDirty);
            Assert.True(R.JournalReplayed, R.JournalError);
            Assert.Equal(0, R.JournalReplayedBlocks);
            Assert.Null(R.JournalError);
            Assert.True(R.IsComplete);
            Assert.Equal(Base.OldA, R.Read("/a.bin"));
        }

        [Fact]
        public void JournalCanReplaceFilesystemSuperblock()
        {
            var Base = PrepareDirtyBase();
            var L = Base.L;
            // With 1 KiB blocks the superblock lives in filesystem block 1 (byte 1024).
            var NewSuperBlock = Slice(Base.Image, 0x400, L.BlockSize);

            // Change s_volume_name (0x78) and recompute s_checksum (0x3FC).
            var Name = Encoding.ASCII.GetBytes("JBD2TEST");
            for (int I = 0; I < 16; I++) NewSuperBlock[0x78 + I] = 0;
            Array.Copy(Name, 0, NewSuperBlock, 0x78, Name.Length);
            W32(NewSuperBlock, 0x3FC, Crc32c(0xFFFFFFFF, NewSuperBlock, 0, 0x3FC));

            var Jw = new JournalWriter(L, true, true);
            Jw.WriteTransaction(1, (1UL, NewSuperBlock, false));
            SetNeedsRecovery(Base.Image);

            var R = new Ext4FsReader(Base.Image);
            Assert.True(R.JournalReplayed, R.JournalError);
            Assert.Equal(1, R.JournalReplayedBlocks);
            Assert.Equal("JBD2TEST", R.Superblock.VolumeName.TrimEnd('\0'));
            Assert.True(R.IsComplete, string.Join(" | ", R.ChecksumErrors));

            // Source image still has the original (unedited) superblock label.
            Assert.NotEqual("JBD2TEST", Encoding.ASCII.GetString(Base.Image, 0x400 + 0x78, 8));
        }

        [Fact]
        public void Ext3ClassicJournal_ReplaysThroughBlockMap()
        {
            var OldA = Fill(0x31, 16);
            var OldB = Fill(0x32, 16);
            var Image = BuildExt3Image(OldA, OldB);
            var L = new Layout(Image);
            Assert.Equal(128, L.InodeSize);
            Assert.Equal(32, L.DescSize);

            var Clean = new Ext3FsReader(Image);
            uint AIno = (uint)Clean.ReadDir("/").Single(E => E.ShortName == "a.bin").InodeId.Value;
            ulong ABlock = FileBlockZero(L, AIno);
            Assert.NotEqual(0UL, ABlock);

            var NewA = Fill(0x33, 16);
            var Jw = new JournalWriter(L, false, false);
            Jw.WriteTransaction(1, (ABlock, NewA, false));
            SetNeedsRecovery(Image);

            var R = new Ext3FsReader(Image);
            Assert.True(R.JournalPresent);
            Assert.True(R.JournalDirty);
            Assert.True(R.JournalReplayed, R.JournalError);
            Assert.Equal(1, R.JournalReplayedBlocks);
            Assert.Null(R.JournalError);
            Assert.True(R.IsComplete);
            Assert.Equal(NewA, R.Read("/a.bin"));
            Assert.Equal(OldB, R.Read("/b.bin"));
            Assert.Equal(OldA, Slice(Image, (long)ABlock * L.BlockSize, 16));
        }

        [Fact]
        public void CorruptJournalChecksums_ReportIncompleteAndKeepOldData()
        {
            var Base = PrepareDirtyBase();
            var L = Base.L;
            var Jw = new JournalWriter(L, true, true);
            Jw.WriteTransaction(1, (Base.ABlock, Fill(0x61, 16), false));
            SetNeedsRecovery(Base.Image);

            // Superblock checksum (offset 0xFC inside journal block 0).
            var BadSb = (byte[])Base.Image.Clone();
            int SbOff = checked((int)(JournalBlockPhysical(L, 0) * (ulong)L.BlockSize));
            BadSb[SbOff + 0xFC] ^= 1;

            var R0 = new Ext4FsReader(BadSb);
            Assert.False(R0.IsComplete);
            Assert.NotNull(R0.JournalError);
            Assert.Contains("superblock checksum", R0.JournalError);
            Assert.Equal(Base.OldA, R0.Read("/a.bin"));

            // Descriptor block checksum is at journal logical block 1, last 4 bytes.
            var BadDesc = (byte[])Base.Image.Clone();
            int DescOff = checked((int)(JournalBlockPhysical(L, 1) * (ulong)L.BlockSize));
            BadDesc[DescOff + L.BlockSize - 1] ^= 1;

            var R1 = new Ext4FsReader(BadDesc);
            Assert.False(R1.IsComplete);
            Assert.NotNull(R1.JournalError);
            Assert.Contains("checksum", R1.JournalError);
            Assert.True(R1.JournalDirty);
            Assert.False(R1.JournalReplayed);
            Assert.Equal(0, R1.JournalReplayedBlocks);
            Assert.Equal(Base.OldA, R1.Read("/a.bin"));

            // Data block checksum is tied to the tag; journal logical block 2 is data.
            var BadData = (byte[])Base.Image.Clone();
            int DataOff = checked((int)(JournalBlockPhysical(L, 2) * (ulong)L.BlockSize));
            BadData[DataOff] ^= 1;

            var R2 = new Ext4FsReader(BadData);
            Assert.False(R2.IsComplete);
            Assert.NotNull(R2.JournalError);
            Assert.Contains("data checksum", R2.JournalError);
            Assert.False(R2.JournalReplayed);
            Assert.Equal(Base.OldA, R2.Read("/a.bin"));
        }

        private static byte[] Slice(byte[] Data, long Offset, int Length)
        {
            var Res = new byte[Length];
            Array.Copy(Data, Offset, Res, 0, Length);
            return Res;
        }
    }
}
