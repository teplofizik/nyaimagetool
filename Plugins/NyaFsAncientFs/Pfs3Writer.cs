using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh Amiga PFS3/PFS2 volume: boot blocks, rootblock with
    /// reserved bitmap, rootblock extension, bitmap and anode indexes,
    /// anode blocks, directory blocks and contiguous file data blocks.
    /// Supports PFS\1, PFS\2, AFS\1, muAF/muPF disk types, 1024/2048/4096
    /// byte reserved blocks, long filenames up to 107 bytes, Amiga
    /// protection bits, UID/GID, soft links and hard links.
    /// </summary>
    public sealed class Pfs3Writer : Writer
    {
        private const int SectorSize = Pfs3Format.SectorSize;

        private enum NodeKind
        {
            File,
            Directory,
            SymLink
        }

        private sealed class AnodeRecord
        {
            public uint Number;
            public uint ClusterSize;
            public uint BlockNumber;
            public uint Next;
        }

        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes = Array.Empty<byte>();
            public NodeKind Kind;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public uint User;
            public uint Group;
            public uint Perm;
            public DateTime Time;
            public byte[] Data = Array.Empty<byte>();
            public ulong FileSize;
            public bool IsHardlink;
            public Node HardlinkTarget;
            public uint AnodeNumber;
            public int DirBlockCount;
            public readonly List<uint> DirBlockSectors = new List<uint>();
            public readonly List<uint> DirBlockAnodes = new List<uint>();
            public int DataBlockStart;
            public int DataBlockCount;
        }

        private sealed class VolumePlan
        {
            public int TotalBlocks;
            public int ReservedBlockSize;
            public int ResCluster;
            public int NumReserved;
            public int ResBitmap1K;
            public int ResBitmapResBlocks;
            public int RblkCluster;
            public uint FirstReserved;
            public uint LastReserved;
            public uint DataStart;
            public int DataBlocks;
            public int BitsPerBitmapBlock;
            public int BitmapBlocks;
            public int BitmapIndexBlocks;
            public int AnodeBlocks;
            public int AnodeIndexBlocks;
            public int AnodesPerBlock;
            public int IndexPerBlock;
        }

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private string VolumeName = "NYAPFS3";
        private uint DiskType = Pfs3Format.IdPfsDisk;
        private int ReservedBlockSizeOption = 1024;
        private int ExplicitBlocks = 0;
        private bool HasExplicitBlocks = false;

        private Node Root;
        private readonly List<Node> AllNodes = new List<Node>();
        private readonly List<Node> DirectoryNodes = new List<Node>();
        private readonly List<Node> DataNodes = new List<Node>();
        private readonly List<AnodeRecord> Anodes = new List<AnodeRecord>();
        private int TotalDataBlocks;
        private int TotalDirBlocks;
        private int UserAnodesNeeded;

        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private void Reset()
        {
            FsData = null;
            Root = null;
            AllNodes.Clear();
            DirectoryNodes.Clear();
            DataNodes.Clear();
            Anodes.Clear();
            TotalDataBlocks = 0;
            TotalDirBlocks = 0;
            UserAnodesNeeded = 0;
        }

        private static DateTime PickTime(FilesystemItem Item)
        {
            if ((Item.Modified != DateTime.MinValue) && (Item.Modified > UnixEpoch))
                return Item.Modified;
            if ((Item.Created != DateTime.MinValue) && (Item.Created > UnixEpoch))
                return Item.Created;
            return Item.Modified != DateTime.MinValue ? Item.Modified : DateTime.MinValue;
        }

        private void ParseOptions(LinuxFilesystem Fs)
        {
            string NameOpt = Fs.GetFilesystemOption("pfs3", "name", null);
            if (String.IsNullOrEmpty(NameOpt))
                NameOpt = Fs.GetFilesystemOption("pfs3", "label", "NYAPFS3");
            if (String.IsNullOrEmpty(NameOpt))
                NameOpt = "NYAPFS3";
            byte[] NameBytes = Pfs3Format.EncodeLatin1(NameOpt);
            if (NameBytes.Length > 30)
                throw new InvalidOperationException("PFS3: volume name is limited to 30 Latin-1 characters");
            VolumeName = NameOpt;

            string TypeOpt = (Fs.GetFilesystemOption("pfs3", "type", "pfs1") ?? "pfs1").Trim().ToLowerInvariant();
            switch (TypeOpt)
            {
                case "pfs1":
                case "pfs":
                case "pfs3":
                    DiskType = Pfs3Format.IdPfsDisk;
                    break;
                case "pfs2":
                    DiskType = Pfs3Format.IdPfs2Disk;
                    break;
                case "afs":
                    DiskType = Pfs3Format.IdAfsDisk;
                    break;
                case "muaf":
                    DiskType = Pfs3Format.IdMuafDisk;
                    break;
                case "mupfs":
                case "mupf":
                    DiskType = Pfs3Format.IdMupfsDisk;
                    break;
                default:
                    throw new InvalidOperationException("PFS3: invalid pfs3.type option (expected pfs1, pfs2, afs, muaf or mupfs)");
            }

            string RbsOpt = (Fs.GetFilesystemOption("pfs3", "reserved-blksize", "1024") ?? "1024").Trim();
            if (!Int32.TryParse(RbsOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out ReservedBlockSizeOption) ||
                ((ReservedBlockSizeOption != 1024) && (ReservedBlockSizeOption != 2048) &&
                 (ReservedBlockSizeOption != 4096)))
                throw new InvalidOperationException("PFS3: pfs3.reserved-blksize must be 1024, 2048 or 4096");

            string BlocksOpt = Fs.GetFilesystemOption("pfs3", "blocks", null);
            if (!String.IsNullOrEmpty(BlocksOpt))
            {
                if (!Int32.TryParse(BlocksOpt.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ExplicitBlocks) ||
                    (ExplicitBlocks < 64))
                    throw new InvalidOperationException("PFS3: invalid pfs3.blocks option");
                HasExplicitBlocks = true;
            }
        }

        private static int RoundUpEven(int Value) => (Value + 1) & ~1;

        private static int EntrySize(Node Child)
        {
            int NameLen = Child.NameBytes.Length;
            bool HasIds = (Child.User != 0) || (Child.Group != 0);
            bool HasHigh = (Child.Kind == NodeKind.File) && ((Child.FileSize >> 32) != 0);
            int Extra = 2 + (HasIds ? 4 : 0) + (HasHigh ? 2 : 0);
            return RoundUpEven(Pfs3Format.DirEntryFixedSize + NameLen + 1 + Extra);
        }

        private Node ConvertNode(FilesystemItem Item, Node Parent, int Depth,
            Dictionary<ulong, Node> Hardlinks)
        {
            if (Depth > 64)
                throw new InvalidOperationException("PFS3: directory tree is too deep");

            NodeKind Kind;
            byte[] Data = Array.Empty<byte>();
            ulong FileSizeValue = 0;
            switch (Item.ItemType)
            {
                case FilesystemItemType.Directory:
                    Kind = NodeKind.Directory;
                    break;
                case FilesystemItemType.File:
                    Kind = NodeKind.File;
                    Data = ((File)Item).Content ?? Array.Empty<byte>();
                    FileSizeValue = (ulong)Data.Length;
                    break;
                case FilesystemItemType.SymLink:
                    Kind = NodeKind.SymLink;
                    Data = Pfs3Format.EncodeLatin1(((SymLink)Item).Target ?? "", true);
                    FileSizeValue = (ulong)Data.Length;
                    break;
                default:
                    throw new InvalidOperationException("PFS3: unsupported item type " + Item.ItemType);
            }

            var Node = new Node
            {
                Parent = Parent,
                Kind = Kind,
                User = Item.User & 0xFFFF,
                Group = Item.Group & 0xFFFF,
                Perm = Item.Mode & 0xFFF,
                Time = PickTime(Item),
                Data = Data,
                FileSize = FileSizeValue
            };
            if (Parent == null)
            {
                Node.Name = "";
                Node.NameBytes = Array.Empty<byte>();
            }
            else
            {
                Node.Name = Item.ShortFilename ?? "";
                Node.NameBytes = Pfs3Format.EncodeLatin1(Node.Name);
                if (!Pfs3Format.IsValidName(Node.NameBytes, true))
                    throw new InvalidOperationException("PFS3: invalid filename '" + Node.Name + "'");
            }

            if ((Kind == NodeKind.File) && Item.HardlinkId.HasValue)
            {
                if (Hardlinks.TryGetValue(Item.HardlinkId.Value, out Node Target))
                {
                    Node.IsHardlink = true;
                    Node.HardlinkTarget = Target;
                    Node.Data = Array.Empty<byte>();
                }
                else
                    Hardlinks[Item.HardlinkId.Value] = Node;
            }

            AllNodes.Add(Node);
            if (Kind == NodeKind.Directory)
            {
                DirectoryNodes.Add(Node);
                var Dir = (Dir)Item;
                foreach (FilesystemItem ChildItem in Dir.Items)
                    Node.Children.Add(ConvertNode(ChildItem, Node, Depth + 1, Hardlinks));
                for (int I = 0; I < Node.Children.Count; I++)
                {
                    for (int J = I + 1; J < Node.Children.Count; J++)
                    {
                        if (Pfs3Format.NameEqualsCi(Node.Children[I].NameBytes, Node.Children[J].NameBytes))
                            throw new InvalidOperationException(
                                "PFS3: duplicate filename '" + Node.Children[J].Name + "'");
                    }
                }
            }
            else if (!Node.IsHardlink)
                DataNodes.Add(Node);
            return Node;
        }

        private static int CalcNumReserved(int TotalBlocks, int ReservedBlockSize)
        {
            long Taken = 32;
            long I = 2048;
            while ((I > 0) && ((I / 2) < TotalBlocks))
            {
                long M = (I >= 512L * 2048L) ? 10 : 14;
                Taken += (Taken * M) / 16;
                I <<= 1;
            }
            Taken /= (ReservedBlockSize / 1024);
            Taken = Math.Max(32, Taken - 1);
            Taken = (Taken + 31) & ~31L;
            if (Taken > 0x7FFFFFF0L)
                Taken = 0x7FFFFFF0L;
            return (int)Taken;
        }

        private static int CalcResBitmap1K(int NumReserved)
        {
            int Units = 1;
            long I = 125;
            while (I < (NumReserved / 32))
            {
                Units++;
                I += 256;
            }
            return Units;
        }

        private static bool TryComputePlan(int TotalBlocks, int ReservedBlockSize,
            int TotalDirBlocks, int TotalDataBlocks, int TotalUserAnodes,
            out VolumePlan Plan)
        {
            Plan = null;
            if ((TotalBlocks <= 0) || ((long)TotalBlocks * SectorSize > Int32.MaxValue))
                return false;
            if ((ReservedBlockSize != 1024) && (ReservedBlockSize != 2048) &&
                (ReservedBlockSize != 4096))
                return false;
            int ResCluster = ReservedBlockSize / SectorSize;
            int AnodesPerBlock = (ReservedBlockSize - Pfs3Format.AnodeBlockHeaderSize) / Pfs3Format.AnodeSize;
            int IndexPerBlock = (ReservedBlockSize / 4) - 3;
            int SlotsNeeded = 6 + TotalUserAnodes;
            int AnodeBlocks = Math.Max(1, (SlotsNeeded + AnodesPerBlock - 1) / AnodesPerBlock);
            int AnodeIndexBlocks = Math.Max(1, (AnodeBlocks + IndexPerBlock - 1) / IndexPerBlock);
            if (AnodeIndexBlocks > (Pfs3Format.MaxSmallIndexNr + 1))
                return false;

            int NumReserved = CalcNumReserved(TotalBlocks, ReservedBlockSize);
            int ResBitmap1K = 1;
            int ResBitmapResBlocks = 1;
            int RblkCluster = 1;
            int BitmapBlocks = 1;
            int BitmapIndexBlocks = 1;
            int DataStart = 0;
            int DataBlocks = 0;
            int BitsPerBmb = IndexPerBlock * 32;
            for (int Iter = 0; Iter < 64; Iter++)
            {
                ResBitmap1K = CalcResBitmap1K(NumReserved);
                ResBitmapResBlocks = (1024 * ResBitmap1K + ReservedBlockSize - 1) / ReservedBlockSize;
                RblkCluster = ResCluster * ResBitmapResBlocks;
                long EndReserved = 2L + (long)NumReserved * ResCluster - 1L;
                if (EndReserved + 1 >= TotalBlocks)
                    return false;
                DataStart = (int)(EndReserved + 1);
                DataBlocks = TotalBlocks - DataStart;
                if (DataBlocks <= 0)
                    return false;
                BitmapBlocks = Math.Max(1, (DataBlocks + BitsPerBmb - 1) / BitsPerBmb);
                BitmapIndexBlocks = Math.Max(1, (BitmapBlocks + IndexPerBlock - 1) / IndexPerBlock);
                if (BitmapIndexBlocks > (Pfs3Format.MaxSmallBitmapIndex + 1))
                    return false;
                int Required = ResBitmapResBlocks + 1 + BitmapBlocks + BitmapIndexBlocks +
                    AnodeIndexBlocks + AnodeBlocks + TotalDirBlocks;
                if ((Required <= NumReserved) && (TotalDataBlocks <= DataBlocks))
                {
                    Plan = new VolumePlan
                    {
                        TotalBlocks = TotalBlocks,
                        ReservedBlockSize = ReservedBlockSize,
                        ResCluster = ResCluster,
                        NumReserved = NumReserved,
                        ResBitmap1K = ResBitmap1K,
                        ResBitmapResBlocks = ResBitmapResBlocks,
                        RblkCluster = RblkCluster,
                        FirstReserved = 2,
                        LastReserved = (uint)(2L + (long)NumReserved * ResCluster - 1L),
                        DataStart = (uint)DataStart,
                        DataBlocks = DataBlocks,
                        BitsPerBitmapBlock = BitsPerBmb,
                        BitmapBlocks = BitmapBlocks,
                        BitmapIndexBlocks = BitmapIndexBlocks,
                        AnodeBlocks = AnodeBlocks,
                        AnodeIndexBlocks = AnodeIndexBlocks,
                        AnodesPerBlock = AnodesPerBlock,
                        IndexPerBlock = IndexPerBlock
                    };
                    return true;
                }
                int NewReserved = (Required + 31) & ~31;
                if (NewReserved <= NumReserved)
                    NewReserved = NumReserved + 32;
                if (NewReserved > 0x7FFFFFF0)
                    return false;
                NumReserved = NewReserved;
            }
            return false;
        }

        private sealed class ReservedAllocator
        {
            public readonly VolumePlan Plan;
            public readonly bool[] Used;
            public int NextIndex;
            public int UsedCount;
            public ReservedAllocator(VolumePlan Plan)
            {
                this.Plan = Plan;
                Used = new bool[Plan.NumReserved];
                for (int I = 0; I < Plan.ResBitmapResBlocks; I++)
                    Used[I] = true;
                UsedCount = Plan.ResBitmapResBlocks;
                NextIndex = Plan.ResBitmapResBlocks;
            }

            public uint Alloc()
            {
                while ((NextIndex < Used.Length) && Used[NextIndex])
                    NextIndex++;
                if (NextIndex >= Used.Length)
                    throw new InvalidOperationException("PFS3: out of reserved blocks");
                int Idx = NextIndex++;
                Used[Idx] = true;
                UsedCount++;
                return (uint)(Plan.FirstReserved + (long)Idx * Plan.ResCluster);
            }
        }

        private byte[] BuildEntryBytes(Node Dir, Node Child)
        {
            int NameLen = Child.NameBytes.Length;
            bool HasIds = (Child.User != 0) || (Child.Group != 0);
            bool HasHigh = (Child.Kind == NodeKind.File) && ((Child.FileSize >> 32) != 0);
            int CommentOff = Pfs3Format.DirEntryFixedSize + NameLen;
            int ExtraRel = CommentOff + 1;
            if ((ExtraRel & 1) != 0)
                ExtraRel++;
            int TotalSize = RoundUpEven(ExtraRel + 2 + (HasIds ? 4 : 0) + (HasHigh ? 2 : 0));
            byte[] Entry = new byte[TotalSize];
            Entry[0] = (byte)TotalSize;
            sbyte Type;
            if (Child.Kind == NodeKind.Directory)
                Type = Pfs3Format.StUserDir;
            else if (Child.Kind == NodeKind.SymLink)
                Type = Pfs3Format.StSoftLink;
            else if (Child.IsHardlink)
                Type = Pfs3Format.StLinkFile;
            else
                Type = Pfs3Format.StFile;
            Entry[1] = unchecked((byte)Type);
            Pfs3Format.WriteBe32(Entry, 2, Child.AnodeNumber);
            ulong Size = Child.Kind == NodeKind.Directory ? 0UL : Child.FileSize;
            Pfs3Format.WriteBe32(Entry, 6, (uint)(Size & 0xFFFFFFFFUL));
            Pfs3Format.DateTimeToAmigaDate(Child.Time, out ushort Day, out ushort Minute, out ushort Tick);
            Pfs3Format.WriteBe16(Entry, 10, Day);
            Pfs3Format.WriteBe16(Entry, 12, Minute);
            Pfs3Format.WriteBe16(Entry, 14, Tick);
            Entry[16] = Pfs3Format.PermToProtection(Child.Perm);
            Entry[17] = (byte)NameLen;
            Buffer.BlockCopy(Child.NameBytes, 0, Entry, Pfs3Format.DirEntryFixedSize, NameLen);
            Entry[CommentOff] = 0;
            ushort Flags = 0;
            if (HasIds)
                Flags |= 0x0002 | 0x0004;
            if (HasHigh)
                Flags |= 0x0040;
            Pfs3Format.WriteBe16(Entry, ExtraRel, Flags);
            int Pos = ExtraRel + 2;
            if (HasIds)
            {
                Pfs3Format.WriteBe16(Entry, Pos, Child.User & 0xFFFF);
                Pfs3Format.WriteBe16(Entry, Pos + 2, Child.Group & 0xFFFF);
                Pos += 4;
            }
            if (HasHigh)
                Pfs3Format.WriteBe16(Entry, Pos, (uint)((Size >> 32) & 0xFFFF));
            return Entry;
        }

        private byte[] BuildImage(LinuxFilesystem Fs)
        {
            Reset();
            if ((Fs == null) || (Fs.Fs?.Root == null))
                throw new InvalidOperationException("PFS3: empty filesystem tree");
            ParseOptions(Fs);

            Root = ConvertNode(Fs.Fs.Root, null, 0, new Dictionary<ulong, Node>());
            Root.AnodeNumber = Pfs3Format.AnodeRootDir;

            // Plan directory blocks and data blocks.
            foreach (Node Dir in DirectoryNodes)
            {
                var Entries = new List<byte[]>();
                int EntryBytes = 0;
                foreach (Node Child in Dir.Children)
                {
                    byte[] E = BuildEntryBytes(Dir, Child);
                    Entries.Add(E);
                    EntryBytes += E.Length;
                }
                int Capacity = ReservedBlockSizeOption - Pfs3Format.DirBlockHeaderSize;
                if (EntryBytes == 0)
                    Dir.DirBlockCount = 1;
                else
                {
                    int Blocks = 1;
                    int Used = 0;
                    foreach (byte[] E in Entries)
                    {
                        if ((Used > 0) && (Used + E.Length > Capacity))
                        {
                            Blocks++;
                            Used = 0;
                        }
                        Used += E.Length;
                    }
                    Dir.DirBlockCount = Blocks;
                }
                TotalDirBlocks += Dir.DirBlockCount;
            }
            foreach (Node N in DataNodes)
            {
                int Length = N.Data.Length;
                N.DataBlockCount = Math.Max(1, (Length + SectorSize - 1) / SectorSize);
                TotalDataBlocks += N.DataBlockCount;
            }
            UserAnodesNeeded = (TotalDirBlocks - 1) +
                DataNodes.Count;

            bool HasFixedSize = Fs.FsSize > 0;
            int FixedBlocks = 0;
            if (HasFixedSize)
            {
                if (Fs.FsSize > Int32.MaxValue)
                    throw new InvalidOperationException("PFS3: image is too large");
                if ((Fs.FsSize % SectorSize) != 0)
                    throw new InvalidOperationException("PFS3: FsSize must be a multiple of 512 bytes");
                FixedBlocks = checked((int)(Fs.FsSize / SectorSize));
                if ((long)FixedBlocks * SectorSize > Int32.MaxValue)
                    throw new InvalidOperationException("PFS3: image is too large");
            }
            else if (HasExplicitBlocks)
                FixedBlocks = ExplicitBlocks;

            VolumePlan Plan = null;
            if (HasFixedSize || HasExplicitBlocks)
            {
                if (!TryComputePlan(FixedBlocks, ReservedBlockSizeOption, TotalDirBlocks,
                    TotalDataBlocks, UserAnodesNeeded, out Plan))
                    throw new InvalidOperationException("PFS3: filesystem is too small for this tree");
            }
            else
            {
                int Blocks = 16384; // 8 MiB default
                while (Blocks <= 4194303)
                {
                    if (TryComputePlan(Blocks, ReservedBlockSizeOption, TotalDirBlocks,
                        TotalDataBlocks, UserAnodesNeeded, out Plan))
                        break;
                    Blocks += 4096;
                    if (Blocks > 4194303)
                        Plan = null;
                }
                if (Plan == null)
                    throw new InvalidOperationException("PFS3: filesystem is too large");
            }

            byte[] Image = new byte[checked(Plan.TotalBlocks * SectorSize)];
            var ResAlloc = new ReservedAllocator(Plan);
            var DataUsed = new bool[Plan.DataBlocks];
            int UsedDataBlocks = 0;

            // Metadata reserved blocks.
            uint ExtensionSector = ResAlloc.Alloc();
            uint[] BitmapBlockSectors = new uint[Plan.BitmapBlocks];
            for (int I = 0; I < BitmapBlockSectors.Length; I++)
                BitmapBlockSectors[I] = ResAlloc.Alloc();
            uint[] BitmapIndexSectors = new uint[Plan.BitmapIndexBlocks];
            for (int I = 0; I < BitmapIndexSectors.Length; I++)
                BitmapIndexSectors[I] = ResAlloc.Alloc();
            uint[] AnodeIndexSectors = new uint[Plan.AnodeIndexBlocks];
            for (int I = 0; I < AnodeIndexSectors.Length; I++)
                AnodeIndexSectors[I] = ResAlloc.Alloc();
            uint[] AnodeBlockSectors = new uint[Plan.AnodeBlocks];
            for (int I = 0; I < AnodeBlockSectors.Length; I++)
                AnodeBlockSectors[I] = ResAlloc.Alloc();

            int NextAnodeSlot = 6;
            uint AllocUserAnodeNumber()
            {
                int Slot = NextAnodeSlot++;
                int Seq = Slot / Plan.AnodesPerBlock;
                int Off = Slot % Plan.AnodesPerBlock;
                if (Seq >= Plan.AnodeBlocks)
                    throw new InvalidOperationException("PFS3: anode area is too small");
                return (uint)((Seq << 16) | Off);
            }

            // Reserve directory blocks and create directory anode chains.
            foreach (Node Dir in DirectoryNodes)
            {
                for (int I = 0; I < Dir.DirBlockCount; I++)
                    Dir.DirBlockSectors.Add(ResAlloc.Alloc());
                for (int I = 0; I < Dir.DirBlockCount; I++)
                {
                    uint AnodeNr;
                    if ((Dir == Root) && (I == 0))
                        AnodeNr = Pfs3Format.AnodeRootDir;
                    else
                        AnodeNr = AllocUserAnodeNumber();
                    Dir.DirBlockAnodes.Add(AnodeNr);
                    Anodes.Add(new AnodeRecord
                    {
                        Number = AnodeNr,
                        ClusterSize = 1,
                        BlockNumber = Dir.DirBlockSectors[I],
                        Next = 0
                    });
                }
                for (int I = 0; I + 1 < Dir.DirBlockCount; I++)
                {
                    AnodeRecord Rec = Anodes.Find(A => A.Number == Dir.DirBlockAnodes[I]);
                    Rec.Next = Dir.DirBlockAnodes[I + 1];
                }
                Dir.AnodeNumber = Dir.DirBlockAnodes[0];
            }

            // Allocate file/symlink data blocks and anodes.
            int NextDataBlock = (int)Plan.DataStart;
            foreach (Node Node in DataNodes)
            {
                int Blocks = Node.DataBlockCount;
                if (NextDataBlock + Blocks > Plan.TotalBlocks)
                    throw new InvalidOperationException("PFS3: data area is too small");
                Node.DataBlockStart = NextDataBlock;
                for (int I = 0; I < Blocks; I++)
                    DataUsed[NextDataBlock + I - (int)Plan.DataStart] = true;
                NextDataBlock += Blocks;
                UsedDataBlocks += Blocks;
                uint AnodeNr = AllocUserAnodeNumber();
                Node.AnodeNumber = AnodeNr;
                Anodes.Add(new AnodeRecord
                {
                    Number = AnodeNr,
                    ClusterSize = (uint)Blocks,
                    BlockNumber = (uint)Node.DataBlockStart,
                    Next = 0
                });
            }
            foreach (Node Node in AllNodes)
            {
                if (Node.IsHardlink)
                    Node.AnodeNumber = Node.HardlinkTarget.AnodeNumber;
            }

            // Write boot blocks and data blocks.
            Pfs3Format.WriteBe32(Image, 0, DiskType);
            foreach (Node Node in DataNodes)
            {
                if (Node.Data.Length > 0)
                    Buffer.BlockCopy(Node.Data, 0, Image,
                        checked(Node.DataBlockStart * SectorSize), Node.Data.Length);
            }

            // Write directory blocks.
            foreach (Node Dir in DirectoryNodes)
            {
                var Entries = new List<byte[]>();
                foreach (Node Child in Dir.Children)
                    Entries.Add(BuildEntryBytes(Dir, Child));
                int Capacity = Plan.ReservedBlockSize - Pfs3Format.DirBlockHeaderSize;
                int EntryIndex = 0;
                for (int BlockIndex = 0; BlockIndex < Dir.DirBlockCount; BlockIndex++)
                {
                    byte[] Block = new byte[Plan.ReservedBlockSize];
                    Pfs3Format.WriteBe16(Block, 0, Pfs3Format.DblkId);
                    Pfs3Format.WriteBe32(Block, 4, 1);
                    Pfs3Format.WriteBe32(Block, 0x0C, Dir.AnodeNumber);
                    Pfs3Format.WriteBe32(Block, 0x10,
                        Dir.Parent != null ? Dir.Parent.AnodeNumber : Dir.AnodeNumber);
                    int Pos = Pfs3Format.DirBlockHeaderSize;
                    while (EntryIndex < Entries.Count)
                    {
                        byte[] Entry = Entries[EntryIndex];
                        if ((Pos > Pfs3Format.DirBlockHeaderSize) && ((Pos - Pfs3Format.DirBlockHeaderSize) + Entry.Length > Capacity))
                            break;
                        Buffer.BlockCopy(Entry, 0, Block, Pos, Entry.Length);
                        Pos += Entry.Length;
                        EntryIndex++;
                    }
                    Buffer.BlockCopy(Block, 0, Image,
                        checked((int)(Dir.DirBlockSectors[BlockIndex] * SectorSize)),
                        Plan.ReservedBlockSize);
                }
            }

            // Build anode blocks.
            byte[][] AnodeBuffers = new byte[Plan.AnodeBlocks][];
            for (int I = 0; I < AnodeBuffers.Length; I++)
            {
                AnodeBuffers[I] = new byte[Plan.ReservedBlockSize];
                Pfs3Format.WriteBe16(AnodeBuffers[I], 0, Pfs3Format.AblkId);
                Pfs3Format.WriteBe32(AnodeBuffers[I], 4, 1);
                Pfs3Format.WriteBe32(AnodeBuffers[I], 8, (uint)I);
            }
            foreach (AnodeRecord Rec in Anodes)
            {
                int Seq = (int)(Rec.Number >> 16);
                int Off = (int)(Rec.Number & 0xFFFF);
                if (Seq >= AnodeBuffers.Length)
                    throw new InvalidOperationException("PFS3: anode number out of range");
                int Pos = Pfs3Format.AnodeBlockHeaderSize + Off * Pfs3Format.AnodeSize;
                Pfs3Format.WriteBe32(AnodeBuffers[Seq], Pos, Rec.ClusterSize);
                Pfs3Format.WriteBe32(AnodeBuffers[Seq], Pos + 4, Rec.BlockNumber);
                Pfs3Format.WriteBe32(AnodeBuffers[Seq], Pos + 8, Rec.Next);
            }
            for (int I = 0; I < AnodeBuffers.Length; I++)
                Buffer.BlockCopy(AnodeBuffers[I], 0, Image,
                    checked((int)(AnodeBlockSectors[I] * SectorSize)), Plan.ReservedBlockSize);

            // Build anode index blocks.
            for (int I = 0; I < Plan.AnodeIndexBlocks; I++)
            {
                byte[] Block = new byte[Plan.ReservedBlockSize];
                Pfs3Format.WriteBe16(Block, 0, Pfs3Format.IblkId);
                Pfs3Format.WriteBe32(Block, 4, 1);
                Pfs3Format.WriteBe32(Block, 8, (uint)I);
                for (int J = 0; J < Plan.IndexPerBlock; J++)
                {
                    int Seq = I * Plan.IndexPerBlock + J;
                    if (Seq < AnodeBlockSectors.Length)
                        Pfs3Format.WriteBe32(Block, 12 + J * 4, AnodeBlockSectors[Seq]);
                }
                Buffer.BlockCopy(Block, 0, Image,
                    checked((int)(AnodeIndexSectors[I] * SectorSize)), Plan.ReservedBlockSize);
            }

            // Build bitmap index blocks.
            for (int I = 0; I < Plan.BitmapIndexBlocks; I++)
            {
                byte[] Block = new byte[Plan.ReservedBlockSize];
                Pfs3Format.WriteBe16(Block, 0, Pfs3Format.BmibId);
                Pfs3Format.WriteBe32(Block, 4, 1);
                Pfs3Format.WriteBe32(Block, 8, (uint)I);
                for (int J = 0; J < Plan.IndexPerBlock; J++)
                {
                    int Idx = I * Plan.IndexPerBlock + J;
                    if (Idx < BitmapBlockSectors.Length)
                        Pfs3Format.WriteBe32(Block, 12 + J * 4, BitmapBlockSectors[Idx]);
                }
                Buffer.BlockCopy(Block, 0, Image,
                    checked((int)(BitmapIndexSectors[I] * SectorSize)), Plan.ReservedBlockSize);
            }

            // Build data bitmaps (MSB-first bits, 0 = used, 1 = free).
            for (int I = 0; I < Plan.BitmapBlocks; I++)
            {
                byte[] Block = new byte[Plan.ReservedBlockSize];
                Pfs3Format.WriteBe16(Block, 0, Pfs3Format.BmblkId);
                Pfs3Format.WriteBe32(Block, 4, 1);
                Pfs3Format.WriteBe32(Block, 8, (uint)I);
                for (int J = 0; J < Plan.IndexPerBlock * 32; J++)
                {
                    int BlockIndex = I * Plan.BitsPerBitmapBlock + J;
                    if ((BlockIndex < Plan.DataBlocks) && !DataUsed[BlockIndex])
                    {
                        int Word = J >> 5;
                        uint Bit = 0x80000000u >> (J & 31);
                        int Off = 12 + Word * 4;
                        uint Current = Pfs3Format.ReadBe32(Block, Off);
                        Pfs3Format.WriteBe32(Block, Off, Current | Bit);
                    }
                }
                Buffer.BlockCopy(Block, 0, Image,
                    checked((int)(BitmapBlockSectors[I] * SectorSize)), Plan.ReservedBlockSize);
            }

            // Rootblock extension.
            Pfs3Format.DateTimeToAmigaDate(Root.Time, out ushort RDay, out ushort RMinute, out ushort RTick);
            byte[] Ext = new byte[Plan.ReservedBlockSize];
            Pfs3Format.WriteBe16(Ext, 0, Pfs3Format.ExtensionId);
            Pfs3Format.WriteBe32(Ext, 8, 1);
            Pfs3Format.WriteBe32(Ext, 0x0C, 0x00130002);
            Pfs3Format.WriteBe16(Ext, 0x10, RDay);
            Pfs3Format.WriteBe16(Ext, 0x12, RMinute);
            Pfs3Format.WriteBe16(Ext, 0x14, RTick);
            Pfs3Format.WriteBe16(Ext, 0x16, RDay);
            Pfs3Format.WriteBe16(Ext, 0x18, RMinute);
            Pfs3Format.WriteBe16(Ext, 0x1A, RTick);
            Pfs3Format.WriteBe16(Ext, 0x38, 32);
            Buffer.BlockCopy(Ext, 0, Image,
                checked((int)(ExtensionSector * SectorSize)), Plan.ReservedBlockSize);

            // Rootblock cluster (rootblock header + reserved bitmap).
            byte[] RootCluster = new byte[Plan.RblkCluster * SectorSize];
            Pfs3Format.WriteBe32(RootCluster, 0, DiskType);
            uint WriterOptions = Pfs3Format.ModeHarddisk | Pfs3Format.ModeSplittedAnodes |
                Pfs3Format.ModeDirExtension | Pfs3Format.ModeSizefield |
                Pfs3Format.ModeDatestamp | Pfs3Format.ModeExtension |
                Pfs3Format.ModeExtroving | Pfs3Format.ModeLongfn;
            Pfs3Format.WriteBe32(RootCluster, 4, WriterOptions);
            Pfs3Format.WriteBe32(RootCluster, 8, 1);
            Pfs3Format.WriteBe16(RootCluster, 0x0C, RDay);
            Pfs3Format.WriteBe16(RootCluster, 0x0E, RMinute);
            Pfs3Format.WriteBe16(RootCluster, 0x10, RTick);
            Pfs3Format.WriteBe16(RootCluster, 0x12, Pfs3Format.PermToProtection(Root.Perm));
            byte[] VolNameBytes = Pfs3Format.EncodeLatin1(VolumeName);
            int VolNameLen = Math.Min(30, VolNameBytes.Length);
            RootCluster[0x14] = (byte)VolNameLen;
            if (VolNameLen > 0)
                Buffer.BlockCopy(VolNameBytes, 0, RootCluster, 0x15, VolNameLen);
            Pfs3Format.WriteBe32(RootCluster, 0x34, Plan.LastReserved);
            Pfs3Format.WriteBe32(RootCluster, 0x38, Plan.FirstReserved);
            Pfs3Format.WriteBe32(RootCluster, 0x3C, (uint)(Plan.NumReserved - ResAlloc.UsedCount));
            Pfs3Format.WriteBe16(RootCluster, 0x40, (uint)Plan.ReservedBlockSize);
            Pfs3Format.WriteBe16(RootCluster, 0x42, (uint)Plan.RblkCluster);
            Pfs3Format.WriteBe32(RootCluster, 0x44, (uint)(Plan.DataBlocks - UsedDataBlocks));
            Pfs3Format.WriteBe32(RootCluster, 0x48, (uint)(Plan.DataBlocks / 20));
            Pfs3Format.WriteBe32(RootCluster, 0x4C, 0);
            Pfs3Format.WriteBe32(RootCluster, 0x50, 0);
            Pfs3Format.WriteBe32(RootCluster, 0x54, (uint)Plan.TotalBlocks);
            Pfs3Format.WriteBe32(RootCluster, 0x58, ExtensionSector);
            Pfs3Format.WriteBe32(RootCluster, 0x5C, 0);
            for (int I = 0; I < BitmapIndexSectors.Length && I <= Pfs3Format.MaxSmallBitmapIndex; I++)
                Pfs3Format.WriteBe32(RootCluster, 0x60 + I * 4, BitmapIndexSectors[I]);
            for (int I = 0; I < AnodeIndexSectors.Length && I <= Pfs3Format.MaxSmallIndexNr; I++)
                Pfs3Format.WriteBe32(RootCluster, 0x74 + I * 4, AnodeIndexSectors[I]);

            Pfs3Format.WriteBe16(RootCluster, 512, Pfs3Format.BmblkId);
            Pfs3Format.WriteBe32(RootCluster, 520, 0);
            int BitmapOffset = 512 + 12;
            int BitmapBytes = ((Plan.NumReserved + 31) / 32) * 4;
            if (BitmapOffset + BitmapBytes > RootCluster.Length)
                throw new InvalidOperationException("PFS3: reserved bitmap does not fit in rootblock cluster");
            for (int I = 0; I < Plan.NumReserved; I++)
            {
                if (!ResAlloc.Used[I])
                {
                    int Word = I >> 5;
                    uint Bit = 0x80000000u >> (I & 31);
                    int Off = BitmapOffset + Word * 4;
                    uint Current = Pfs3Format.ReadBe32(RootCluster, Off);
                    Pfs3Format.WriteBe32(RootCluster, Off, Current | Bit);
                }
            }
            Buffer.BlockCopy(RootCluster, 0, Image,
                checked((int)(Plan.FirstReserved * SectorSize)), RootCluster.Length);
            return Image;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            try
            {
                new Pfs3Writer().BuildImage(Fs);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            try
            {
                FsData = BuildImage(Fs);
            }
            catch (Exception E)
            {
                throw new InvalidOperationException(
                    "PFS3 writer cannot build the filesystem (check names, types, size or free space): " +
                    E.Message, E);
            }
        }
    }
}
