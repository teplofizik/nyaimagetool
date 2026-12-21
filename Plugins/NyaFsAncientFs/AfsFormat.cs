using System;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>One AFS block run: allocation group, 16-bit start and length.</summary>
    public sealed class AfsBlockRun
    {
        public int Group;
        public int Start;
        public int Len;

        public AfsBlockRun() { }
        public AfsBlockRun(int Group, int Start, int Len)
        {
            this.Group = Group;
            this.Start = Start;
            this.Len = Len;
        }

        public bool IsEmpty => Len == 0;

        public AfsBlockRun Clone() => new AfsBlockRun(Group, Start, Len);
    }

    /// <summary>AFS data stream: 12 direct runs, indirect and double-indirect runs.</summary>
    public sealed class AfsDataStream
    {
        public const int DirectCount = 12;

        public readonly AfsBlockRun[] Direct = new AfsBlockRun[DirectCount];
        public long MaxDirectRange;
        public AfsBlockRun Indirect = new AfsBlockRun();
        public long MaxIndirectRange;
        public AfsBlockRun DoubleIndirect = new AfsBlockRun();
        public long MaxDoubleIndirectRange;
        public long Size;

        public AfsDataStream()
        {
            for (int I = 0; I < DirectCount; I++)
                Direct[I] = new AfsBlockRun();
        }

        public static AfsDataStream Read(byte[] Data, int Offset, bool BigEndian)
        {
            var S = new AfsDataStream();
            for (int I = 0; I < DirectCount; I++)
                S.Direct[I] = AfsFormat.ReadRun(Data, Offset + I * 8, BigEndian);
            int P = Offset + DirectCount * 8;
            S.MaxDirectRange = AfsFormat.ReadI64(Data, P, BigEndian);
            S.Indirect = AfsFormat.ReadRun(Data, P + 8, BigEndian);
            S.MaxIndirectRange = AfsFormat.ReadI64(Data, P + 16, BigEndian);
            S.DoubleIndirect = AfsFormat.ReadRun(Data, P + 24, BigEndian);
            S.MaxDoubleIndirectRange = AfsFormat.ReadI64(Data, P + 32, BigEndian);
            S.Size = AfsFormat.ReadI64(Data, P + 40, BigEndian);
            return S;
        }

        public void Write(byte[] Data, int Offset, bool BigEndian = false)
        {
            for (int I = 0; I < DirectCount; I++)
                AfsFormat.WriteRun(Data, Offset + I * 8, Direct[I], BigEndian);
            int P = Offset + DirectCount * 8;
            AfsFormat.WriteI64(Data, P, MaxDirectRange, BigEndian);
            AfsFormat.WriteRun(Data, P + 8, Indirect, BigEndian);
            AfsFormat.WriteI64(Data, P + 16, MaxIndirectRange, BigEndian);
            AfsFormat.WriteRun(Data, P + 24, DoubleIndirect, BigEndian);
            AfsFormat.WriteI64(Data, P + 32, MaxDoubleIndirectRange, BigEndian);
            AfsFormat.WriteI64(Data, P + 40, Size, BigEndian);
        }

        public long BlockCount
        {
            get
            {
                if (MaxDoubleIndirectRange != 0)
                    return MaxDoubleIndirectRange;
                if (MaxIndirectRange != 0)
                    return MaxIndirectRange;
                return MaxDirectRange;
            }
        }
    }

    /// <summary>On-disk AFS superblock (struct AfsSuperBlock_s, 172 bytes in the 1024-byte block).</summary>
    public sealed class AfsSuperBlock
    {
        public const int Magic1 = 0x41465331; // "AFS1"
        public const int Magic2 = unchecked((int)0xdd121031);
        public const int Magic3 = 0x15b6830e;
        public const int StructSize = 172;

        public string VolumeName = "";
        public int ByteOrder;
        public int BlockSize;
        public int BlockShift;
        public long NumBlocks;
        public long UsedBlocks;
        public int InodeSize;
        public int BlockPerGroup;
        public int AllocGrpShift;
        public int AllocGroupCount;
        public int Flags;
        public AfsBlockRun LogBlock = new AfsBlockRun();
        public long LogStart;
        public int ValidLogBlocks;
        public int LogSize;
        public AfsBlockRun RootDir = new AfsBlockRun();
        public AfsBlockRun DeletedFiles = new AfsBlockRun();
        public AfsBlockRun IndexDir = new AfsBlockRun();
        public int BootLoaderSize;

        public int SuperBlockOffset;
        public bool BigEndian;

        public int BitmapBlocksPerGroup =>
            (BlockSize <= 0) ? 0 : BlockPerGroup / (BlockSize * 8);

        public long BitmapStart
        {
            get
            {
                if (SuperBlockOffset == 0)
                    return 1;
                long Used = (long)BootLoaderSize * BlockSize + 1024L + 1024L;
                return (Used + BlockSize - 1) / BlockSize;
            }
        }

        public long RunToBlock(AfsBlockRun Run)
        {
            return (long)Run.Group * BlockPerGroup + Run.Start;
        }

        public AfsBlockRun NumToRun(long Block)
        {
            if ((Block < 0) || (Block >= NumBlocks) || (BlockPerGroup <= 0))
                throw new InvalidOperationException("AFS block number out of range");
            long Start = Block % BlockPerGroup;
            if (Start > 0xFFFF)
                throw new InvalidOperationException("AFS block start does not fit a run");
            return new AfsBlockRun((int)(Block / BlockPerGroup), (int)Start, 1);
        }

        public bool ValidateFields(byte[] Image)
        {
            if ((ByteOrder != 0) && (ByteOrder != 1))
                return false;
            if ((BlockSize < 1024) || (BlockSize > 65536) ||
                ((BlockSize & (BlockSize - 1)) != 0))
                return false;
            if ((BlockShift < 1) || (BlockShift > 30) ||
                ((1L << BlockShift) != BlockSize))
                return false;
            if (InodeSize != BlockSize)
                return false;
            if ((NumBlocks <= 0) || (UsedBlocks < 0) || (UsedBlocks > NumBlocks))
                return false;
            if ((long)NumBlocks * BlockSize > (Image == null ? long.MaxValue : (long)Image.Length))
                return false;
            if ((BlockPerGroup <= 0) || (BlockPerGroup > 0x10000))
                return false;
            if ((AllocGrpShift < 1) || (AllocGrpShift > 31))
                return false;
            if ((1L << AllocGrpShift) != (long)BlockPerGroup * BlockSize)
                return false;
            if ((AllocGroupCount <= 0) ||
                ((long)AllocGroupCount * BlockPerGroup < NumBlocks))
                return false;
            if ((LogSize <= 0) || (LogSize != LogBlock.Len))
                return false;
            if ((LogStart < 0) || (LogStart + LogSize > NumBlocks))
                return false;
            if ((ValidLogBlocks < 0) || (ValidLogBlocks > LogSize))
                return false;
            if ((RootDir.Len != 1) || !RunInVolume(RootDir))
                return false;
            if ((DeletedFiles.Len != 0) && ((DeletedFiles.Len != 1) || !RunInVolume(DeletedFiles)))
                return false;
            if ((IndexDir.Len != 0) && ((IndexDir.Len != 1) || !RunInVolume(IndexDir)))
                return false;
            if (BootLoaderSize < 0)
                return false;
            int Bpg = BitmapBlocksPerGroup;
            if (Bpg <= 0)
                return false;
            long BitmapStart = this.BitmapStart;
            if ((BitmapStart <= 0) ||
                (BitmapStart + (long)AllocGroupCount * Bpg > NumBlocks))
                return false;
            return true;
        }

        private bool RunInVolume(AfsBlockRun Run)
        {
            if (Run.Len <= 0)
                return false;
            long Block = RunToBlock(Run);
            return (Run.Group >= 0) && (Block >= 0) &&
                (Block + Run.Len <= NumBlocks);
        }

        public static bool TryRead(byte[] Data, out AfsSuperBlock SuperBlock)
        {
            SuperBlock = null;
            if ((Data == null) || (Data.Length < 1024))
                return false;
            if ((Data.Length >= 2048) && TryReadAt(Data, 1024, out SuperBlock))
                return true;
            SuperBlock = null;
            return TryReadAt(Data, 0, out SuperBlock);
        }

        private static bool TryReadAt(byte[] Data, int Offset, out AfsSuperBlock Sb)
        {
            Sb = null;
            if (Offset + StructSize > Data.Length)
                return false;

            uint LeMagic = AfsFormat.ReadU32(Data, Offset + 32, false);
            uint BeMagic = AfsFormat.ReadU32(Data, Offset + 32, true);
            bool BigEndian;
            if (LeMagic == (uint)Magic1)
                BigEndian = false;
            else if (BeMagic == (uint)Magic1)
                BigEndian = true;
            else
                return false;

            int StoredMagic1 = AfsFormat.ReadI32(Data, Offset + 32, BigEndian);
            int StoredMagic2 = AfsFormat.ReadI32(Data, Offset + 68, BigEndian);
            int StoredMagic3 = AfsFormat.ReadI32(Data, Offset + 112, BigEndian);
            if ((StoredMagic1 != AfsSuperBlock.Magic1) || (StoredMagic2 != AfsSuperBlock.Magic2) ||
                (StoredMagic3 != AfsSuperBlock.Magic3))
                return false;

            var S = new AfsSuperBlock
            {
                SuperBlockOffset = Offset,
                BigEndian = BigEndian,
                ByteOrder = AfsFormat.ReadI32(Data, Offset + 36, BigEndian),
                BlockSize = (int)AfsFormat.ReadU32(Data, Offset + 40, BigEndian),
                BlockShift = (int)AfsFormat.ReadU32(Data, Offset + 44, BigEndian),
                NumBlocks = AfsFormat.ReadI64(Data, Offset + 48, BigEndian),
                UsedBlocks = AfsFormat.ReadI64(Data, Offset + 56, BigEndian),
                InodeSize = AfsFormat.ReadI32(Data, Offset + 64, BigEndian),
                BlockPerGroup = AfsFormat.ReadI32(Data, Offset + 72, BigEndian),
                AllocGrpShift = AfsFormat.ReadI32(Data, Offset + 76, BigEndian),
                AllocGroupCount = AfsFormat.ReadI32(Data, Offset + 80, BigEndian),
                Flags = AfsFormat.ReadI32(Data, Offset + 84, BigEndian),
                LogBlock = AfsFormat.ReadRun(Data, Offset + 88, BigEndian),
                LogStart = AfsFormat.ReadI64(Data, Offset + 96, BigEndian),
                ValidLogBlocks = AfsFormat.ReadI32(Data, Offset + 104, BigEndian),
                LogSize = AfsFormat.ReadI32(Data, Offset + 108, BigEndian),
                RootDir = AfsFormat.ReadRun(Data, Offset + 116, BigEndian),
                DeletedFiles = AfsFormat.ReadRun(Data, Offset + 124, BigEndian),
                IndexDir = AfsFormat.ReadRun(Data, Offset + 132, BigEndian),
                BootLoaderSize = AfsFormat.ReadI32(Data, Offset + 140, BigEndian)
            };
            S.VolumeName = AfsFormat.DecodeName(Data, Offset, 32);
            if (!S.ValidateFields(Data))
                return false;
            Sb = S;
            return true;
        }

        public void Write(byte[] Block, bool BigEndian = false)
        {
            Array.Clear(Block, 0, Math.Min(Block.Length, 1024));
            byte[] Name = Encoding.UTF8.GetBytes(VolumeName ?? "");
            int Copy = Math.Min(31, Math.Min(Name.Length, Block.Length));
            Array.Copy(Name, 0, Block, 0, Copy);
            AfsFormat.WriteI32(Block, 32, Magic1, BigEndian);
            AfsFormat.WriteI32(Block, 36, ByteOrder, BigEndian);
            AfsFormat.WriteU32(Block, 40, (uint)BlockSize, BigEndian);
            AfsFormat.WriteU32(Block, 44, (uint)BlockShift, BigEndian);
            AfsFormat.WriteI64(Block, 48, NumBlocks, BigEndian);
            AfsFormat.WriteI64(Block, 56, UsedBlocks, BigEndian);
            AfsFormat.WriteI32(Block, 64, InodeSize, BigEndian);
            AfsFormat.WriteI32(Block, 68, Magic2, BigEndian);
            AfsFormat.WriteI32(Block, 72, BlockPerGroup, BigEndian);
            AfsFormat.WriteI32(Block, 76, AllocGrpShift, BigEndian);
            AfsFormat.WriteI32(Block, 80, AllocGroupCount, BigEndian);
            AfsFormat.WriteI32(Block, 84, Flags, BigEndian);
            AfsFormat.WriteRun(Block, 88, LogBlock, BigEndian);
            AfsFormat.WriteI64(Block, 96, LogStart, BigEndian);
            AfsFormat.WriteI32(Block, 104, ValidLogBlocks, BigEndian);
            AfsFormat.WriteI32(Block, 108, LogSize, BigEndian);
            AfsFormat.WriteI32(Block, 112, Magic3, BigEndian);
            AfsFormat.WriteRun(Block, 116, RootDir, BigEndian);
            AfsFormat.WriteRun(Block, 124, DeletedFiles, BigEndian);
            AfsFormat.WriteRun(Block, 132, IndexDir, BigEndian);
            AfsFormat.WriteI32(Block, 140, BootLoaderSize, BigEndian);
        }
    }

    /// <summary>On-disk AFS inode (struct AfsInode_s, 240 bytes in the block-size inode).</summary>
    public sealed class AfsInode
    {
        public const uint Magic = 0x64358428;
        public const int StructSize = 240;
        public const int DataStreamOffset = 76;
        public const int SmallDataOffset = 240;

        public int Uid;
        public int Gid;
        public int Mode;
        public int Flags;
        public int LinkCount = 1;
        public long CreateTime;
        public long ModifiedTime;
        public AfsBlockRun InodeNumber = new AfsBlockRun();
        public AfsBlockRun Parent = new AfsBlockRun();
        public AfsBlockRun AttribDir = new AfsBlockRun();
        public uint IndexType;
        public int InodeSize;
        public AfsDataStream Data = new AfsDataStream();

        public bool IsDirectory => (Mode & 0xF000) == AfsFormat.IDir;
        public bool IsSymLink => (Mode & 0xF000) == AfsFormat.ILnk;
        public bool IsRegular => (Mode & 0xF000) == AfsFormat.IReg;
        public bool IsFifo => (Mode & 0xF000) == AfsFormat.IFifo;

        public static AfsInode Parse(byte[] Block, int BlockSize, bool BigEndian)
        {
            if ((Block == null) || (Block.Length < AfsInode.StructSize) ||
                (BlockSize < AfsInode.StructSize))
                return null;
            uint Magic = AfsFormat.ReadU32(Block, 0, BigEndian);
            if (Magic != AfsInode.Magic)
                return null;

            var I = new AfsInode
            {
                InodeNumber = AfsFormat.ReadRun(Block, 4, BigEndian),
                Uid = AfsFormat.ReadI32(Block, 12, BigEndian),
                Gid = AfsFormat.ReadI32(Block, 16, BigEndian),
                Mode = AfsFormat.ReadI32(Block, 20, BigEndian),
                Flags = AfsFormat.ReadI32(Block, 24, BigEndian),
                LinkCount = AfsFormat.ReadI32(Block, 28, BigEndian),
                CreateTime = AfsFormat.ReadI64(Block, 32, BigEndian),
                ModifiedTime = AfsFormat.ReadI64(Block, 40, BigEndian),
                Parent = AfsFormat.ReadRun(Block, 48, BigEndian),
                AttribDir = AfsFormat.ReadRun(Block, 56, BigEndian),
                IndexType = AfsFormat.ReadU32(Block, 64, BigEndian),
                InodeSize = AfsFormat.ReadI32(Block, 68, BigEndian),
                Data = AfsDataStream.Read(Block, AfsInode.DataStreamOffset, BigEndian)
            };
            return I;
        }

        public void Write(byte[] Block, int BlockSize, bool BigEndian = false)
        {
            Array.Clear(Block, 0, Block.Length);
            AfsFormat.WriteU32(Block, 0, Magic, BigEndian);
            AfsFormat.WriteRun(Block, 4, InodeNumber, BigEndian);
            AfsFormat.WriteI32(Block, 12, Uid, BigEndian);
            AfsFormat.WriteI32(Block, 16, Gid, BigEndian);
            AfsFormat.WriteI32(Block, 20, Mode, BigEndian);
            AfsFormat.WriteI32(Block, 24, Flags, BigEndian);
            AfsFormat.WriteI32(Block, 28, LinkCount, BigEndian);
            AfsFormat.WriteI64(Block, 32, CreateTime, BigEndian);
            AfsFormat.WriteI64(Block, 40, ModifiedTime, BigEndian);
            AfsFormat.WriteRun(Block, 48, Parent, BigEndian);
            AfsFormat.WriteRun(Block, 56, AttribDir, BigEndian);
            AfsFormat.WriteU32(Block, 64, IndexType, BigEndian);
            AfsFormat.WriteI32(Block, 68, InodeSize, BigEndian);
            // bytes 72..75: in-memory VNode pointer, always zero on disk
            Data.Write(Block, DataStreamOffset, BigEndian);
        }

        public bool Validate(AfsSuperBlock Sb, long ExpectedBlock)
        {
            if (InodeSize != Sb.BlockSize)
                return false;
            if ((LinkCount < 0) || (LinkCount > 1))
                return false;
            if (InodeNumber.Len != 1)
                return false;
            if ((Parent.Len != 0) && (Parent.Len != 1))
                return false;
            if ((AttribDir.Len != 0) && (AttribDir.Len != 1))
                return false;
            if (IsDirectory && (IndexType != AfsFormat.KeyTypeString))
                return false;
            if ((Data.Size < 0) ||
                (Data.BlockCount * Sb.BlockSize < Data.Size))
                return false;
            if (ExpectedBlock >= 0)
            {
                if ((InodeNumber.Group < 0) ||
                    (Sb.RunToBlock(InodeNumber) != ExpectedBlock))
                    return false;
            }
            if ((Parent.Len == 1) && (Sb.RunToBlock(Parent) >= Sb.NumBlocks))
                return false;
            if ((AttribDir.Len == 1) && (Sb.RunToBlock(AttribDir) >= Sb.NumBlocks))
                return false;
            return true;
        }
    }

    /// <summary>AFS binary helpers, constants and name conversion.</summary>
    public static class AfsFormat
    {
        public const int SuperBlockSize = 1024;
        public const int LogBlocks = 2048;
        public const int BlocksPerDiRun = 4;
        public const int BootLoaderBlocks = 32;
        public const int BTreeNodeSize = 1024;
        public const int BTreeHeaderSize = 32;
        public const uint BTreeMagic = 0x65768995;
        public const int BTreeMaxKeySize = 256;
        public const long NullValue = -1;

        public const int KeyTypeNone = 0;
        public const int KeyTypeInt32 = 1;
        public const int KeyTypeInt64 = 2;
        public const int KeyTypeFloat = 3;
        public const int KeyTypeDouble = 4;
        public const int KeyTypeString = 5;

        public const int IFmt = 0xF000;
        public const int IFifo = 0x1000;
        public const int IChr = 0x2000;
        public const int IDir = 0x4000;
        public const int IBlk = 0x6000;
        public const int IReg = 0x8000;
        public const int ILnk = 0xA000;
        public const int ISock = 0xC000;

        public const int InfUsed = 0x0001;
        public const int InfAttributes = 0x0002;
        public const int InfLogged = 0x0004;

        private static readonly UTF8Encoding StrictUtf8 =
            new UTF8Encoding(false, true);

        public static int ReadI32(byte[] Data, int Offset, bool BigEndian)
        {
            uint V = ReadU32(Data, Offset, BigEndian);
            return unchecked((int)V);
        }

        public static uint ReadU32(byte[] Data, int Offset, bool BigEndian)
        {
            if ((Offset < 0) || (Offset + 4 > Data.Length))
                return 0;
            if (BigEndian)
                return ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
                    ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
            return Data[Offset] | ((uint)Data[Offset + 1] << 8) |
                ((uint)Data[Offset + 2] << 16) | ((uint)Data[Offset + 3] << 24);
        }

        public static long ReadI64(byte[] Data, int Offset, bool BigEndian)
        {
            if ((Offset < 0) || (Offset + 8 > Data.Length))
                return 0;
            ulong V;
            if (BigEndian)
            {
                V = ((ulong)Data[Offset] << 56) | ((ulong)Data[Offset + 1] << 48) |
                    ((ulong)Data[Offset + 2] << 40) | ((ulong)Data[Offset + 3] << 32) |
                    ((ulong)Data[Offset + 4] << 24) | ((ulong)Data[Offset + 5] << 16) |
                    ((ulong)Data[Offset + 6] << 8) | Data[Offset + 7];
            }
            else
            {
                V = Data[Offset] | ((ulong)Data[Offset + 1] << 8) |
                    ((ulong)Data[Offset + 2] << 16) | ((ulong)Data[Offset + 3] << 24) |
                    ((ulong)Data[Offset + 4] << 32) | ((ulong)Data[Offset + 5] << 40) |
                    ((ulong)Data[Offset + 6] << 48) | ((ulong)Data[Offset + 7] << 56);
            }
            return unchecked((long)V);
        }

        public static void WriteU16(byte[] Data, int Offset, int Value, bool BigEndian = false)
        {
            if (BigEndian)
            {
                Data[Offset] = (byte)((Value >> 8) & 0xFF);
                Data[Offset + 1] = (byte)(Value & 0xFF);
            }
            else
            {
                Data[Offset] = (byte)(Value & 0xFF);
                Data[Offset + 1] = (byte)((Value >> 8) & 0xFF);
            }
        }

        public static int ReadU16(byte[] Data, int Offset, bool BigEndian)
        {
            if ((Offset < 0) || (Offset + 2 > Data.Length))
                return 0;
            return BigEndian
                ? ((Data[Offset] << 8) | Data[Offset + 1])
                : (Data[Offset] | (Data[Offset + 1] << 8));
        }

        public static void WriteU32(byte[] Data, int Offset, uint Value, bool BigEndian = false)
        {
            if (BigEndian)
            {
                Data[Offset] = (byte)(Value >> 24);
                Data[Offset + 1] = (byte)(Value >> 16);
                Data[Offset + 2] = (byte)(Value >> 8);
                Data[Offset + 3] = (byte)Value;
            }
            else
            {
                Data[Offset] = (byte)Value;
                Data[Offset + 1] = (byte)(Value >> 8);
                Data[Offset + 2] = (byte)(Value >> 16);
                Data[Offset + 3] = (byte)(Value >> 24);
            }
        }

        public static void WriteI32(byte[] Data, int Offset, int Value, bool BigEndian = false) =>
            WriteU32(Data, Offset, unchecked((uint)Value), BigEndian);

        public static void WriteI64(byte[] Data, int Offset, long Value, bool BigEndian = false)
        {
            ulong V = unchecked((ulong)Value);
            if (BigEndian)
            {
                for (int I = 0; I < 8; I++)
                    Data[Offset + I] = (byte)(V >> (56 - I * 8));
            }
            else
            {
                for (int I = 0; I < 8; I++)
                    Data[Offset + I] = (byte)(V >> (I * 8));
            }
        }

        public static AfsBlockRun ReadRun(byte[] Data, int Offset, bool BigEndian)
        {
            if ((Offset < 0) || (Offset + 8 > Data.Length))
                return new AfsBlockRun();
            return new AfsBlockRun(
                ReadI32(Data, Offset, BigEndian),
                ReadU16(Data, Offset + 4, BigEndian),
                ReadU16(Data, Offset + 6, BigEndian));
        }

        public static void WriteRun(byte[] Data, int Offset, AfsBlockRun Run, bool BigEndian = false)
        {
            AfsBlockRun R = Run ?? new AfsBlockRun();
            WriteI32(Data, Offset, R.Group, BigEndian);
            WriteU16(Data, Offset + 4, R.Start & 0xFFFF, BigEndian);
            WriteU16(Data, Offset + 6, R.Len & 0xFFFF, BigEndian);
        }

        public static string DecodeName(byte[] Data, int Offset, int MaxLength)
        {
            if (Data == null)
                return "";
            int End = Math.Min(Data.Length, Offset + MaxLength);
            int Len = 0;
            while ((Offset + Len < End) && (Data[Offset + Len] != 0))
                Len++;
            if (Len == 0)
                return "";
            try
            {
                return StrictUtf8.GetString(Data, Offset, Len);
            }
            catch
            {
                return Encoding.Latin1.GetString(Data, Offset, Len);
            }
        }

        public static bool TryEncodeName(string Name, out byte[] Bytes)
        {
            Bytes = null;
            if (Name == null)
                return false;
            try
            {
                Bytes = StrictUtf8.GetBytes(Name);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static string DecodeName(byte[] Data)
        {
            int Len = 0;
            while ((Len < Data.Length) && (Data[Len] != 0))
                Len++;
            if (Len == 0)
                return "";
            try
            {
                return StrictUtf8.GetString(Data, 0, Len);
            }
            catch
            {
                return Encoding.Latin1.GetString(Data, 0, Len);
            }
        }

        public static string DecodeUnixName(byte[] Data, int Offset, int Length)
        {
            try
            {
                return StrictUtf8.GetString(Data, Offset, Length);
            }
            catch
            {
                return Encoding.Latin1.GetString(Data, Offset, Length);
            }
        }
    }
}
