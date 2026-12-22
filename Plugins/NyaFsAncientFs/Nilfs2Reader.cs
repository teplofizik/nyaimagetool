using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only NILFS2 (Linux log-structured filesystem, revision 2) reader.
    /// Supports arbitrary 1..64 KiB block sizes, primary/secondary superblocks,
    /// clean super-root lookup with fallback log scan, DAT indirect block
    /// translation, direct and B-tree inode block maps, segment usage and
    /// checkpoint metadata, POSIX metadata, symlinks, devices, FIFOs, sockets,
    /// hardlink identities and incomplete/damaged volume reporting.
    /// </summary>
    public sealed class Nilfs2Reader : IFilesystemReader, IRootFsInfo, IDirectoryIdentity, IReadCompleteness
    {
        private enum NodeKind
        {
            File,
            Directory,
            SymLink,
            Char,
            Block,
            Fifo,
            Socket,
            Unknown
        }

        private sealed class Inode
        {
            public ulong Ino;
            public byte[] Raw = Array.Empty<byte>();
            public ulong Blocks;
            public ulong Size;
            public ulong CtimeSec;
            public ulong MtimeSec;
            public uint CtimeNsec;
            public uint MtimeNsec;
            public uint Uid;
            public uint Gid;
            public ushort FullMode;
            public ushort Links;
            public uint Flags;
            public ulong DeviceCode;
            public ulong Xattr;
            public uint Generation;
            public NodeKind Kind;
            public uint Perm => FullMode & Nilfs2Format.ModeMask;
            public byte[] Bmap => Raw.Skip(56).Take(56).ToArray();
        }

        private sealed class Node
        {
            public ulong Ino;
            public string Name = "";
            public string Path = "";
            public Node Parent;
            public NodeKind Kind;
            public uint Uid;
            public uint Gid;
            public uint Perm;
            public ushort Links;
            public ulong Size;
            public ulong Blocks;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public ulong DeviceCode;
            public Inode Inode;
            public string LinkTarget;
            public readonly List<Node> Children = new List<Node>();
            public readonly Dictionary<string, Node> ByName = new Dictionary<string, Node>(StringComparer.Ordinal);
        }

        private sealed class SuperblockInfo
        {
            public byte[] Raw = Array.Empty<byte>();
            public int SourceOffset;
            public uint Revision;
            public ushort MinorRevision;
            public ushort Magic;
            public ushort Bytes;
            public ushort Flags;
            public uint CrcSeed;
            public uint Checksum;
            public int BlockSize;
            public ulong NSegments;
            public ulong DevSize;
            public ulong FirstDataBlock;
            public uint BlocksPerSegment;
            public uint ReservedSegmentsPercentage;
            public ulong LastCno;
            public ulong LastPseg;
            public ulong LastSeq;
            public ulong FreeBlocksCount;
            public ulong Ctime;
            public ulong Mtime;
            public ulong Wtime;
            public ushort State;
            public ulong LastCheck;
            public uint CheckInterval;
            public uint CreatorOs;
            public uint FirstIno;
            public int InodeSize;
            public int DatEntrySize;
            public int CheckpointSize;
            public int SegmentUsageSize;
            public ulong FeatureCompat;
            public ulong FeatureCompatRo;
            public ulong FeatureIncompat;
            public byte[] Uuid = new byte[16];
            public string VolumeName = "";
        }

        private sealed class SuperRootInfo
        {
            public byte[] Raw = Array.Empty<byte>();
            public ulong PsegStart;
            public ulong Seq;
            public ulong Cno;
            public int SummaryBlockCount;
            public Inode Dat;
            public Inode Cp;
            public Inode Su;
        }

        private readonly byte[] Data;
        private readonly SuperblockInfo Sb;
        private readonly int BlockSize;
        private readonly int TotalBlocks;
        private readonly int NcmaxNonRoot;
        private Inode DatInode;
        private Inode CpInode;
        private Inode SuInode;
        private Inode IFilInode;
        private ulong CurrentCno;
        private readonly Node Root;
        private readonly HashSet<ulong> VisitedDirs = new HashSet<ulong>();
        private readonly Dictionary<ulong, Inode> InodeCache = new Dictionary<ulong, Inode>();

        public long VolumeBytes { get; private set; }
        public int BlockSizeBytes => BlockSize;
        public ulong TotalBlocksCount => (ulong)TotalBlocks;
        public ulong NSegments => Sb.NSegments;
        public uint BlocksPerSegment => Sb.BlocksPerSegment;
        public ulong CheckpointNumber => CurrentCno;
        public bool IsValidState => (Sb.State & Nilfs2Format.ValidFs) != 0;
        public string VolumeName => Sb.VolumeName;
        public string Uuid => Nilfs2Format.UuidString(Sb.Raw, 0x98);
        public byte[] UuidBytes => Nilfs2Format.CopySlice(Sb.Raw, 0x98, 16);
        public ulong LastCheckpoint => Sb.LastCno;
        public ulong LastPseg => Sb.LastPseg;
        public ulong LastSeq => Sb.LastSeq;
        public ulong FreeBlocksCount => Sb.FreeBlocksCount;
        public ulong Uid => Root.Uid;
        public ulong Gid => Root.Gid;
        public bool IsComplete { get; private set; } = true;

        public Nilfs2Reader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryReadSuperblock(this.Data, out Sb))
                throw new InvalidOperationException("Not a NILFS2 filesystem image");
            if ((Sb.FeatureIncompat != 0) || (Sb.FeatureCompat != 0))
                throw new InvalidOperationException("NILFS2: unsupported compatible/incompatible feature flags");
            BlockSize = Sb.BlockSize;
            if ((BlockSize < Nilfs2Format.MinBlockSize) || (BlockSize > Nilfs2Format.MaxBlockSize) ||
                !Nilfs2Format.IsPow2(BlockSize))
                throw new InvalidOperationException("NILFS2: invalid block size");
            if (Sb.DevSize < (ulong)(BlockSize * Nilfs2Format.MinSegmentBlocks))
                throw new InvalidOperationException("NILFS2: volume size is too small");
            if (Sb.DevSize > (ulong)Data.Length)
                throw new InvalidOperationException("NILFS2: image is truncated (volume extends past end)");
            VolumeBytes = checked((long)Sb.DevSize);
            TotalBlocks = checked((int)(Sb.DevSize / (ulong)BlockSize));
            NcmaxNonRoot = (BlockSize - 16) / 16;
            if ((NcmaxNonRoot < 4) || (Sb.BlockSize < 1024))
                throw new InvalidOperationException("NILFS2: invalid B-tree geometry");
            if ((Sb.InodeSize != Nilfs2Format.InodeSize) ||
                (Sb.DatEntrySize != Nilfs2Format.DatEntrySize) ||
                (Sb.CheckpointSize < Nilfs2Format.CheckpointSize) ||
                (Sb.SegmentUsageSize < Nilfs2Format.SegmentUsageSize))
                throw new InvalidOperationException("NILFS2: unsupported metadata entry sizes");

            // Try the super-root pointed to by the selected superblock first.
            bool Opened = false;
            bool Fallback = false;
            Inode RootInode = null;
            if (TryReadSuperRootAt(Sb.LastPseg, Sb.LastSeq, true, out SuperRootInfo Sr) &&
                TrySetMetadata(Sr) &&
                TryLoadCheckpoint(Sb.LastCno, out RootInode))
            {
                Opened = true;
            }

            if (!Opened)
            {
                // Scan all segments for the newest valid super root.
                SuperRootInfo Best = null;
                foreach (SuperRootInfo Candidate in ScanSuperRoots())
                {
                    if ((Best == null) ||
                        (Candidate.Cno > Best.Cno) ||
                        ((Candidate.Cno == Best.Cno) && (Candidate.Seq > Best.Seq)))
                        Best = Candidate;
                }
                if (Best == null)
                    throw new InvalidOperationException("NILFS2: valid super root not found");
                if (!TrySetMetadata(Best))
                    throw new InvalidOperationException("NILFS2: super root metadata is corrupted");
                if (!TryLoadCheckpoint(Best.Cno, out RootInode))
                    throw new InvalidOperationException("NILFS2: checkpoint or ifile metadata is corrupted");
                Fallback = true;
            }

            if (RootInode.Kind != NodeKind.Directory)
                throw new InvalidOperationException("NILFS2: root inode is not a directory");
            Root = BuildNode(RootInode, 2, "root", "", null);
            VisitedDirs.Add(Root.Ino);
            LoadDirectory(Root, 0);
            if (Fallback)
                IsComplete = false;
        }

        public static bool IsNilfs2(byte[] Data) => TryReadSuperblock(Data, out _);

        // ------------------------------------------------------------ superblock
        private static bool TryParseSuperblockAt(byte[] Data, int Offset, bool AllowSecondary, out SuperblockInfo Info)
        {
            Info = null;
            if ((Offset < 0) || (Offset + Nilfs2Format.SuperblockRecordSize > Data.Length))
                return false;
            byte[] Raw = Nilfs2Format.CopySlice(Data, Offset, Nilfs2Format.SuperblockRecordSize);
            if (Nilfs2Format.ReadLe16(Raw, 6) != Nilfs2Format.Magic)
                return false;
            uint Rev = Nilfs2Format.ReadLe32(Raw, 0);
            if (Rev != Nilfs2Format.CurrentRevision)
                return false;
            ushort Bytes = Nilfs2Format.ReadLe16(Raw, 8);
            if ((Bytes < Nilfs2Format.SuperblockBytes) || (Bytes > Nilfs2Format.SuperblockRecordSize))
                return false;
            uint Seed = Nilfs2Format.ReadLe32(Raw, 12);
            uint Stored = Nilfs2Format.ReadLe32(Raw, 16);
            byte[] Check = Nilfs2Format.CopySlice(Raw, 0, Bytes);
            Nilfs2Format.WriteLe32(Check, 16, 0);
            if (Nilfs2Format.Crc32Le(Seed, Check, 0, Bytes) != Stored)
                return false;
            uint Log = Nilfs2Format.ReadLe32(Raw, 20);
            if (Log > 6)
                return false;
            int Bs = 1 << ((int)Log + 10);
            if ((Bs < Nilfs2Format.MinBlockSize) || (Bs > Nilfs2Format.MaxBlockSize) || !Nilfs2Format.IsPow2(Bs))
                return false;
            ulong NSeg = Nilfs2Format.ReadLe64(Raw, 24);
            ulong DevSize = Nilfs2Format.ReadLe64(Raw, 32);
            ulong First = Nilfs2Format.ReadLe64(Raw, 40);
            uint Bps = Nilfs2Format.ReadLe32(Raw, 48);
            if ((NSeg == 0) || (DevSize == 0) || (Bps < Nilfs2Format.MinSegmentBlocks) || !Nilfs2Format.IsPow2((int)Bps))
                return false;
            if (First >= Bps || First != (ulong)((4096 + Bs - 1) / Bs))
                return false;
            if (DevSize % (ulong)Bs != 0)
                return false;
            if (DevSize < (ulong)Bs * Bps * 2)
                return false;
            ulong LastCno = Nilfs2Format.ReadLe64(Raw, 56);
            ulong LastPseg = Nilfs2Format.ReadLe64(Raw, 64);
            ulong LastSeq = Nilfs2Format.ReadLe64(Raw, 72);
            if ((LastCno < 1) || (LastPseg >= DevSize / (ulong)Bs))
                return false;
            int InodeSize = Nilfs2Format.ReadLe16(Raw, 144);
            int DatSize = Nilfs2Format.ReadLe16(Raw, 146);
            int CpSize = Nilfs2Format.ReadLe16(Raw, 148);
            int SuSize = Nilfs2Format.ReadLe16(Raw, 150);
            if ((InodeSize < Nilfs2Format.MinInodeSize) || (InodeSize > Bs) ||
                (DatSize < 32) || (CpSize < Nilfs2Format.CheckpointSize) || (SuSize < Nilfs2Format.SegmentUsageSize))
                return false;
            Info = new SuperblockInfo
            {
                Raw = Raw,
                SourceOffset = Offset,
                Revision = Rev,
                MinorRevision = Nilfs2Format.ReadLe16(Raw, 4),
                Magic = Nilfs2Format.ReadLe16(Raw, 6),
                Bytes = Bytes,
                Flags = Nilfs2Format.ReadLe16(Raw, 10),
                CrcSeed = Seed,
                Checksum = Stored,
                BlockSize = Bs,
                NSegments = NSeg,
                DevSize = DevSize,
                FirstDataBlock = First,
                BlocksPerSegment = Bps,
                ReservedSegmentsPercentage = Nilfs2Format.ReadLe32(Raw, 52),
                LastCno = LastCno,
                LastPseg = LastPseg,
                LastSeq = LastSeq,
                FreeBlocksCount = Nilfs2Format.ReadLe64(Raw, 80),
                Ctime = Nilfs2Format.ReadLe64(Raw, 88),
                Mtime = Nilfs2Format.ReadLe64(Raw, 96),
                Wtime = Nilfs2Format.ReadLe64(Raw, 104),
                State = Nilfs2Format.ReadLe16(Raw, 116),
                LastCheck = Nilfs2Format.ReadLe64(Raw, 120),
                CheckInterval = Nilfs2Format.ReadLe32(Raw, 128),
                CreatorOs = Nilfs2Format.ReadLe32(Raw, 132),
                FirstIno = Nilfs2Format.ReadLe32(Raw, 140),
                InodeSize = InodeSize,
                DatEntrySize = DatSize,
                CheckpointSize = CpSize,
                SegmentUsageSize = SuSize,
                FeatureCompat = Nilfs2Format.ReadLe64(Raw, 0x100),
                FeatureCompatRo = Nilfs2Format.ReadLe64(Raw, 0x108),
                FeatureIncompat = Nilfs2Format.ReadLe64(Raw, 0x110),
                Uuid = Nilfs2Format.CopySlice(Raw, 0x98, 16),
                VolumeName = Nilfs2Format.VolumeLabel(Raw)
            };
            return true;
        }

        private static bool TryReadSuperblock(byte[] Data, out SuperblockInfo Info)
        {
            Info = null;
            if ((Data == null) || (Data.Length < 2048))
                return false;
            bool P = TryParseSuperblockAt(Data, Nilfs2Format.SuperblockOffset, false, out SuperblockInfo Sb1);
            int Sb2Off = ((Data.Length >> 12) - 1) << 12;
            SuperblockInfo Sb2 = null;
            bool S = (Sb2Off > 0) && TryParseSuperblockAt(Data, Sb2Off, true, out Sb2);
            if (!P && !S)
                return false;
            if (S && (!P || (Sb2.LastCno > Sb1.LastCno)))
                Info = Sb2;
            else
                Info = Sb1;
            if (Info.DevSize > (ulong)Data.Length)
                return false;
            return true;
        }

        // ------------------------------------------------------------ log / super root
        private bool TryReadSuperRootAt(ulong PsegStart, ulong ExpectedSeq, bool RequireSr, out SuperRootInfo Info)
        {
            Info = null;
            if ((PsegStart >= (ulong)TotalBlocks) || (PsegStart > (ulong)int.MaxValue / (ulong)BlockSize))
                return false;
            ulong SegNum = PsegStart / Sb.BlocksPerSegment;
            if (SegNum >= Sb.NSegments)
                return false;
            ulong SegStart = SegNum == 0 ? Sb.FirstDataBlock : SegNum * Sb.BlocksPerSegment;
            ulong SegEnd = SegNum * Sb.BlocksPerSegment + Sb.BlocksPerSegment - 1;
            if ((PsegStart < SegStart) || (PsegStart > SegEnd))
                return false;
            int Off = checked((int)PsegStart * BlockSize);
            if (Off + BlockSize > Data.Length)
                return false;
            if (Nilfs2Format.ReadLe32(Data, Off + 8) != Nilfs2Format.SegmentSummaryMagic)
                return false;
            int SsBytes = Nilfs2Format.ReadLe16(Data, Off + 12);
            int SsFlags = Nilfs2Format.ReadLe16(Data, Off + 14);
            ulong SsSeq = Nilfs2Format.ReadLe64(Data, Off + 16);
            ulong SsNext = Nilfs2Format.ReadLe64(Data, Off + 32);
            uint NB = Nilfs2Format.ReadLe32(Data, Off + 40);
            uint NFinfo = Nilfs2Format.ReadLe32(Data, Off + 44);
            uint SumBytes = Nilfs2Format.ReadLe32(Data, Off + 48);
            ulong SsCno = Nilfs2Format.ReadLe64(Data, Off + 56);
            if ((SsBytes < Nilfs2Format.SegmentSummarySize) || (SsBytes > BlockSize))
                return false;
            if (SsSeq != ExpectedSeq)
                return false;
            if ((NB < 2) || (NB > BlocksLeftInSegment(PsegStart, SegEnd)))
                return false;
            if ((SumBytes < (uint)SsBytes) || (SumBytes > (ulong)NB * (ulong)BlockSize))
                return false;
            int NSumBlk = (int)((SumBytes + (uint)BlockSize - 1) / (uint)BlockSize);
            if ((NSumBlk < 1) || (NSumBlk + 1 > NB))
                return false;
            // Summary checksum: crc32(seed, summary bytes [8..sumbytes)).
            uint SsSum = Nilfs2Format.ReadLe32(Data, Off + 4);
            uint CalcSum = Nilfs2Format.Crc32Le(Sb.CrcSeed, Data, Off + 8, checked((int)SumBytes - 8));
            if (CalcSum != SsSum)
                return false;
            // Data checksum: crc32(seed, [pseg_start+4 .. pseg_start+nblocks)).
            uint SsDataSum = Nilfs2Format.ReadLe32(Data, Off);
            uint CalcData = Nilfs2Format.Crc32Le(Sb.CrcSeed, Data, Off + 4,
                checked((int)NB * BlockSize) - 4);
            if (CalcData != SsDataSum)
                return false;
            bool HasSr = (SsFlags & Nilfs2Format.SsSuperRoot) != 0;
            if (RequireSr && !HasSr)
                return false;
            if (SsNext != 0 && SsNext > (ulong)TotalBlocks)
                return false;
            if (!HasSr)
                return false;
            int SrOff = checked((int)(PsegStart + NB - 1) * BlockSize);
            if (SrOff + Nilfs2Format.SuperRootSize > Data.Length)
                return false;
            byte[] SrRaw = Nilfs2Format.CopySlice(Data, SrOff, Nilfs2Format.SuperRootSize);
            int SrBytes = Nilfs2Format.ReadLe16(SrRaw, 4);
            int SrFlags = Nilfs2Format.ReadLe16(SrRaw, 6);
            if (SrBytes != Nilfs2Format.SuperRootSize)
                return false;
            uint StoredSum = Nilfs2Format.ReadLe32(SrRaw, 0);
            if (Nilfs2Format.Crc32Le(Sb.CrcSeed, SrRaw, 4, SrBytes - 4) != StoredSum)
                return false;
            Info = new SuperRootInfo
            {
                Raw = SrRaw,
                PsegStart = PsegStart,
                Seq = SsSeq,
                Cno = SsCno,
                SummaryBlockCount = NSumBlk,
                Dat = ParseInode(SrRaw, 16, Nilfs2Format.DatInode),
                Cp = ParseInode(SrRaw, 16 + 128, Nilfs2Format.CpFileInode),
                Su = ParseInode(SrRaw, 16 + 256, Nilfs2Format.SuFileInode)
            };
            return true;
        }

        private int BlocksLeftInSegment(ulong PsegStart, ulong SegEnd) =>
            checked((int)(SegEnd - PsegStart + 1));

        private IEnumerable<SuperRootInfo> ScanSuperRoots()
        {
            for (ulong Seg = 0; Seg < Sb.NSegments; Seg++)
            {
                ulong SegStart = Seg == 0 ? Sb.FirstDataBlock : Seg * Sb.BlocksPerSegment;
                ulong SegEnd = Seg * Sb.BlocksPerSegment + Sb.BlocksPerSegment - 1;
                if (SegEnd >= (ulong)TotalBlocks)
                    break;
                ulong P = SegStart;
                while (P + 1 < SegEnd)
                {
                    int Off = checked((int)P * BlockSize);
                    if ((Off + BlockSize > Data.Length) ||
                        (Nilfs2Format.ReadLe32(Data, Off + 8) != Nilfs2Format.SegmentSummaryMagic))
                        break;
                    uint NB = Nilfs2Format.ReadLe32(Data, Off + 40);
                    if ((NB < 2) || (NB > BlocksLeftInSegment(P, SegEnd)))
                        break;
                    int SsFlags = Nilfs2Format.ReadLe16(Data, Off + 14);
                    ulong SsSeq = Nilfs2Format.ReadLe64(Data, Off + 16);
                    if ((SsFlags & Nilfs2Format.SsSuperRoot) != 0 &&
                        TryReadSuperRootAt(P, SsSeq, true, out SuperRootInfo Sr))
                        yield return Sr;
                    P += NB;
                }
            }
        }

        // ------------------------------------------------------------ metadata / bmap / DAT
        private bool TrySetMetadata(SuperRootInfo Sr)
        {
            if ((Sr.Dat == null) || (Sr.Cp == null) || (Sr.Su == null) ||
                (Sr.Dat.Kind != NodeKind.File) || (Sr.Cp.Kind != NodeKind.File) || (Sr.Su.Kind != NodeKind.File))
                return false;
            DatInode = Sr.Dat;
            CpInode = Sr.Cp;
            SuInode = Sr.Su;
            return true;
        }

        private static Inode ParseInode(byte[] Raw, int Offset, ulong Ino)
        {
            byte[] InodeRaw = Nilfs2Format.CopySlice(Raw, Offset, Nilfs2Format.InodeSize);
            ushort FullMode = Nilfs2Format.ReadLe16(InodeRaw, 48);
            NodeKind Kind;
            switch (FullMode & Nilfs2Format.ModeTypeMask)
            {
                case Nilfs2Format.ModeFile: Kind = NodeKind.File; break;
                case Nilfs2Format.ModeDir: Kind = NodeKind.Directory; break;
                case Nilfs2Format.ModeSymlink: Kind = NodeKind.SymLink; break;
                case Nilfs2Format.ModeChar: Kind = NodeKind.Char; break;
                case Nilfs2Format.ModeBlock: Kind = NodeKind.Block; break;
                case Nilfs2Format.ModeFifo: Kind = NodeKind.Fifo; break;
                case Nilfs2Format.ModeSocket: Kind = NodeKind.Socket; break;
                default: Kind = NodeKind.Unknown; break;
            }
            return new Inode
            {
                Ino = Ino,
                Raw = InodeRaw,
                Blocks = Nilfs2Format.ReadLe64(InodeRaw, 0),
                Size = Nilfs2Format.ReadLe64(InodeRaw, 8),
                CtimeSec = Nilfs2Format.ReadLe64(InodeRaw, 16),
                MtimeSec = Nilfs2Format.ReadLe64(InodeRaw, 24),
                CtimeNsec = Nilfs2Format.ReadLe32(InodeRaw, 32),
                MtimeNsec = Nilfs2Format.ReadLe32(InodeRaw, 36),
                Uid = Nilfs2Format.ReadLe32(InodeRaw, 40),
                Gid = Nilfs2Format.ReadLe32(InodeRaw, 44),
                FullMode = FullMode,
                Links = Nilfs2Format.ReadLe16(InodeRaw, 50),
                Flags = Nilfs2Format.ReadLe32(InodeRaw, 52),
                DeviceCode = Nilfs2Format.ReadLe64(InodeRaw, 56),
                Xattr = Nilfs2Format.ReadLe64(InodeRaw, 112),
                Generation = Nilfs2Format.ReadLe32(InodeRaw, 120),
                Kind = Kind
            };
        }

        private bool TryReadPhysical(ulong Phys, out byte[] Block)
        {
            Block = null;
            if ((Phys == 0) || (Phys >= (ulong)TotalBlocks))
                return false;
            long Off = checked((long)Phys * BlockSize);
            if (Off + BlockSize > Data.Length)
                return false;
            Block = Nilfs2Format.CopySlice(Data, checked((int)Off), BlockSize);
            return true;
        }

        private bool TryBmapLookup(byte[] Bmap, bool VirtualPtrs, ulong Key, out ulong RawPtr)
        {
            RawPtr = 0;
            if ((Bmap == null) || (Bmap.Length < 56))
                return false;
            if ((Bmap[0] & Nilfs2Format.BmapLarge) == 0)
            {
                if (Key > 5)
                    return false;
                ulong DirectPtr = Nilfs2Format.ReadLe64(Bmap, 8 + (int)Key * 8);
                if (DirectPtr == 0)
                    return false;
                RawPtr = DirectPtr;
                return true;
            }
            // B-tree root embedded in the inode bmap area (56 bytes).
            int Level = Bmap[1];
            int NChild = Nilfs2Format.ReadLe16(Bmap, 2);
            if ((Level < 1) || (Level >= 15) || (NChild < 1) || (NChild > 3))
                return false;
            byte[] Node = Bmap;
            int Ncmax = 3;
            int KeysOff = 8;
            int PtrsOff = 32;
            bool Found = NodeLookup(Node, KeysOff, Ncmax, Level, NChild, Key, out int Index);
            if ((Index < 0) || (Index >= NChild))
                return false;
            ulong Ptr = Nilfs2Format.ReadLe64(Node, PtrsOff + Index * 8);
            while (Level > 1)
            {
                if (!TryTranslatePtr(VirtualPtrs, Ptr, out ulong Phys))
                    return false;
                if (!TryReadPhysical(Phys, out Node))
                    return false;
                if ((Node[0] & 0x01) != 0) // non-root node must not have ROOT flag
                    return false;
                int ChildLevel = Node[1];
                NChild = Nilfs2Format.ReadLe16(Node, 2);
                if ((ChildLevel != Level - 1) || (NChild < 1) || (NChild > NcmaxNonRoot))
                    return false;
                Level = ChildLevel;
                Ncmax = NcmaxNonRoot;
                KeysOff = 16;
                PtrsOff = 16 + Ncmax * 8;
                if (!Found)
                    Found = NodeLookup(Node, KeysOff, Ncmax, Level, NChild, Key, out Index);
                else
                    Index = 0;
                if ((Index < 0) || (Index >= NChild))
                    return false;
                Ptr = Nilfs2Format.ReadLe64(Node, PtrsOff + Index * 8);
            }
            if (!Found || (Ptr == 0))
                return false;
            RawPtr = Ptr;
            return true;
        }

        private static bool NodeLookup(byte[] Node, int KeysOff, int Ncmax, int Level, int NChild,
            ulong Key, out int Index)
        {
            int Low = 0;
            int High = NChild - 1;
            Index = 0;
            int S = 0;
            while (Low <= High)
            {
                int Mid = (Low + High) / 2;
                Index = Mid;
                ulong NKey = Nilfs2Format.ReadLe64(Node, KeysOff + Mid * 8);
                if (NKey == Key)
                {
                    S = 0;
                    return true;
                }
                if (NKey < Key)
                {
                    Low = Mid + 1;
                    S = -1;
                }
                else
                {
                    High = Mid - 1;
                    S = 1;
                }
            }
            if (Level > 1)
            {
                if ((S > 0) && (Index > 0))
                    Index--;
            }
            else if (S < 0)
            {
                Index++;
            }
            return false;
        }

        private void PallocLocation(int EntrySize, ulong Nr, out ulong BlockOffset, out int EntryOffset)
        {
            ulong EntriesPerGroup = (ulong)BlockSize * 8;
            ulong EntriesPerBlock = (ulong)(BlockSize / EntrySize);
            ulong Group = Nr / EntriesPerGroup;
            ulong InGroup = Nr % EntriesPerGroup;
            ulong GroupsPerDesc = (ulong)(BlockSize / 4);
            ulong BlocksPerGroup = (EntriesPerGroup + EntriesPerBlock - 1) / EntriesPerBlock + 1;
            ulong DescBlock = (Group / GroupsPerDesc) * (GroupsPerDesc * BlocksPerGroup + 1);
            ulong BitmapBlock = DescBlock + 1 + (Group % GroupsPerDesc) * BlocksPerGroup;
            ulong EntryBlock = BitmapBlock + 1 + InGroup / EntriesPerBlock;
            BlockOffset = EntryBlock;
            EntryOffset = (int)(InGroup % EntriesPerBlock) * EntrySize;
        }

        private bool TryReadLogicalBlock(byte[] Bmap, bool VirtualPtrs, ulong Key, out byte[] Block)
        {
            Block = null;
            if (!TryBmapLookup(Bmap, VirtualPtrs, Key, out ulong RawPtr))
                return false;
            if (!TryTranslatePtr(VirtualPtrs, RawPtr, out ulong Phys))
                return false;
            return TryReadPhysical(Phys, out Block);
        }

        private bool TryTranslatePtr(bool VirtualPtrs, ulong Ptr, out ulong Phys)
        {
            Phys = Ptr;
            if (!VirtualPtrs)
                return (Ptr != 0) && (Ptr < (ulong)TotalBlocks);
            if (!TryDatTranslate(Ptr, out Phys))
                return false;
            return true;
        }

        private bool TryDatTranslate(ulong VBlock, out ulong Phys)
        {
            Phys = 0;
            if ((DatInode == null) || (VBlock == 0))
                return false;
            PallocLocation(Sb.DatEntrySize, VBlock, out ulong BlockOffset, out int EntryOffset);
            if (!TryReadLogicalBlock(DatInode.Bmap, false, BlockOffset, out byte[] Block))
                return false;
            if (EntryOffset + 32 > Block.Length)
                return false;
            ulong BlockNr = Nilfs2Format.ReadLe64(Block, EntryOffset);
            ulong Start = Nilfs2Format.ReadLe64(Block, EntryOffset + 8);
            ulong End = Nilfs2Format.ReadLe64(Block, EntryOffset + 16);
            if ((BlockNr == 0) || (BlockNr >= (ulong)TotalBlocks))
                return false;
            if ((Start > CurrentCno) || ((End != ulong.MaxValue) && (CurrentCno >= End)))
                return false;
            Phys = BlockNr;
            return true;
        }

        private bool TryReadIfileInode(ulong Ino, out Inode Result)
        {
            Result = null;
            if ((IFilInode == null) || (IFilInode.Kind != NodeKind.File))
                return false;
            PallocLocation(Sb.InodeSize, Ino, out ulong BlockOffset, out int EntryOffset);
            if (!TryReadLogicalBlock(IFilInode.Bmap, true, BlockOffset, out byte[] Block))
                return false;
            if (EntryOffset + Nilfs2Format.InodeSize > Block.Length)
                return false;
            Inode In = ParseInode(Block, EntryOffset, Ino);
            if ((In.Kind == NodeKind.Unknown) || (In.Links == 0))
                return false;
            Result = In;
            return true;
        }

        private bool TryLoadCheckpoint(ulong Cno, out Inode RootInode)
        {
            RootInode = null;
            if ((Cno < 1) || (CpInode == null))
                return false;
            CurrentCno = Cno;
            int CpSize = Sb.CheckpointSize;
            int FirstOffset = (32 + CpSize - 1) / CpSize;
            ulong EntryIndex = Cno + (ulong)FirstOffset - 1;
            ulong EntriesPerBlock = (ulong)(BlockSize / CpSize);
            ulong BlockOff = EntryIndex / EntriesPerBlock;
            int InBlock = (int)(EntryIndex % EntriesPerBlock);
            if (!TryReadLogicalBlock(CpInode.Bmap, true, BlockOff, out byte[] CpBlock))
                return false;
            int Off = InBlock * CpSize;
            if (Off + Nilfs2Format.CheckpointSize > CpBlock.Length)
                return false;
            uint CpFlags = Nilfs2Format.ReadLe32(CpBlock, Off);
            if ((CpFlags & Nilfs2Format.CheckpointInvalid) != 0)
                return false;
            ulong CpCno = Nilfs2Format.ReadLe64(CpBlock, Off + 24);
            if (CpCno != Cno)
                return false;
            IFilInode = ParseInode(CpBlock, Off + 64, Nilfs2Format.IFilInode);
            if (IFilInode.Kind != NodeKind.File)
                return false;
            if (!TryReadIfileInode(Nilfs2Format.RootInode, out RootInode))
                return false;
            return true;
        }

        // ------------------------------------------------------------ tree reading
        private static DateTime ToTime(ulong Sec, uint Nsec)
        {
            try
            {
                long S = Sec > 253402300799UL ? 253402300799L : (long)Sec;
                long Ticks = S * TimeSpan.TicksPerSecond + Math.Min(Nsec, 999_999_999u) / 100L;
                return DateTimeOffset.FromUnixTimeSeconds(S).UtcDateTime.AddTicks(
                    Math.Min(Nsec, 999_999_999u) / 100L);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private Node BuildNode(Inode In, ulong Ino, string Name, string Path, Node Parent)
        {
            var N = new Node
            {
                Ino = Ino,
                Name = Name,
                Path = Path,
                Parent = Parent,
                Kind = In.Kind,
                Uid = In.Uid,
                Gid = In.Gid,
                Perm = In.Perm,
                Links = In.Links,
                Size = In.Kind == NodeKind.Directory ? 0 : In.Size,
                Blocks = In.Blocks,
                Created = ToTime(In.CtimeSec, In.CtimeNsec),
                Modified = ToTime(In.MtimeSec, In.MtimeNsec),
                DeviceCode = In.DeviceCode,
                Inode = In
            };
            return N;
        }

        private void LoadDirectory(Node Dir, int Depth)
        {
            if (Depth > 64)
            {
                IsComplete = false;
                return;
            }
            if ((Dir.Inode == null) || (Dir.Inode.Kind != NodeKind.Directory))
                return;
            if (Dir.Inode.Size == 0)
                return;
            if (Dir.Inode.Size > (ulong)int.MaxValue)
            {
                IsComplete = false;
                return;
            }
            int Size = (int)Dir.Inode.Size;
            int Blocks = (Size + BlockSize - 1) / BlockSize;
            var Names = new HashSet<string>(StringComparer.Ordinal);
            for (int B = 0; B < Blocks; B++)
            {
                if (!TryReadFileBlock(Dir.Inode, true, (ulong)B, out byte[] Block, out _))
                {
                    IsComplete = false;
                    continue;
                }
                int Pos = 0;
                int Limit = Math.Min(BlockSize, Size - B * BlockSize);
                while (Pos + 12 <= Limit)
                {
                    ulong ChildIno = Nilfs2Format.ReadLe64(Block, Pos);
                    int RecLen = Nilfs2Format.ReadLe16(Block, Pos + 8);
                    if (RecLen == 0xFFFF)
                        RecLen = 65536;
                    int NameLen = Block[Pos + 10];
                    int FileType = Block[Pos + 11];
                    if ((RecLen < 12) || ((RecLen & 7) != 0) || (Pos + RecLen > BlockSize) ||
                        (NameLen > RecLen - 12))
                    {
                        IsComplete = false;
                        break;
                    }
                    if (ChildIno != 0)
                    {
                        string Name = Encoding.UTF8.GetString(Block, Pos + 12, NameLen);
                        if ((Name == ".") || (Name == ".."))
                        {
                            // valid self/parent links
                        }
                        else if ((Name.Length == 0) || (Name.IndexOf('/') >= 0) || (Name.IndexOf('\0') >= 0))
                        {
                            IsComplete = false;
                        }
                        else if (Names.Contains(Name))
                        {
                            IsComplete = false;
                        }
                        else
                        {
                            Names.Add(Name);
                            if (Depth >= 64)
                            {
                                IsComplete = false;
                            }
                            else if (!InodeCache.TryGetValue(ChildIno, out Inode ChildIn) &&
                                     !TryReadIfileInode(ChildIno, out ChildIn))
                            {
                                IsComplete = false;
                            }
                            else
                            {
                                InodeCache[ChildIno] = ChildIn;
                                string ChildPath = Dir.Path.Length == 0 ? Name : Dir.Path + "/" + Name;
                                Node Child = BuildNode(ChildIn, ChildIno, Name, ChildPath, Dir);
                                if (FileType != Nilfs2Format.FtUnknown &&
                                    FileType != Nilfs2Format.FileTypeFromMode((uint)ChildIn.FullMode))
                                    IsComplete = false;
                                if (Child.Kind == NodeKind.Directory)
                                {
                                    if (VisitedDirs.Contains(ChildIno))
                                    {
                                        IsComplete = false;
                                    }
                                    else
                                    {
                                        VisitedDirs.Add(ChildIno);
                                        Dir.ByName[Name] = Child;
                                        Dir.Children.Add(Child);
                                        LoadDirectory(Child, Depth + 1);
                                    }
                                }
                                else if (Child.Kind == NodeKind.Unknown)
                                {
                                    IsComplete = false;
                                }
                                else
                                {
                                    Dir.ByName[Name] = Child;
                                    Dir.Children.Add(Child);
                                }
                            }
                        }
                    }
                    Pos += RecLen;
                }
            }
        }

        private bool TryReadFileBlock(Inode In, bool VirtualPtrs, ulong Key, out byte[] Block, out bool Hole)
        {
            Block = null;
            Hole = false;
            if (!TryBmapLookup(In.Bmap, VirtualPtrs, Key, out ulong RawPtr))
            {
                // Unallocated key is a valid sparse hole.
                Hole = true;
                return true;
            }
            if (!TryTranslatePtr(VirtualPtrs, RawPtr, out ulong Phys))
                return false;
            return TryReadPhysical(Phys, out Block);
        }

        private byte[] ReadContent(Node Node)
        {
            if ((Node == null) || (Node.Inode == null))
                return null;
            if (Node.Inode.Size > (ulong)int.MaxValue)
            {
                IsComplete = false;
                return Array.Empty<byte>();
            }
            int Size = (int)Node.Inode.Size;
            if (Size == 0)
                return Array.Empty<byte>();
            byte[] Result = new byte[Size];
            int Blocks = (Size + BlockSize - 1) / BlockSize;
            for (int I = 0; I < Blocks; I++)
            {
                if (!TryReadFileBlock(Node.Inode, true, (ulong)I, out byte[] Block, out bool Hole))
                {
                    IsComplete = false;
                    return Array.Empty<byte>();
                }
                if (Hole)
                    continue;
                int Copy = Math.Min(BlockSize, Size - I * BlockSize);
                Buffer.BlockCopy(Block, 0, Result, I * BlockSize, Copy);
            }
            return Result;
        }

        private Node Resolve(string Path)
        {
            if (String.IsNullOrEmpty(Path))
                return null;
            string P = Path.Replace('\\', '/');
            if ((P == "/") || (P == ""))
                return Root;
            string[] Parts = P.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            Node Cur = Root;
            foreach (string Part in Parts)
            {
                if (Part == ".")
                    continue;
                if (Part == "..")
                {
                    Cur = Cur.Parent ?? Root;
                    continue;
                }
                if ((Cur == null) || (Cur.Kind != NodeKind.Directory))
                    return null;
                if (!Cur.ByName.TryGetValue(Part, out Cur))
                    return null;
            }
            return Cur;
        }

        private static FilesystemItemType ToItemType(NodeKind Kind)
        {
            switch (Kind)
            {
                case NodeKind.Directory: return FilesystemItemType.Directory;
                case NodeKind.SymLink: return FilesystemItemType.SymLink;
                case NodeKind.Char: return FilesystemItemType.Character;
                case NodeKind.Block: return FilesystemItemType.Block;
                case NodeKind.Fifo: return FilesystemItemType.Fifo;
                case NodeKind.Socket: return FilesystemItemType.Socket;
                case NodeKind.File: return FilesystemItemType.File;
                default: return FilesystemItemType.Unknown;
            }
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || (Dir.Kind != NodeKind.Directory))
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(Dir.Children.Count);
            foreach (Node Child in Dir.Children)
            {
                uint Size = Child.Kind == NodeKind.Directory
                    ? 0u
                    : (uint)Math.Min(Child.Size, UInt32.MaxValue);
                var E = new FilesystemEntry(ToItemType(Child.Kind), Child.Path, Child.Uid, Child.Gid,
                    Child.Perm, Size)
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    InodeId = Child.Ino,
                    LinkCount = Child.Links == 0 ? 1u : Child.Links
                };
                Result.Add(E);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            Node N = Resolve(Path);
            if ((N == null) || (N.Kind != NodeKind.File))
                return null;
            return ReadContent(N);
        }

        public string ReadLink(string Path)
        {
            Node N = Resolve(Path);
            if ((N == null) || (N.Kind != NodeKind.SymLink))
                return null;
            if (N.LinkTarget == null)
            {
                byte[] Bytes = ReadContent(N);
                if (Bytes == null)
                    return null;
                N.LinkTarget = Encoding.UTF8.GetString(Bytes);
            }
            return N.LinkTarget;
        }

        public DeviceInfo ReadDevice(string Path)
        {
            Node N = Resolve(Path);
            if ((N == null) || ((N.Kind != NodeKind.Char) && (N.Kind != NodeKind.Block)))
                return null;
            Nilfs2Format.DecodeDevice(N.DeviceCode, out uint Major, out uint Minor);
            return new DeviceInfo(Major, Minor);
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root.Uid;
            Group = Root.Gid;
            Mode = Root.Perm;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || (Dir.Kind != NodeKind.Directory))
                return null;
            return "nilfs2:" + Dir.Ino;
        }
    }
}
