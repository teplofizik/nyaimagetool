using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// Tuxera Reliance Edge (formerly Datalight Reliance Nitro/Edge) POSIX
    /// filesystem, on-disk layout version 5 (POSIXIER). The format is
    /// copy-on-write with two metaroots, a master block, an allocation bitmap
    /// (inline in the metaroot or external double-buffered IMAP nodes),
    /// doubly allocated INODE blocks, INDIR/DINDIR pointer nodes and
    /// CRC32-protected metadata nodes.
    ///
    /// All metadata nodes start with a 16-byte NODEHEADER:
    ///   0x00 u32 signature (MAST/META/INOD/INDI/DBLI/DIRD/IMAP)
    ///   0x04 u32 CRC32 over bytes [8 .. blockSize)
    ///   0x08 u64 sequence number
    ///
    /// Reference: tuxera/reliance-edge core/include/rednodes.h and
    /// core/driver/{volume,inode,inodedata,dir,imap*}.c (GPLv2).
    /// </summary>
    public sealed class RedfsImage
    {
        public const int BlockSizeFixed = 4096;
        public const int NodeHeaderSize = 16;
        public const int MasterBlockNumber = 0;
        public const int FirstMetarootBlock = 1;
        public const int MinBlockSize = 128;
        public const int MaxBlockSize = 65536;
        public const long MaxSize = 256L * 1024 * 1024;

        public const uint SigMaster = 0x5453414DU;    // "MAST"
        public const uint SigMetaRoot = 0x4154454DU;  // "META"
        public const uint SigImap = 0x50414D49U;      // "IMAP"
        public const uint SigInode = 0x444F4E49U;     // "INOD"
        public const uint SigDindir = 0x494C4244U;    // "DBLI"
        public const uint SigIndir = 0x49444E49U;     // "INDI"
        public const uint SigDirectory = 0x44524944U; // "DIRD"

        public const byte FlagApiPosix = 0x01;
        public const byte FlagInodeTimestamps = 0x02;
        public const byte FlagInodeBlocks = 0x04;
        public const byte FlagInodeNLink = 0x08;
        public const byte FlagInodeUidGid = 0x10;
        public const byte FlagDeleteOpen = 0x20;

        public const ushort FeatureSymlink = 0x0001;

        public const uint ModeMask = 0xF000;
        public const uint ModeDir = 0x4000;
        public const uint ModeReg = 0x8000;
        public const uint ModeLink = 0xA000;
        public const uint InodeRoot = 2;
        public const uint InodeInvalid = 0;

        public sealed class Entry
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public bool IsSymLink;
            public byte[] Content;
            public string Target;
            public uint Mode;
            public uint User;
            public uint Group;
            public DateTime Modified;
            public uint InodeNumber;
            public uint LinkCount;
        }

        private sealed class Inode
        {
            public uint Number;
            public ulong Size;
            public uint Blocks;
            public uint ATime;
            public uint MTime;
            public uint CTime;
            public uint Uid;
            public uint Gid;
            public ushort RawMode;
            public uint NLink;
            public uint ParentInode;
            public uint[] Entries;
            public uint Type => RawMode & ModeMask;
            public uint Permissions => (uint)(RawMode & 0xFFF);
        }

        private sealed class MetaRoot
        {
            public int Index;
            public ulong Sequence;
            public uint SectorCrc;
            public uint FreeBlocks;
            public uint FreeInodes;
            public uint AllocNext;
            public uint DefunctOrphanHead;
            public uint OrphanHead;
            public uint OrphanTail;
            public int EntriesOffset;
        }

        private readonly byte[] Raw;
        private readonly Dictionary<uint, Inode> InodeCache = new Dictionary<uint, Inode>();
        private readonly Dictionary<int, byte[]> MetaBlockCache = new Dictionary<int, byte[]>();
        private readonly Dictionary<int, bool> MetaBlockValidity = new Dictionary<int, bool>();

        public readonly int BlockSize;
        public readonly int BlockCount;
        public readonly int ImageBlocks;
        public readonly uint InodeCount;
        public readonly uint Version;
        public readonly byte Flags;
        public readonly ushort FeaturesIncompat;
        public readonly ushort FeaturesReadOnly;
        public readonly int SectorSizeP2;
        public readonly int SectorSize;
        public readonly int NameMax;
        public readonly int DirectPointers;
        public readonly int IndirectPointers;
        public readonly ulong MasterSequence;
        public readonly ulong ActiveMetarootSequence;
        public readonly int ActiveMetarootIndex;
        public readonly uint FirstAllocableBlock;
        public readonly bool ImapInline;
        public readonly int InodeTableStart;
        public readonly int ImapStart;
        public readonly uint ImapNodeCount;
        public readonly int ImapNodeEntries;
        public readonly int InodeHeaderSize;
        public readonly int InodeEntries;
        public readonly int IndirectEntries;
        public readonly int DirentSize;
        public readonly int DirentsPerBlock;
        public readonly int MetaHeaderSize;
        public readonly ulong VolumeSequence;
        public readonly uint FreeBlocks;
        public readonly uint FreeInodes;
        public readonly bool Complete;
        public readonly Entry[] Entries;
        public readonly uint RootUser;
        public readonly uint RootGroup;
        public readonly uint RootMode;
        public readonly DateTime RootModified;

        public readonly uint[] UsedBlockNumbers;

        public long TotalSize => Raw.Length;

        private RedfsImage(byte[] Raw, Dictionary<uint, Inode> Cache, bool Complete,
            Entry[] Entries, uint RootUser, uint RootGroup, uint RootMode, DateTime RootModified,
            MetaRoot Active, MasterData Master, uint[] UsedBlocks)
        {
            this.Raw = Raw;
            this.Complete = Complete;
            this.Entries = Entries;
            this.RootUser = RootUser;
            this.RootGroup = RootGroup;
            this.RootMode = RootMode;
            this.RootModified = RootModified;
            UsedBlockNumbers = UsedBlocks;
            InodeCache = Cache;

            BlockSize = Master.BlockSize;
            ImageBlocks = Raw.Length / Master.BlockSize;
            BlockCount = (int)Math.Min(Master.BlockCount, (uint)ImageBlocks);
            InodeCount = Master.InodeCount;
            Version = Master.Version;
            Flags = Master.Flags;
            FeaturesIncompat = Master.FeaturesIncompat;
            FeaturesReadOnly = Master.FeaturesReadOnly;
            SectorSizeP2 = Master.SectorSizeP2;
            SectorSize = 1 << Master.SectorSizeP2;
            NameMax = Master.MaxNameLen;
            DirectPointers = Master.DirectPointers;
            IndirectPointers = Master.IndirectPointers;
            MasterSequence = Master.Sequence;
            ActiveMetarootIndex = Active.Index;
            ActiveMetarootSequence = Active.Sequence;
            FreeBlocks = Active.FreeBlocks;
            FreeInodes = Active.FreeInodes;
            VolumeSequence = Math.Max(Master.Sequence, Active.Sequence) + 1;
            MetaHeaderSize = 16 + 12 + (((Flags & FlagApiPosix) != 0) ? 4 : 0) +
                (((Flags & FlagDeleteOpen) != 0) ? 12 : 0);
            int MetaEntries = (BlockSize - MetaHeaderSize) * 8;
            ImapInline = ((long)BlockCount - 3) <= MetaEntries;
            ImapStart = 3;
            InodeTableStart = 3;
            ImapNodeEntries = (BlockSize - NodeHeaderSize) * 8;
            ImapNodeCount = 0;
            if (!ImapInline)
            {
                long Diff = (long)BlockCount - 3;
                long Denom = (long)ImapNodeEntries + 2;
                ImapNodeCount = (uint)((Diff + Denom - 1) / Denom);
                InodeTableStart = (int)(3 + (long)ImapNodeCount * 2);
            }
            FirstAllocableBlock = (uint)(InodeTableStart + (long)InodeCount * 2);
            InodeHeaderSize = 16 + 8 +
                (((Flags & FlagInodeBlocks) != 0) ? 4 : 0) +
                (((Flags & FlagInodeTimestamps) != 0) ? 12 : 0) +
                (((Flags & FlagInodeUidGid) != 0) ? 8 : 0) +
                2 + 2 + 4 + (((Flags & FlagDeleteOpen) != 0) ? 4 : 0);
            InodeEntries = (BlockSize - InodeHeaderSize) / 4;
            IndirectEntries = (BlockSize - 20) / 4;
            DirentSize = RoundUp4(4 + NameMax);
            DirentsPerBlock = (BlockSize - 16) / DirentSize;
        }

        private sealed class MasterData
        {
            public int BlockSize;
            public uint Version;
            public byte[] BuildNum;
            public uint FormatTime;
            public uint InodeCount;
            public uint BlockCount;
            public ushort MaxNameLen;
            public ushort DirectPointers;
            public ushort IndirectPointers;
            public byte BlockSizeP2;
            public byte Flags;
            public ushort FeaturesIncompat;
            public ushort FeaturesReadOnly;
            public byte SectorSizeP2;
            public ulong Sequence;
        }

        private static int RoundUp4(int V) => (V + 3) & ~3;

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var T = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int B = 0; B < 8; B++)
                    C = ((C & 1) != 0) ? ((C >> 1) ^ 0xEDB88320u) : (C >> 1);
                T[I] = C;
            }
            return T;
        }

        public static uint Crc32(byte[] Data, int Offset, int Length, uint Crc = 0)
        {
            Crc ^= 0xFFFFFFFFu;
            for (int I = 0; I < Length; I++)
                Crc = CrcTable[(Crc ^ Data[Offset + I]) & 0xFF] ^ (Crc >> 8);
            return Crc ^ 0xFFFFFFFFu;
        }

        public static ushort ReadU16(byte[] B, int O) =>
            (ushort)(B[O] | (B[O + 1] << 8));

        public static uint ReadU32(byte[] B, int O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        public static ulong ReadU64(byte[] B, int O) =>
            (ulong)ReadU32(B, O) | ((ulong)ReadU32(B, O + 4) << 32);

        public static void WriteU16(byte[] B, int O, ushort V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
        }

        public static void WriteU32(byte[] B, int O, uint V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
            B[O + 2] = (byte)(V >> 16);
            B[O + 3] = (byte)(V >> 24);
        }

        public static void WriteU64(byte[] B, int O, ulong V)
        {
            WriteU32(B, O, (uint)V);
            WriteU32(B, O + 4, (uint)(V >> 32));
        }

        public static string NormalizePath(string Path)
        {
            if (string.IsNullOrEmpty(Path))
                return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./"))
                Path = Path.Substring(2);
            while (Path.Contains("//"))
                Path = Path.Replace("//", "/");
            if (Path.StartsWith("/"))
                Path = Path.Substring(1);
            return Path.Trim('/');
        }

        public static string Normalize(string Path) => NormalizePath(Path);

        private static bool BitGet(byte[] Bitmap, int Offset, int Bit)
        {
            int ByteIndex = Offset + (Bit >> 3);
            int BitIndex = Bit & 7;
            if ((ByteIndex < 0) || (ByteIndex >= Bitmap.Length))
                return false;
            return (Bitmap[ByteIndex] & (0x80 >> BitIndex)) != 0;
        }

        public static bool BitGetRaw(byte[] Bitmap, int Bit)
        {
            int ByteIndex = Bit >> 3;
            if ((ByteIndex < 0) || (ByteIndex >= Bitmap.Length))
                return false;
            return (Bitmap[ByteIndex] & (0x80 >> (Bit & 7))) != 0;
        }

        public static void BitSetRaw(byte[] Bitmap, int Bit, bool Value)
        {
            int ByteIndex = Bit >> 3;
            if ((ByteIndex < 0) || (ByteIndex >= Bitmap.Length))
                throw new InvalidOperationException("bitmap bit out of range");
            byte Mask = (byte)(0x80 >> (Bit & 7));
            if (Value)
                Bitmap[ByteIndex] |= Mask;
            else
                Bitmap[ByteIndex] &= (byte)~Mask;
        }

        public static long ComputeAutoInodeCount(long BlockCount, int BlockSize,
            int DirectPointers, int IndirectPointers)
        {
            int InodeEntries = (BlockSize - 60) / 4;
            int IndirEntries = (BlockSize - 20) / 4;
            int DindirPointers = Math.Max(0, InodeEntries - DirectPointers - IndirectPointers);
            long DindirBlocks = (long)IndirEntries * IndirEntries;
            long InodeDataBlocks = (long)DirectPointers + ((long)IndirectPointers * IndirEntries) +
                (DindirPointers * DindirBlocks);
            long InodeBlocksMax = Math.Min(uint.MaxValue, 2 + InodeDataBlocks + IndirectPointers +
                (long)DindirPointers * IndirEntries);
            long MinCount = (BlockCount + InodeBlocksMax - 1) / InodeBlocksMax;
            long Count = BlockCount / 18;
            return Math.Max(1, Math.Max(MinCount, Count));
        }

        private static bool CheckMetaNode(byte[] Raw, int BlockSize, int BlockNumber, uint Signature,
            ulong VolumeSequence, out int Offset, out byte[] Block)
        {
            Offset = BlockNumber * BlockSize;
            Block = null;
            if ((BlockNumber < 0) || (Offset < 0) || (Offset + BlockSize > Raw.Length))
                return false;
            Block = new byte[BlockSize];
            Buffer.BlockCopy(Raw, Offset, Block, 0, BlockSize);
            uint Sig = ReadU32(Block, 0);
            if (Sig != Signature)
                return false;
            uint Expected = ReadU32(Block, 4);
            uint Actual = Crc32(Block, 8, BlockSize - 8);
            if (Expected != Actual)
                return false;
            ulong Seq = ReadU64(Block, 8);
            if (Seq >= VolumeSequence)
                return false;
            return true;
        }

        private static bool TryValidateMetaRoot(byte[] Raw, int BlockNumber, int BlockSize,
            int SectorSize, int MetaHeaderSize, bool HasPosix, bool HasDeleteOpen,
            out MetaRoot MR)
        {
            MR = null;
            int Offset = BlockNumber * BlockSize;
            if ((Offset < 0) || (Offset + BlockSize > Raw.Length))
                return false;
            byte[] Block = new byte[BlockSize];
            Buffer.BlockCopy(Raw, Offset, Block, 0, BlockSize);
            if (ReadU32(Block, 0) != SigMetaRoot)
                return false;
            uint ExpectedSectorCrc = ReadU32(Block, 16);
            uint ExpectedNodeCrc = ReadU32(Block, 4);
            // The sector CRC field is zero while both CRCs are computed.
            Block[16] = 0; Block[17] = 0; Block[18] = 0; Block[19] = 0;
            uint SectorCrc = Crc32(Block, 8, SectorSize - 8);
            uint NodeCrc = Crc32(Block, SectorSize, BlockSize - SectorSize, SectorCrc);
            if ((SectorCrc != ExpectedSectorCrc) || (NodeCrc != ExpectedNodeCrc))
                return false;
            int O = 20;
            uint FreeBlocks = ReadU32(Block, O); O += 4;
            uint FreeInodes = 0;
            if (HasPosix)
            {
                FreeInodes = ReadU32(Block, O); O += 4;
            }
            uint AllocNext = ReadU32(Block, O); O += 4;
            uint Defunct = 0, OrphanHead = 0, OrphanTail = 0;
            if (HasDeleteOpen)
            {
                Defunct = ReadU32(Block, O); O += 4;
                OrphanHead = ReadU32(Block, O); O += 4;
                OrphanTail = ReadU32(Block, O); O += 4;
            }
            if (O != MetaHeaderSize)
                return false;
            MR = new MetaRoot
            {
                Index = BlockNumber - FirstMetarootBlock,
                Sequence = ReadU64(Block, 8),
                SectorCrc = ExpectedSectorCrc,
                FreeBlocks = FreeBlocks,
                FreeInodes = FreeInodes,
                AllocNext = AllocNext,
                DefunctOrphanHead = Defunct,
                OrphanHead = OrphanHead,
                OrphanTail = OrphanTail,
                EntriesOffset = O
            };
            return true;
        }

        private static bool ParseMaster(byte[] Raw, out MasterData Master)
        {
            Master = null;
            if ((Raw == null) || (Raw.Length < MinBlockSize) || (Raw.Length > MaxSize))
                return false;
            if (Raw.Length < 64)
                return false;
            if (ReadU32(Raw, 0) != SigMaster)
                return false;
            byte P2 = Raw[46];
            if ((P2 < 7) || (P2 > 16))
                return false;
            int BS = 1 << P2;
            if ((Raw.Length < BS) || (Raw.Length % BS != 0))
                return false;
            uint Expected = ReadU32(Raw, 4);
            uint Actual = Crc32(Raw, 8, BS - 8);
            if (Expected != Actual)
                return false;
            var M = new MasterData
            {
                BlockSize = BS,
                BlockSizeP2 = P2,
                Sequence = ReadU64(Raw, 8),
                Version = ReadU32(Raw, 16),
                BuildNum = new byte[8],
                FormatTime = ReadU32(Raw, 28),
                InodeCount = ReadU32(Raw, 32),
                BlockCount = ReadU32(Raw, 36),
                MaxNameLen = ReadU16(Raw, 40),
                DirectPointers = ReadU16(Raw, 42),
                IndirectPointers = ReadU16(Raw, 44),
                Flags = Raw[47],
                FeaturesIncompat = ReadU16(Raw, 48),
                FeaturesReadOnly = ReadU16(Raw, 50),
                SectorSizeP2 = Raw[52]
            };
            Buffer.BlockCopy(Raw, 20, M.BuildNum, 0, 8);
            if (M.Version != 5)
                return false;
            if ((M.Flags & FlagApiPosix) == 0)
                return false;
            if (M.FeaturesIncompat != 0)
                return false;
            if (M.BlockCount < 5)
                return false;
            if ((ulong)M.BlockCount * (ulong)BS > (ulong)Raw.Length)
                return false;
            if (M.InodeCount == 0)
                return false;
            if (M.MaxNameLen == 0)
                return false;
            if ((M.SectorSizeP2 < 7) || (M.SectorSizeP2 > P2))
                return false;
            if ((M.MaxNameLen > (BS - 20)))
                return false;
            int InodeEntries = (BS - 60) / 4;
            if ((int)M.DirectPointers + (int)M.IndirectPointers > InodeEntries)
                return false;
            Master = M;
            return true;
        }

        private byte[] GetBlockBytes(int BlockNumber)
        {
            int Offset = BlockNumber * BlockSize;
            if ((Offset < 0) || (Offset + BlockSize > Raw.Length))
                return null;
            byte[] B = new byte[BlockSize];
            Buffer.BlockCopy(Raw, Offset, B, 0, BlockSize);
            return B;
        }

        private static bool ValidateMeta(byte[] Block, uint Signature, ulong VolumeSequence)
        {
            if (Block == null)
                return false;
            if (ReadU32(Block, 0) != Signature)
                return false;
            if (ReadU32(Block, 4) != Crc32(Block, 8, Block.Length - 8))
                return false;
            if (ReadU64(Block, 8) >= VolumeSequence)
                return false;
            return true;
        }

        private bool IsBlockAllocated(uint Block, bool MarkIncomplete)
        {
            if ((Block < (uint)InodeTableStart) || (Block >= (uint)BlockCount))
                return false;
            int MetaEntries = (BlockSize - MetaHeaderSize) * 8;
            if (ImapInline)
            {
                int Bit = (int)(Block - (uint)InodeTableStart);
                if ((Bit < 0) || (Bit >= MetaEntries))
                    return false;
                byte[] MRBlock = GetBlockBytes(FirstMetarootBlock + ActiveMetarootIndex);
                if (MRBlock == null)
                    return false;
                return BitGet(MRBlock, MetaHeaderSize, Bit);
            }
            else
            {
                uint OffsetIn = Block - (uint)InodeTableStart;
                int Node = (int)(OffsetIn / (uint)ImapNodeEntries);
                int Bit = (int)(OffsetIn % (uint)ImapNodeEntries);
                if (Node >= (int)ImapNodeCount)
                    return false;
                byte[] MRBlock = GetBlockBytes(FirstMetarootBlock + ActiveMetarootIndex);
                if (MRBlock == null)
                    return false;
                bool Second = BitGet(MRBlock, MetaHeaderSize, Node);
                int Physical = ImapStart + Node * 2 + (Second ? 1 : 0);
                if (!MetaBlockCache.TryGetValue(Physical, out byte[] NodeBlock))
                {
                    NodeBlock = GetBlockBytes(Physical);
                    MetaBlockCache[Physical] = NodeBlock;
                }
                return ValidateMeta(NodeBlock, SigImap, VolumeSequence) && BitGet(NodeBlock, 16, Bit);
            }
        }

        private bool CheckInodeAllocated(int InodeBlockNumber)
        {
            if ((InodeBlockNumber < InodeTableStart) || (InodeBlockNumber >= BlockCount))
                return false;
            int MetaEntries = (BlockSize - MetaHeaderSize) * 8;
            if (ImapInline)
            {
                int Bit = InodeBlockNumber - InodeTableStart;
                if ((Bit < 0) || (Bit >= MetaEntries))
                    return false;
                byte[] MRBlock = GetBlockBytes(FirstMetarootBlock + ActiveMetarootIndex);
                return (MRBlock != null) && BitGet(MRBlock, MetaHeaderSize, Bit);
            }
            return IsBlockAllocated((uint)InodeBlockNumber, true);
        }

        private bool TryReadInode(uint InodeNumber, out Inode Inode, ref bool Complete)
        {
            Inode = null;
            if (InodeCache.TryGetValue(InodeNumber, out Inode Cached))
            {
                Inode = Cached;
                return true;
            }
            if ((InodeNumber < InodeRoot) || (InodeNumber >= (InodeRoot + InodeCount)))
                return false;
            int BaseBlock = InodeTableStart + (int)(InodeNumber - InodeRoot) * 2;
            bool Slot0 = CheckInodeAllocated(BaseBlock);
            bool Slot1 = CheckInodeAllocated(BaseBlock + 1);
            if (Slot0 && Slot1)
            {
                Complete = false;
                return false;
            }
            if (!Slot0 && !Slot1)
                return false;
            int Which = Slot0 ? 0 : 1;
            int BlockNumber = BaseBlock + Which;
            byte[] Block = GetBlockBytes(BlockNumber);
            if (!ValidateMeta(Block, SigInode, VolumeSequence))
            {
                Complete = false;
                return false;
            }
            int O = 16;
            ulong Size = ReadU64(Block, O); O += 8;
            uint Blocks = 0;
            if ((Flags & FlagInodeBlocks) != 0)
            {
                Blocks = ReadU32(Block, O); O += 4;
            }
            uint ATime = 0, MTime = 0, CTime = 0;
            if ((Flags & FlagInodeTimestamps) != 0)
            {
                ATime = ReadU32(Block, O); O += 4;
                MTime = ReadU32(Block, O); O += 4;
                CTime = ReadU32(Block, O); O += 4;
            }
            uint Uid = 0, Gid = 0;
            if ((Flags & FlagInodeUidGid) != 0)
            {
                Uid = ReadU32(Block, O); O += 4;
                Gid = ReadU32(Block, O); O += 4;
            }
            ushort RawMode = ReadU16(Block, O); O += 2;
            uint NLink = 1;
            if ((Flags & FlagInodeNLink) != 0)
            {
                NLink = ReadU16(Block, O); O += 2;
            }
            else
            {
                O += 2;
            }
            uint Parent = ReadU32(Block, O); O += 4;
            uint NextOrphan = 0;
            if ((Flags & FlagDeleteOpen) != 0)
            {
                NextOrphan = ReadU32(Block, O); O += 4;
            }
            if (O != InodeHeaderSize)
            {
                Complete = false;
                return false;
            }
            int Count = (BlockSize - O) / 4;
            uint[] Entries = new uint[Count];
            for (int I = 0; I < Count; I++)
                Entries[I] = ReadU32(Block, O + I * 4);
            Inode = new Inode
            {
                Number = InodeNumber,
                Size = Size,
                Blocks = Blocks,
                ATime = ATime,
                MTime = MTime,
                CTime = CTime,
                Uid = Uid,
                Gid = Gid,
                RawMode = RawMode,
                NLink = (NLink == 0) ? 1 : NLink,
                ParentInode = Parent,
                Entries = Entries
            };
            InodeCache[InodeNumber] = Inode;
            return true;
        }

        private byte[] ReadMetaNode(int BlockNumber, uint Signature, ref bool Complete)
        {
            if (!MetaBlockCache.TryGetValue(BlockNumber, out byte[] Block))
            {
                Block = GetBlockBytes(BlockNumber);
                MetaBlockCache[BlockNumber] = Block;
            }
            if (!ValidateMeta(Block, Signature, VolumeSequence))
            {
                Complete = false;
                return null;
            }
            return Block;
        }

        private bool TryGetDataBlock(Inode Inode, uint LogicalBlock, out uint PhysicalBlock,
            ref bool Complete)
        {
            PhysicalBlock = 0;
            if (LogicalBlock >= (uint)(Inode.Entries.Length * Math.Max(1, DirectPointers)))
            {
                // Deeper upper-bound check is done while descending.
            }
            int Direct = DirectPointers;
            int IndCount = IndirectPointers;
            int IndEntries = IndirectEntries;
            if (LogicalBlock < (uint)Direct)
            {
                if (LogicalBlock >= (uint)Inode.Entries.Length)
                    return false;
                PhysicalBlock = Inode.Entries[LogicalBlock];
                return true;
            }
            long Relative = (long)LogicalBlock - Direct;
            long IndirCapacity = (long)IndCount * IndEntries;
            if (Relative < IndirCapacity)
            {
                int IndIndex = (int)(Relative / IndEntries);
                int Inner = (int)(Relative % IndEntries);
                int EntryIndex = Direct + IndIndex;
                if (EntryIndex >= Inode.Entries.Length)
                {
                    Complete = false;
                    return false;
                }
                uint IndBlock = Inode.Entries[EntryIndex];
                if (IndBlock == 0)
                    return true;
                if (IndBlock >= (uint)BlockCount)
                {
                    Complete = false;
                    return false;
                }
                byte[] Block = ReadMetaNode((int)IndBlock, SigIndir, ref Complete);
                if (Block == null)
                    return false;
                if (ReadU32(Block, 16) != Inode.Number)
                {
                    Complete = false;
                    return false;
                }
                int Count = (BlockSize - 20) / 4;
                if (Inner >= Count)
                    return false;
                PhysicalBlock = ReadU32(Block, 20 + Inner * 4);
                return true;
            }
            long DRelative = Relative - IndirCapacity;
            long DindirCap = (long)IndEntries * IndEntries;
            int DIndex = (int)(DRelative / DindirCap);
            long InnerD = DRelative % DindirCap;
            int Outer = (int)(InnerD / IndEntries);
            int InnerOff = (int)(InnerD % IndEntries);
            int DEntryIndex = Direct + IndCount + DIndex;
            if (DEntryIndex >= Inode.Entries.Length)
            {
                Complete = false;
                return false;
            }
            uint DBlock = Inode.Entries[DEntryIndex];
            if (DBlock == 0)
                return true;
            if (DBlock >= (uint)BlockCount)
            {
                Complete = false;
                return false;
            }
            byte[] DNode = ReadMetaNode((int)DBlock, SigDindir, ref Complete);
            if (DNode == null)
                return false;
            if (ReadU32(DNode, 16) != Inode.Number)
            {
                Complete = false;
                return false;
            }
            int DCount = (BlockSize - 20) / 4;
            if (Outer >= DCount)
                return false;
            uint IndBlock2 = ReadU32(DNode, 20 + Outer * 4);
            if (IndBlock2 == 0)
                return true;
            if (IndBlock2 >= (uint)BlockCount)
            {
                Complete = false;
                return false;
            }
            byte[] IndNode = ReadMetaNode((int)IndBlock2, SigIndir, ref Complete);
            if (IndNode == null)
                return false;
            if (ReadU32(IndNode, 16) != Inode.Number)
            {
                Complete = false;
                return false;
            }
            if (InnerOff >= DCount)
                return false;
            PhysicalBlock = ReadU32(IndNode, 20 + InnerOff * 4);
            return true;
        }

        private byte[] ReadInodeContent(Inode Inode, bool DirectoryBlocks, ref bool Complete)
        {
            if (Inode.Size == 0)
                return Array.Empty<byte>();
            if (Inode.Size > MaxSize)
            {
                Complete = false;
                return Array.Empty<byte>();
            }
            int Length = (int)Inode.Size;
            byte[] Content = new byte[Length];
            int Blocks = (Length + BlockSize - 1) / BlockSize;
            for (int B = 0; B < Blocks; B++)
            {
                if (!TryGetDataBlock(Inode, (uint)B, out uint Phys, ref Complete))
                {
                    Complete = false;
                    continue;
                }
                if (Phys == 0)
                    continue;
                if (Phys >= (uint)BlockCount)
                {
                    Complete = false;
                    continue;
                }
                byte[] Block = GetBlockBytes((int)Phys);
                if (Block == null)
                {
                    Complete = false;
                    continue;
                }
                if (DirectoryBlocks && !ValidateMeta(Block, SigDirectory, VolumeSequence))
                {
                    Complete = false;
                    continue;
                }
                int Copy = Math.Min(BlockSize, Length - B * BlockSize);
                Buffer.BlockCopy(Block, 0, Content, B * BlockSize, Copy);
            }
            return Content;
        }

        private DirectoryEntries ReadDirectory(Inode DirInode, ref bool Complete)
        {
            var Result = new DirectoryEntries();
            if (DirInode.Size == 0)
                return Result;
            if (DirInode.Size > MaxSize)
            {
                Complete = false;
                return Result;
            }
            ulong Size = DirInode.Size;
            int DirectBS = BlockSize;
            ulong FullBlocks = Size / (ulong)DirectBS;
            uint Rem = (uint)(Size % (ulong)DirectBS);
            ulong TotalEntriesU = FullBlocks * (ulong)DirentsPerBlock;
            if (Rem != 0)
            {
                if (Rem < 16)
                {
                    Complete = false;
                    return Result;
                }
                TotalEntriesU += (Rem - 16) / (ulong)DirentSize;
            }
            if (TotalEntriesU > int.MaxValue)
            {
                Complete = false;
                return Result;
            }
            int TotalEntries = (int)TotalEntriesU;
            int BlockCountD = (int)((Size + (ulong)BlockSize - 1) / (ulong)BlockSize);
            int EntryIndex = 0;
            for (int B = 0; B < BlockCountD; B++)
            {
                if (!TryGetDataBlock(DirInode, (uint)B, out uint Phys, ref Complete) || (Phys == 0) ||
                    (Phys >= (uint)BlockCount))
                {
                    Complete = false;
                    EntryIndex = Math.Min(TotalEntries, EntryIndex + DirentsPerBlock);
                    continue;
                }
                byte[] Block = ReadMetaNode((int)Phys, SigDirectory, ref Complete);
                if (Block == null)
                {
                    EntryIndex = Math.Min(TotalEntries, EntryIndex + DirentsPerBlock);
                    continue;
                }
                int Count = Math.Min(DirentsPerBlock, TotalEntries - EntryIndex);
                for (int I = 0; I < Count; I++)
                {
                    int Off = 16 + I * DirentSize;
                    uint ChildInode = ReadU32(Block, Off);
                    if (ChildInode == 0)
                        continue;
                    int NameLength = 0;
                    while ((NameLength < NameMax) && (Block[Off + 4 + NameLength] != 0))
                        NameLength++;
                    if (NameLength == 0)
                    {
                        Complete = false;
                        continue;
                    }
                    string Name;
                    try
                    {
                        Name = new UTF8Encoding(false, true).GetString(Block, Off + 4, NameLength);
                    }
                    catch
                    {
                        Complete = false;
                        continue;
                    }
                    if ((Name == ".") || (Name == "..") || (Name.IndexOf('/') >= 0) ||
                        (Name.IndexOf('\0') >= 0))
                    {
                        Complete = false;
                        continue;
                    }
                    Result.Items.Add(new DirectoryEntry { Name = Name, Inode = ChildInode });
                }
                EntryIndex += Count;
            }
            return Result;
        }

        private sealed class DirectoryEntries
        {
            public List<DirectoryEntry> Items = new List<DirectoryEntry>();
        }

        private sealed class DirectoryEntry
        {
            public string Name;
            public uint Inode;
        }

        private static DateTime GetTime(uint Sec, bool Use)
        {
            if (!Use || (Sec == 0))
                return DateTime.MinValue;
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(Sec).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private void WalkDirectory(uint DirInodeNumber, string ParentPath, HashSet<uint> ActiveDirs,
            int Depth, ref bool Complete, List<Entry> Entries)
        {
            if (Depth > 64)
            {
                Complete = false;
                return;
            }
            if (!TryReadInode(DirInodeNumber, out Inode DirInode, ref Complete))
            {
                Complete = false;
                return;
            }
            if (DirInode.Type != ModeDir)
            {
                Complete = false;
                return;
            }
            if (!ActiveDirs.Add(DirInodeNumber))
            {
                Complete = false;
                return;
            }
            var Dir = ReadDirectory(DirInode, ref Complete);
            foreach (var Item in Dir.Items)
            {
                string ChildPath = (ParentPath.Length == 0) ? Item.Name : ParentPath + "/" + Item.Name;
                if (!TryReadInode(Item.Inode, out Inode Child, ref Complete))
                {
                    Complete = false;
                    continue;
                }
                uint Type = Child.Type;
                var E = new Entry
                {
                    Name = Item.Name,
                    Path = ChildPath,
                    Mode = Child.Permissions,
                    User = Child.Uid,
                    Group = Child.Gid,
                    Modified = GetTime(Child.MTime, (Flags & FlagInodeTimestamps) != 0),
                    InodeNumber = Child.Number,
                    LinkCount = Child.NLink
                };
                if (Type == ModeDir)
                {
                    E.IsDirectory = true;
                    Entries.Add(E);
                    WalkDirectory(Child.Number, ChildPath, ActiveDirs, Depth + 1, ref Complete, Entries);
                }
                else if (Type == ModeReg)
                {
                    E.Content = ReadInodeContent(Child, false, ref Complete);
                    Entries.Add(E);
                }
                else if (Type == ModeLink)
                {
                    E.IsSymLink = true;
                    byte[] RawTarget = ReadInodeContent(Child, false, ref Complete);
                    int End = RawTarget.Length;
                    for (int I = 0; I < RawTarget.Length; I++)
                        if (RawTarget[I] == 0) { End = I; break; }
                    try
                    {
                        E.Target = new UTF8Encoding(false, true).GetString(RawTarget, 0, End);
                    }
                    catch
                    {
                        E.Target = "";
                        Complete = false;
                    }
                    E.Content = RawTarget;
                    Entries.Add(E);
                }
                else
                {
                    Complete = false;
                }
            }
            ActiveDirs.Remove(DirInodeNumber);
        }

        public static bool Detect(byte[] Raw) => TryParse(Raw) != null;

        public static RedfsImage TryParse(byte[] Raw)
        {
            if (!ParseMaster(Raw, out MasterData Master))
                return null;
            int BS = Master.BlockSize;
            int SectorSize = 1 << Master.SectorSizeP2;
            bool HasPosix = (Master.Flags & FlagApiPosix) != 0;
            bool HasDeleteOpen = (Master.Flags & FlagDeleteOpen) != 0;
            int MetaHeaderSize = 16 + 12 + (HasPosix ? 4 : 0) + (HasDeleteOpen ? 12 : 0);
            bool MR0Ok = TryValidateMetaRoot(Raw, FirstMetarootBlock, BS, SectorSize, MetaHeaderSize,
                HasPosix, HasDeleteOpen, out MetaRoot MR0);
            bool MR1Ok = TryValidateMetaRoot(Raw, FirstMetarootBlock + 1, BS, SectorSize, MetaHeaderSize,
                HasPosix, HasDeleteOpen, out MetaRoot MR1);
            MetaRoot Active = null;
            if (MR0Ok && MR1Ok)
                Active = (MR1.Sequence > MR0.Sequence) ? MR1 : MR0;
            else if (MR0Ok)
                Active = MR0;
            else if (MR1Ok)
                Active = MR1;
            else
                return null;

            var Temp = new RedfsImage(Raw, new Dictionary<uint, Inode>(), true, Array.Empty<Entry>(),
                0, 0, 0, DateTime.MinValue, Active, Master, Array.Empty<uint>());
            bool Complete = true;
            if (!Temp.TryReadInode(InodeRoot, out Inode RootInode, ref Complete))
                return null;
            if (RootInode.Type != ModeDir)
                return null;
            var Entries = new List<Entry>();
            Temp.WalkDirectory(InodeRoot, "", new HashSet<uint>(), 0, ref Complete, Entries);

            // Record allocated block numbers for diagnostics/checkers.
            var Used = new List<uint>();
            for (uint B = (uint)Temp.InodeTableStart; B < (uint)Temp.BlockCount; B++)
                if (Temp.IsBlockAllocated(B, false))
                    Used.Add(B);

            var Final = new RedfsImage(Raw, Temp.InodeCache, Complete, Entries.ToArray(),
                RootInode.Uid, RootInode.Gid, RootInode.Permissions,
                GetTime(RootInode.MTime, (Master.Flags & FlagInodeTimestamps) != 0),
                Active, Master, Used.ToArray());
            return Final;
        }
    }
}
