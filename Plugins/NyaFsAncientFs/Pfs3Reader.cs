using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only Amiga PFS3/PFS2 (Professional File System) reader.
    /// Supports PFS\1, PFS\2 (extended), AFS\1, muAF and muPF disk types,
    /// 1024/2048/4096-byte reserved blocks with 512-byte data sectors,
    /// split and non-split anode numbering, small and SUPERINDEX anode
    /// indexes, directory extension fields (UID/GID/protection/fsizex),
    /// soft links, hard links and long filenames (up to 107 bytes).
    /// Raw PFS partitions and RDB (.hdf) wrappers are both accepted.
    /// </summary>
    public sealed class Pfs3Reader : IFilesystemReader, IRootFsInfo,
        IDirectoryIdentity, IReadCompleteness
    {
        private enum NodeKind
        {
            File,
            Directory,
            SymLink
        }

        private sealed class Anode
        {
            public uint ClusterSize;
            public uint BlockNumber;
            public uint Next;
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public Node Parent;
            public NodeKind Kind;
            public uint AnodeNumber;
            public ulong Size;
            public uint User;
            public uint Group;
            public uint Perm;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public string SymlinkTarget;
            public bool IsHardlink;
            public int LinkCount = 1;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly long BaseOffset;
        private readonly long VolumeLength;
        private readonly int ReservedBlockSize;
        private readonly int ResCluster;
        private readonly int AnodesPerBlock;
        private readonly int IndexPerBlock;
        private readonly bool SplitAnodes;
        private readonly bool LargeMode;
        private readonly bool DirExtension;
        private readonly bool LongNames;
        private readonly bool LargeFile;
        private readonly uint[] BitmapIndexes;
        private readonly uint[] IndexBlocks;
        private readonly uint[] SuperIndex;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly List<Node> AllNodes = new List<Node>();
        private readonly Node Root;
        private readonly Dictionary<uint, ulong> AnodeFileSizes = new Dictionary<uint, ulong>();
        private readonly Dictionary<uint, int> AnodeLinkCounts = new Dictionary<uint, int>();

        public long VolumeBytes => VolumeLength;
        public string VolumeName { get; private set; } = "";
        public uint TotalBlocks { get; private set; }
        public uint FreeBlocks { get; private set; }
        public uint DiskType { get; private set; }
        public uint Options { get; private set; }
        public int ReservedBlockBytes => ReservedBlockSize;
        public int DataBlockBytes => Pfs3Format.SectorSize;
        public bool IsComplete { get; private set; } = true;

        public Pfs3Reader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!Pfs3Format.TryFindVolume(this.Data, out long Offset, out long Length))
                throw new InvalidOperationException("Not a PFS3/PFS2 filesystem image");
            BaseOffset = Offset;
            VolumeLength = Length;

            byte[] RootData = new byte[Pfs3Format.SectorSize];
            if (!ReadRaw(2 * Pfs3Format.SectorSize, RootData, 0, RootData.Length))
                throw new InvalidOperationException("PFS3 root block is missing");
            DiskType = Pfs3Format.ReadBe32(RootData, 0);
            if (!Pfs3Format.IsPfsDiskType(DiskType))
                throw new InvalidOperationException("Invalid PFS3/PFS2 disk type");
            Options = Pfs3Format.ReadBe32(RootData, 4);
            uint Datestamp = Pfs3Format.ReadBe32(RootData, 8);
            ushort CreationDay = Pfs3Format.ReadBe16(RootData, 0x0C);
            ushort CreationMinute = Pfs3Format.ReadBe16(RootData, 0x0E);
            ushort CreationTick = Pfs3Format.ReadBe16(RootData, 0x10);
            ushort Protection = Pfs3Format.ReadBe16(RootData, 0x12);
            int NameLen = RootData[0x14];
            if (NameLen > 31)
                NameLen = 31;
            VolumeName = Pfs3Format.DecodeLatin1(RootData, 0x15, NameLen);
            uint LastReserved = Pfs3Format.ReadBe32(RootData, 0x34);
            uint FirstReserved = Pfs3Format.ReadBe32(RootData, 0x38);
            uint ReservedFree = Pfs3Format.ReadBe32(RootData, 0x3C);
            ReservedBlockSize = Pfs3Format.ReadBe16(RootData, 0x40);
            int RblkCluster = Pfs3Format.ReadBe16(RootData, 0x42);
            FreeBlocks = Pfs3Format.ReadBe32(RootData, 0x44);
            uint DiskSize = Pfs3Format.ReadBe32(RootData, 0x54);
            uint Extension = Pfs3Format.ReadBe32(RootData, 0x58);

            if ((ReservedBlockSize != 1024) && (ReservedBlockSize != 2048) &&
                (ReservedBlockSize != 4096))
                throw new InvalidOperationException("Invalid PFS3 reserved block size");
            if ((FirstReserved < 2) || (LastReserved <= FirstReserved))
                throw new InvalidOperationException("Invalid PFS3 reserved area");
            ResCluster = ReservedBlockSize / Pfs3Format.SectorSize;
            AnodesPerBlock = (ReservedBlockSize - Pfs3Format.AnodeBlockHeaderSize) / Pfs3Format.AnodeSize;
            IndexPerBlock = (ReservedBlockSize / 4) - 3;
            if ((AnodesPerBlock < 1) || (IndexPerBlock < 1))
                throw new InvalidOperationException("Invalid PFS3 geometry");
            SplitAnodes = (Options & Pfs3Format.ModeSplittedAnodes) != 0;
            LargeMode = (Options & Pfs3Format.ModeSuperindex) != 0;
            DirExtension = (Options & Pfs3Format.ModeDirExtension) != 0;
            LongNames = (Options & Pfs3Format.ModeLongfn) != 0;
            LargeFile = (Options & Pfs3Format.ModeLargefile) != 0;
            TotalBlocks = (DiskSize != 0) ? DiskSize : (uint)(VolumeLength / Pfs3Format.SectorSize);

            if (LargeMode)
            {
                BitmapIndexes = new uint[Pfs3Format.MaxBitmapIndex + 1];
                for (int I = 0; I < BitmapIndexes.Length; I++)
                    BitmapIndexes[I] = Pfs3Format.ReadBe32(RootData, 0x60 + I * 4);
                IndexBlocks = Array.Empty<uint>();
            }
            else
            {
                BitmapIndexes = new uint[Pfs3Format.MaxSmallBitmapIndex + 1];
                for (int I = 0; I < BitmapIndexes.Length; I++)
                    BitmapIndexes[I] = Pfs3Format.ReadBe32(RootData, 0x60 + I * 4);
                IndexBlocks = new uint[Pfs3Format.MaxSmallIndexNr + 1];
                int BaseOff = 0x60 + BitmapIndexes.Length * 4;
                for (int I = 0; I < IndexBlocks.Length; I++)
                    IndexBlocks[I] = Pfs3Format.ReadBe32(RootData, BaseOff + I * 4);
            }

            SuperIndex = new uint[Pfs3Format.MaxSuper + 1];
            if (((Options & Pfs3Format.ModeExtension) != 0) && (Extension != 0))
            {
                byte[] Ext = ReadReservedBlockRaw(Extension);
                if (Ext == null)
                    IsComplete = false;
                if ((Ext != null) && (Pfs3Format.ReadBe16(Ext, 0) == Pfs3Format.ExtensionId))
                {
                    for (int I = 0; I < SuperIndex.Length; I++)
                        SuperIndex[I] = Pfs3Format.ReadBe32(Ext, 0x40 + I * 4);
                }
                else
                    IsComplete = false;
            }

            DateTime RootDate = Pfs3Format.AmigaDateToDateTime(CreationDay, CreationMinute, CreationTick);
            Root = new Node
            {
                Name = "",
                Path = "",
                Kind = NodeKind.Directory,
                AnodeNumber = Pfs3Format.AnodeRootDir,
                Perm = Pfs3Format.ProtectionToPerm((byte)(Protection & 0xFF), true),
                User = 0,
                Group = 0,
                Created = RootDate,
                Modified = RootDate
            };
            Nodes[""] = Root;
            BuildDirectory(Root, Pfs3Format.AnodeRootDir, 0, new HashSet<uint>());

            // Resolve hardlink sizes and link counts by target anode.
            foreach (Node N in AllNodes)
            {
                if ((N.Kind != NodeKind.Directory) && AnodeFileSizes.TryGetValue(N.AnodeNumber, out ulong TargetSize))
                    N.Size = TargetSize;
                else if ((N.Kind == NodeKind.File) && (N.Size == 0) && N.IsHardlink)
                {
                    var Chain = GetAnodeChain(N.AnodeNumber);
                    if (Chain != null)
                    {
                        ulong Blocks = 0;
                        foreach (Anode A in Chain)
                            Blocks += A.ClusterSize;
                        N.Size = Blocks * (ulong)Pfs3Format.SectorSize;
                    }
                }
            }
            foreach (Node N in Root.Children)
                FixLinkCounts(N);
            Root.LinkCount = 1;
        }

        public static bool IsPfs3(byte[] Data)
        {
            return Pfs3Format.TryFindVolume(Data, out _, out _);
        }

        private void FixLinkCounts(Node Node)
        {
            foreach (Node Child in Node.Children)
                FixLinkCounts(Child);
            if (Node.Kind != NodeKind.Directory)
                AnodeLinkCounts.TryGetValue(Node.AnodeNumber, out Node.LinkCount);
            else
                Node.LinkCount = 1;
            if (Node.LinkCount < 1)
                Node.LinkCount = 1;
        }

        private bool ReadRaw(long RelativeOffset, byte[] Destination, int DestinationOffset, int Count)
        {
            long Start = BaseOffset + RelativeOffset;
            if ((RelativeOffset < 0) || (Count < 0) || (Start < 0) ||
                (Start + Count > Data.Length))
            {
                IsComplete = false;
                return false;
            }
            Buffer.BlockCopy(Data, (int)Start, Destination, DestinationOffset, Count);
            return true;
        }

        private byte[] ReadReservedBlockRaw(uint Sector)
        {
            long Offset = (long)Sector * Pfs3Format.SectorSize;
            if ((Offset < 0) || (Offset + ReservedBlockSize > VolumeLength))
                return null;
            byte[] Result = new byte[ReservedBlockSize];
            if (!ReadRaw(Offset, Result, 0, ReservedBlockSize))
                return null;
            return Result;
        }

        private byte[] ReadReservedBlock(uint Sector)
        {
            if (Sector == 0)
                return null;
            byte[] Result = ReadReservedBlockRaw(Sector);
            if (Result == null)
                IsComplete = false;
            return Result;
        }

        private uint ReadIndexEntry(uint IndexBlockSector, uint Index)
        {
            byte[] Block = ReadReservedBlock(IndexBlockSector);
            if (Block == null)
                return 0;
            int Offset = Pfs3Format.IndexBlockHeaderSize + checked((int)Index * 4);
            if ((Offset < 0) || (Offset + 4 > Block.Length))
            {
                IsComplete = false;
                return 0;
            }
            return Pfs3Format.ReadBe32(Block, Offset);
        }

        private uint ResolveAnodeBlock(uint SeqNr)
        {
            if (LargeMode)
            {
                long PerSuper = (long)IndexPerBlock * IndexPerBlock;
                uint SuperNr = (uint)(SeqNr / PerSuper);
                uint Rem = (uint)(SeqNr % PerSuper);
                uint IdxNr = Rem / (uint)IndexPerBlock;
                uint IdxOff = Rem % (uint)IndexPerBlock;
                if (SuperNr >= SuperIndex.Length)
                    return 0;
                uint SuperSector = SuperIndex[SuperNr];
                if (SuperSector == 0)
                    return 0;
                uint IndexSector = ReadIndexEntry(SuperSector, IdxNr);
                if (IndexSector == 0)
                    return 0;
                return ReadIndexEntry(IndexSector, IdxOff);
            }
            else
            {
                uint IdxNr = SeqNr / (uint)IndexPerBlock;
                uint IdxOff = SeqNr % (uint)IndexPerBlock;
                if (IdxNr >= IndexBlocks.Length)
                    return 0;
                uint IndexSector = IndexBlocks[IdxNr];
                if (IndexSector == 0)
                    return 0;
                return ReadIndexEntry(IndexSector, IdxOff);
            }
        }

        private bool ReadAnode(uint AnodeNumber, out Anode Result)
        {
            Result = null;
            uint SeqNr;
            uint Offset;
            if (SplitAnodes)
            {
                SeqNr = AnodeNumber >> 16;
                Offset = AnodeNumber & 0xFFFF;
            }
            else
            {
                SeqNr = AnodeNumber / (uint)AnodesPerBlock;
                Offset = AnodeNumber % (uint)AnodesPerBlock;
            }
            uint BlockSector = ResolveAnodeBlock(SeqNr);
            if (BlockSector == 0)
            {
                IsComplete = false;
                return false;
            }
            byte[] Block = ReadReservedBlock(BlockSector);
            if ((Block == null) || (Pfs3Format.ReadBe16(Block, 0) != Pfs3Format.AblkId))
            {
                IsComplete = false;
                return false;
            }
            if (Offset >= (uint)AnodesPerBlock)
            {
                IsComplete = false;
                return false;
            }
            int Off = Pfs3Format.AnodeBlockHeaderSize + (int)Offset * Pfs3Format.AnodeSize;
            if (Off + Pfs3Format.AnodeSize > Block.Length)
            {
                IsComplete = false;
                return false;
            }
            Result = new Anode
            {
                ClusterSize = Pfs3Format.ReadBe32(Block, Off),
                BlockNumber = Pfs3Format.ReadBe32(Block, Off + 4),
                Next = Pfs3Format.ReadBe32(Block, Off + 8)
            };
            return true;
        }

        private List<Anode> GetAnodeChain(uint Head)
        {
            var Result = new List<Anode>();
            var Seen = new HashSet<uint>();
            uint Current = Head;
            int Guard = 0;
            while (Current != Pfs3Format.AnodeEof)
            {
                if ((Guard++ > 1000000) || !Seen.Add(Current))
                {
                    IsComplete = false;
                    break;
                }
                if (!ReadAnode(Current, out Anode A))
                    return null;
                if ((A.ClusterSize == 0) ||
                    ((long)A.BlockNumber + A.ClusterSize > TotalBlocks))
                {
                    IsComplete = false;
                    return null;
                }
                Result.Add(A);
                Current = A.Next;
            }
            return Result;
        }

        private byte[] ReadNodeData(uint AnodeNumber, ulong Size)
        {
            if (Size > Int32.MaxValue)
            {
                IsComplete = false;
                return null;
            }
            int Length = (int)Size;
            byte[] Result = new byte[Length];
            if (Length == 0)
                return Result;
            var Chain = GetAnodeChain(AnodeNumber);
            if (Chain == null)
                return Result;
            int Written = 0;
            byte[] Sector = new byte[Pfs3Format.SectorSize];
            foreach (Anode A in Chain)
            {
                for (uint I = 0; (I < A.ClusterSize) && (Written < Length); I++)
                {
                    long Rel = ((long)A.BlockNumber + I) * Pfs3Format.SectorSize;
                    int Take = Math.Min(Pfs3Format.SectorSize, Length - Written);
                    if (ReadRaw(Rel, Sector, 0, Pfs3Format.SectorSize))
                        Buffer.BlockCopy(Sector, 0, Result, Written, Take);
                    Written += Take;
                }
                if (Written >= Length)
                    break;
            }
            return Result;
        }

        private void BuildDirectory(Node Dir, uint DirAnode, int Depth, HashSet<uint> ActiveDirs)
        {
            if (Depth > 64)
            {
                IsComplete = false;
                return;
            }
            if (!ActiveDirs.Add(DirAnode))
            {
                IsComplete = false;
                return;
            }
            try
            {
                var Chain = GetAnodeChain(DirAnode);
                if (Chain == null)
                    return;
                foreach (Anode A in Chain)
                {
                    for (uint I = 0; I < A.ClusterSize; I++)
                    {
                        uint BlockSector = A.BlockNumber + I;
                        byte[] Block = ReadReservedBlock(BlockSector);
                        if (Block == null)
                            continue;
                        if (Pfs3Format.ReadBe16(Block, 0) != Pfs3Format.DblkId)
                        {
                            IsComplete = false;
                            continue;
                        }
                        int Pos = Pfs3Format.DirBlockHeaderSize;
                        while ((Pos < ReservedBlockSize) && (Block[Pos] != 0))
                        {
                            int EntrySize = Block[Pos];
                            if ((EntrySize < Pfs3Format.DirEntryFixedSize) ||
                                (Pos + EntrySize > ReservedBlockSize))
                            {
                                IsComplete = false;
                                break;
                            }
                            ParseDirEntry(Dir, Block, Pos, EntrySize, Depth, ActiveDirs);
                            Pos += EntrySize;
                        }
                    }
                }
            }
            finally
            {
                ActiveDirs.Remove(DirAnode);
            }
        }

        private void ParseDirEntry(Node Dir, byte[] Block, int Pos, int EntrySize,
            int Depth, HashSet<uint> ActiveDirs)
        {
            sbyte Type = unchecked((sbyte)Block[Pos + 1]);
            uint AnodeNumber = Pfs3Format.ReadBe32(Block, Pos + 2);
            uint SizeLow = Pfs3Format.ReadBe32(Block, Pos + 6);
            ushort Day = Pfs3Format.ReadBe16(Block, Pos + 10);
            ushort Minute = Pfs3Format.ReadBe16(Block, Pos + 12);
            ushort Tick = Pfs3Format.ReadBe16(Block, Pos + 14);
            byte Protection = Block[Pos + 16];
            int NameLen = Block[Pos + 17];
            if ((NameLen <= 0) || (Pfs3Format.DirEntryFixedSize + NameLen + 1 > EntrySize))
            {
                IsComplete = false;
                return;
            }
            string Name = Pfs3Format.DecodeLatin1(Block, Pos + 18, NameLen);
            if ((Name == ".") || (Name == ".."))
                return;
            if (Type == Pfs3Format.StRoot)
                return;

            uint Uid = 0;
            uint Gid = 0;
            uint Prot32 = 0;
            ushort SizeHigh = 0;
            int CommentLenOff = Pos + 18 + NameLen;
            int CommentLen = (CommentLenOff < Pos + EntrySize) ? Block[CommentLenOff] : 0;
            if (DirExtension)
            {
                int Rel = 18 + NameLen + 1 + CommentLen;
                if ((Rel & 1) != 0)
                    Rel++;
                int Extra = Pos + Rel;
                if (Extra + 2 <= Pos + EntrySize)
                {
                    ushort Flags = Pfs3Format.ReadBe16(Block, Extra);
                    int FPos = Extra + 2;
                    int End = Pos + EntrySize;
                    if (((Flags & 0x0001) != 0) && (FPos + 4 <= End))
                        FPos += 4; // link anode
                    if (((Flags & 0x0002) != 0) && (FPos + 2 <= End))
                    {
                        Uid = Pfs3Format.ReadBe16(Block, FPos);
                        FPos += 2;
                    }
                    if (((Flags & 0x0004) != 0) && (FPos + 2 <= End))
                    {
                        Gid = Pfs3Format.ReadBe16(Block, FPos);
                        FPos += 2;
                    }
                    if (((Flags & 0x0008) != 0) && (FPos + 4 <= End))
                    {
                        Prot32 = Pfs3Format.ReadBe32(Block, FPos);
                        FPos += 4;
                    }
                    if (((Flags & 0x0010) != 0) && (FPos + 4 <= End))
                        FPos += 4; // virtual size
                    if (((Flags & 0x0020) != 0) && (FPos + 4 <= End))
                        FPos += 4; // rollover pointer
                    if (((Flags & 0x0040) != 0) && (FPos + 2 <= End))
                        SizeHigh = Pfs3Format.ReadBe16(Block, FPos);
                }
            }

            ulong Size = (ulong)SizeLow | ((ulong)SizeHigh << 32);
            DateTime When = Pfs3Format.AmigaDateToDateTime(Day, Minute, Tick);
            Node Child = null;
            bool IsDir = (Type == Pfs3Format.StUserDir) || (Type == Pfs3Format.StLinkDir);
            if (IsDir)
            {
                Child = new Node
                {
                    Name = Name,
                    Path = Dir.Path.Length == 0 ? Name : Dir.Path + "/" + Name,
                    Parent = Dir,
                    Kind = NodeKind.Directory,
                    AnodeNumber = AnodeNumber,
                    User = Uid,
                    Group = Gid,
                    Perm = Pfs3Format.ProtectionToPerm(Protection, true),
                    Created = When,
                    Modified = When
                };
            }
            else if (Type == Pfs3Format.StSoftLink)
            {
                byte[] Target = ReadNodeData(AnodeNumber, Size);
                if (Target == null)
                    Target = Array.Empty<byte>();
                Child = new Node
                {
                    Name = Name,
                    Path = Dir.Path.Length == 0 ? Name : Dir.Path + "/" + Name,
                    Parent = Dir,
                    Kind = NodeKind.SymLink,
                    AnodeNumber = AnodeNumber,
                    Size = (ulong)Target.Length,
                    User = Uid,
                    Group = Gid,
                    Perm = Pfs3Format.ProtectionToPerm(Protection, false),
                    Created = When,
                    Modified = When,
                    SymlinkTarget = Pfs3Format.DecodeLatin1(Target)
                };
            }
            else if ((Type == Pfs3Format.StFile) || (Type == Pfs3Format.StRolloverFile) ||
                     (Type == Pfs3Format.StLinkFile))
            {
                Child = new Node
                {
                    Name = Name,
                    Path = Dir.Path.Length == 0 ? Name : Dir.Path + "/" + Name,
                    Parent = Dir,
                    Kind = NodeKind.File,
                    AnodeNumber = AnodeNumber,
                    Size = Size,
                    User = Uid,
                    Group = Gid,
                    Perm = Pfs3Format.ProtectionToPerm(Protection, false),
                    Created = When,
                    Modified = When,
                    IsHardlink = (Type == Pfs3Format.StLinkFile)
                };
                if ((Type == Pfs3Format.StFile) || (Type == Pfs3Format.StRolloverFile))
                {
                    if (!AnodeFileSizes.ContainsKey(AnodeNumber) || (Size > AnodeFileSizes[AnodeNumber]))
                        AnodeFileSizes[AnodeNumber] = Size;
                }
            }
            else
            {
                IsComplete = false;
                return;
            }

            int Links = 0;
            AnodeLinkCounts.TryGetValue(AnodeNumber, out Links);
            AnodeLinkCounts[AnodeNumber] = Links + 1;

            Dir.Children.Add(Child);
            AllNodes.Add(Child);
            if (Nodes.ContainsKey(Child.Path))
                IsComplete = false;
            Nodes[Child.Path] = Child;

            if (IsDir)
                BuildDirectory(Child, AnodeNumber, Depth + 1, ActiveDirs);
        }

        private static string NormalizePath(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/"))
                return "";
            var Parts = new List<string>();
            foreach (string Part in Path.Split('/'))
            {
                if ((Part.Length == 0) || (Part == "."))
                    continue;
                if (Part == "..")
                    return null;
                Parts.Add(Part);
            }
            return String.Join("/", Parts);
        }

        private Node Resolve(string Path)
        {
            string Norm = NormalizePath(Path);
            if (Norm == null)
                return null;
            Nodes.TryGetValue(Norm, out Node Result);
            return Result;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || (Dir.Kind != NodeKind.Directory))
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(Dir.Children.Count);
            foreach (Node Child in Dir.Children)
            {
                FilesystemItemType Type = Child.Kind == NodeKind.Directory
                    ? FilesystemItemType.Directory
                    : Child.Kind == NodeKind.SymLink
                        ? FilesystemItemType.SymLink
                        : FilesystemItemType.File;
                uint EntrySize = Child.Kind == NodeKind.Directory ? 0u : (uint)Math.Min(Child.Size, UInt32.MaxValue);
                var Entry = new FilesystemEntry(Type, Child.Path, Child.User, Child.Group,
                    Child.Perm, EntrySize)
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    InodeId = Child.AnodeNumber,
                    LinkCount = (uint)(Child.LinkCount < 1 ? 1 : Child.LinkCount)
                };
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.File))
                return null;
            return ReadNodeData(Node.AnodeNumber, Node.Size) ?? Array.Empty<byte>();
        }

        public string ReadLink(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.SymLink))
                return null;
            return Node.SymlinkTarget;
        }

        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root.User;
            Group = Root.Group;
            Mode = Root.Perm;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.Directory))
                return null;
            return "pfs3:" + Node.AnodeNumber.ToString();
        }
    }
}
