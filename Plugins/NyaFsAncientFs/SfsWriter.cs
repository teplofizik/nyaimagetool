using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh Amiga Smart File System volume. Supports both classic
    /// SFS\0 (structure version 3, 32-bit file sizes) and AmigaOS 4 / MorphOS
    /// SFS\2 (version 4, 48-bit sizes and wider extent leaves), block sizes
    /// 512..32768, multi-block directories with hash tables, multi-level
    /// object node and extent B-trees, soft links, Latin-1 names, SFS
    /// comments, UID/GID and protection bits.
    /// </summary>
    public sealed class SfsWriter : Writer
    {
        private const uint ReservedStart = 2;
        private const uint ReservedEnd = 1;

        private enum WKind
        {
            File,
            Directory,
            SymLink
        }

        private sealed class WNode
        {
            public bool IsRoot;
            public bool IsRecycled;
            public string Name = "";
            public byte[] NameBytes = Array.Empty<byte>();
            public byte[] CommentBytes = Array.Empty<byte>();
            public WKind Kind;
            public WNode Parent;
            public readonly List<WNode> Children = new List<WNode>();
            public byte[] Data = Array.Empty<byte>();
            public byte[] TargetBytes = Array.Empty<byte>();
            public ulong Size;
            public uint Uid;
            public uint Gid;
            public uint Perm;
            public DateTime Time;
            public uint StoredProtection;
            public byte Bits;
            public uint NodeId;
            public uint ContainerBlock;
            public uint FirstDirBlock;
            public uint Hashtable;
            public uint SymlinkBlock;
            public uint FirstExtentBlock;
            public uint DataBlockStart;
            public int DataBlocks;
            public ushort Hash16;
            public uint HashNext;
            public readonly List<ContainerPlan> ContainerPlans = new List<ContainerPlan>();
        }

        private sealed class ContainerPlan
        {
            public uint Block;
            public readonly List<WNode> Records = new List<WNode>();
            public int Used;
        }

        private sealed class ExtentEntry
        {
            public uint Key;
            public uint Next;
            public uint Previous;
            public uint Blocks;
        }

        private sealed class ExtentNodePlan
        {
            public uint Block;
            public bool Leaf;
            public ushort NodeSize;
            public readonly List<ExtentEntry> Extents = new List<ExtentEntry>();
            public readonly List<ExtentEntry> Children = new List<ExtentEntry>();
        }

        private sealed class NodeTreeEntry
        {
            public uint Data;
            public uint Next;
            public ushort Hash;
        }

        private sealed class AdminAllocator
        {
            public int Areas;
            public int NextSlot;
            public readonly List<uint> Slots = new List<uint>();
            public readonly HashSet<uint> MetadataBlocks = new HashSet<uint>();

            public AdminAllocator(int Areas)
            {
                this.Areas = Areas;
                for (int A = 0; A < Areas; A++)
                {
                    uint Base = ReservedStart + (uint)(A * SfsFormat.AdminArea);
                    MetadataBlocks.Add(Base);
                    for (uint K = 1; K < SfsFormat.AdminArea; K++)
                        Slots.Add(Base + K);
                }
            }

            public void MarkFixed(uint Block)
            {
                MetadataBlocks.Add(Block);
            }

            public uint Alloc()
            {
                if (NextSlot >= Slots.Count)
                    throw new InvalidOperationException("SFS: internal metadata allocation exceeded admin area");
                uint Block = Slots[NextSlot++];
                MetadataBlocks.Add(Block);
                return Block;
            }
        }

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private readonly bool Sfs2;
        private readonly SfsFormat.Variant V;
        private string Prefix => Sfs2 ? "sfs2" : "amiga-sfs";

        private string VolumeName = "NYASFS0";
        private int BlockSize = 512;
        private int ExplicitBlocks = 0;
        private bool HasExplicitBlocks = false;
        private bool Recycled = true;
        private bool CaseSensitive = false;

        private WNode Root;
        private WNode RecycledNode;
        private readonly List<WNode> Nodes = new List<WNode>();
        private readonly List<WNode> Directories = new List<WNode>();
        private readonly List<WNode> Files = new List<WNode>();
        private readonly List<WNode> SymLinks = new List<WNode>();
        private int TotalDataBlocks;
        private int MaxNodeId;
        private int ExtentEntryCount;
        private int ExtraContainers;
        private int ExtraHtabs;
        private int ExtentExtraBlocks;
        private int NodeTreeExtraBlocks;
        private int AdminAreas;
        private int BitmapBlocks;
        private int DataStart;
        private int TotalBlocks;
        private uint RootContainerBlock;
        private uint RootHtabBlock;
        private uint TrokBlock;
        private uint ExtentRootBlock;
        private uint NodeRootBlock;
        private AdminAllocator Allocator;
        private readonly List<ExtentNodePlan> ExtentPlans = new List<ExtentNodePlan>();

        public SfsWriter(bool Sfs2)
        {
            this.Sfs2 = Sfs2;
            V = SfsFormat.GetVariant(Sfs2);
            VolumeName = Sfs2 ? "NYASFS2" : "NYASFS0";
        }

        // ---------------------------------------------------------------- options
        private static bool TryParseBool(string Text, out bool Value)
        {
            Value = false;
            if (String.IsNullOrWhiteSpace(Text))
                return false;
            switch (Text.Trim().ToLowerInvariant())
            {
                case "1": case "true": case "yes": case "on":
                    Value = true;
                    return true;
                case "0": case "false": case "no": case "off":
                    Value = false;
                    return true;
                default:
                    return false;
            }
        }

        private void ParseOptions(LinuxFilesystem Fs)
        {
            string NameOpt = Fs.GetFilesystemOption(Prefix, "name", null);
            if (String.IsNullOrEmpty(NameOpt))
                NameOpt = Fs.GetFilesystemOption(Prefix, "label", null);
            if (String.IsNullOrEmpty(NameOpt))
                NameOpt = Sfs2 ? "NYASFS2" : "NYASFS0";
            VolumeName = NameOpt;

            string BsOpt = (Fs.GetFilesystemOption(Prefix, "blocksize", "512") ?? "512").Trim();
            if (!Int32.TryParse(BsOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out BlockSize) ||
                (BlockSize < 512) || (BlockSize > 32768) || !SfsFormat.IsPowerOfTwo((uint)BlockSize))
                throw new InvalidOperationException("SFS: blocksize must be a power of two between 512 and 32768");

            HasExplicitBlocks = false;
            ExplicitBlocks = 0;
            string BlocksOpt = Fs.GetFilesystemOption(Prefix, "blocks", "0");
            if (!String.IsNullOrWhiteSpace(BlocksOpt))
            {
                if (!Int32.TryParse(BlocksOpt.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out ExplicitBlocks) || (ExplicitBlocks < 0))
                    throw new InvalidOperationException("SFS: invalid blocks option");
                HasExplicitBlocks = ExplicitBlocks > 0;
            }

            Recycled = true;
            string RecOpt = Fs.GetFilesystemOption(Prefix, "recycled", "true");
            if (!TryParseBool(RecOpt, out Recycled))
                throw new InvalidOperationException("SFS: invalid recycled option");

            CaseSensitive = false;
            string CsOpt = Fs.GetFilesystemOption(Prefix, "case-sensitive", "false");
            if (!TryParseBool(CsOpt, out CaseSensitive))
                throw new InvalidOperationException("SFS: invalid case-sensitive option");

            byte[] LabelBytes = SfsFormat.EncodeLatin1(VolumeName);
            if (!SfsFormat.IsValidName(LabelBytes) || (LabelBytes.Length > SfsFormat.MaxNameLength))
                throw new InvalidOperationException("SFS: invalid volume label");
            foreach (byte B in LabelBytes)
            {
                if ((B < 0x20) || ((B >= 0x7F) && (B <= 0x9F)))
                    throw new InvalidOperationException("SFS: invalid character in volume label");
            }
        }

        private static DateTime PickTime(FilesystemItem Item)
        {
            DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            if ((Item.Modified != DateTime.MinValue) && (Item.Modified > Epoch))
                return Item.Modified;
            if ((Item.Created != DateTime.MinValue) && (Item.Created > Epoch))
                return Item.Created;
            return Item.Modified != DateTime.MinValue ? Item.Modified : DateTime.MinValue;
        }

        private string NameKey(byte[] Bytes)
        {
            char[] Chars = new char[Bytes.Length];
            for (int I = 0; I < Bytes.Length; I++)
                Chars[I] = (char)SfsFormat.UpperByte(Bytes[I], CaseSensitive);
            return new string(Chars);
        }

        private WNode ConvertNode(FilesystemItem Item, WNode Parent, int Depth, HashSet<string> SiblingNames)
        {
            if (Depth > 64)
                throw new InvalidOperationException("SFS: directory tree is too deep");

            WKind Kind;
            byte[] Data = Array.Empty<byte>();
            ulong Size = 0;
            string LinkTarget = null;
            switch (Item.ItemType)
            {
                case FilesystemItemType.Directory:
                    Kind = WKind.Directory;
                    break;
                case FilesystemItemType.File:
                    Kind = WKind.File;
                    Data = ((NyaFs.Filesystem.Universal.Items.File)Item).Content ?? Array.Empty<byte>();
                    Size = (ulong)Data.Length;
                    break;
                case FilesystemItemType.SymLink:
                    Kind = WKind.SymLink;
                    LinkTarget = ((NyaFs.Filesystem.Universal.Items.SymLink)Item).Target ?? "";
                    Data = SfsFormat.EncodeLatin1(LinkTarget, true);
                    if ((Data.Length == 0) || (Array.IndexOf(Data, (byte)0) >= 0) ||
                        (Data.Length > BlockSize - 25))
                        throw new InvalidOperationException("SFS: invalid or too long soft link target");
                    break;
                default:
                    throw new InvalidOperationException("SFS: unsupported item type " + Item.ItemType);
            }

            if (Size > V.MaxFileSize)
                throw new InvalidOperationException("SFS: file is too large for this SFS variant");

            string ShortName = Item.ShortFilename ?? "";
            byte[] NameBytes = SfsFormat.EncodeLatin1(ShortName);
            if (!SfsFormat.IsValidName(NameBytes))
                throw new InvalidOperationException("SFS: invalid filename '" + ShortName + "'");

            string Key = NameKey(NameBytes);
            if (!SiblingNames.Add(Key))
                throw new InvalidOperationException("SFS: duplicate filename '" + ShortName + "'");

            var Node = new WNode
            {
                Name = ShortName,
                NameBytes = NameBytes,
                Kind = Kind,
                Parent = Parent,
                Data = Data,
                TargetBytes = Kind == WKind.SymLink ? Data : Array.Empty<byte>(),
                Size = Size,
                Uid = Item.User & 0xFFFF,
                Gid = Item.Group & 0xFFFF,
                Perm = Item.Mode & 0xFFF,
                Time = PickTime(Item),
                StoredProtection = SfsFormat.StoredProtectionFromPerm(Item.Mode & 0xFFF),
                Bits = Kind == WKind.Directory ? SfsFormat.OtypeDir :
                    Kind == WKind.SymLink ? SfsFormat.OtypeLink : (byte)0
            };
            if (Item.Xattrs != null && Item.Xattrs.TryGetValue("user.sfs.comment", out byte[] Comment))
            {
                if (Comment.Length > SfsFormat.MaxCommentLength)
                    throw new InvalidOperationException("SFS: comment is limited to 79 bytes");
                Node.CommentBytes = Comment;
            }

            if (Kind == WKind.Directory)
            {
                Directories.Add(Node);
                var ChildNames = new HashSet<string>(StringComparer.Ordinal);
                var Dir = (NyaFs.Filesystem.Universal.Items.Dir)Item;
                foreach (FilesystemItem ChildItem in Dir.Items)
                {
                    WNode Child = ConvertNode(ChildItem, Node, Depth + 1, ChildNames);
                    Node.Children.Add(Child);
                }
            }
            else if (Kind == WKind.File)
                Files.Add(Node);
            else
                SymLinks.Add(Node);
            return Node;
        }

        private void BuildTree(LinuxFilesystem Fs)
        {
            Root = new WNode
            {
                IsRoot = true,
                Name = VolumeName,
                NameBytes = SfsFormat.EncodeLatin1(VolumeName),
                Kind = WKind.Directory,
                NodeId = SfsFormat.RootNode,
                Bits = SfsFormat.OtypeDir,
                Time = PickTime(Fs.Fs.Root)
            };
            Root.Uid = Fs.Fs.Root.User & 0xFFFF;
            Root.Gid = Fs.Fs.Root.Group & 0xFFFF;
            Root.Perm = Fs.Fs.Root.Mode & 0xFFF;
            Root.StoredProtection = SfsFormat.StoredProtectionFromPerm(Root.Perm);
            Directories.Add(Root);

            var RootNames = new HashSet<string>(StringComparer.Ordinal);
            if (Recycled)
            {
                RecycledNode = new WNode
                {
                    IsRecycled = true,
                    Name = ".recycled",
                    NameBytes = Encoding.ASCII.GetBytes(".recycled"),
                    Kind = WKind.Directory,
                    Parent = Root,
                    NodeId = SfsFormat.RecycledNode,
                    Bits = SfsFormat.OtypeDir | SfsFormat.OtypeQuickDir |
                        SfsFormat.OtypeUndeletable | SfsFormat.OtypeHidden,
                    StoredProtection = 0x0C,
                    Time = Root.Time,
                    Perm = SfsFormat.ProtectionToPerm(0x0C, true)
                };
                RootNames.Add(NameKey(RecycledNode.NameBytes));
                Root.Children.Add(RecycledNode);
            }

            foreach (FilesystemItem Item in Fs.Fs.Root.Items)
            {
                WNode Child = ConvertNode(Item, Root, 0, RootNames);
                Root.Children.Add(Child);
            }

            // User nodes start after the root, .recycled and reserved slots 3..6.
            int NextNode = (int)SfsFormat.FirstUserNode;
            AssignNodeIds(Root, ref NextNode);
            MaxNodeId = Math.Max(6, NextNode - 1);
        }

        private void AssignNodeIds(WNode Parent, ref int NextNode)
        {
            foreach (WNode Child in Parent.Children)
            {
                if (Child.IsRecycled)
                    continue;
                Child.NodeId = (uint)NextNode++;
                Nodes.Add(Child);
                if (Child.Kind == WKind.Directory)
                    AssignNodeIds(Child, ref NextNode);
            }
        }

        private int RecordLength(int NameLen, int CommentLen)
        {
            int Len = V.RecordHeaderSize + NameLen + 1 + CommentLen + 1;
            if ((Len & 1) != 0)
                Len++;
            return Len;
        }

        // ----------------------------------------------------------- planning
        private void PlanContainers()
        {
            ExtraContainers = 0;
            int Capacity = BlockSize - SfsFormat.ObjcFirst;
            if (RecordLength(Root.NameBytes.Length, 0) > BlockSize - SfsFormat.RootInfoSize - SfsFormat.ObjcFirst)
                throw new InvalidOperationException("SFS: volume label does not fit the root container");

            foreach (WNode Dir in Directories)
            {
                Dir.ContainerPlans.Clear();
                ContainerPlan Current = null;
                foreach (WNode Child in Dir.Children)
                {
                    int Len = RecordLength(Child.NameBytes.Length, Child.CommentBytes.Length);
                    if (Len > Capacity)
                        throw new InvalidOperationException("SFS: object record does not fit a block");
                    if ((Current == null) || ((Current.Used > 0) && (Current.Used + Len > Capacity)))
                    {
                        Current = new ContainerPlan();
                        Dir.ContainerPlans.Add(Current);
                        ExtraContainers++;
                    }
                    Current.Records.Add(Child);
                    Current.Used += Len;
                }
            }
        }

        private static int ExtentLeafCapacity(int BlockSize, int LeafSize) => (BlockSize - 16) / LeafSize;
        private static int ExtentIndexCapacity(int BlockSize) => (BlockSize - 16) / 8;

        private void PlanCounts()
        {
            ExtraHtabs = 0;
            foreach (WNode Dir in Directories)
            {
                if (!Dir.IsRoot && !Dir.IsRecycled)
                    ExtraHtabs++;
            }

            TotalDataBlocks = 0;
            ExtentEntryCount = 0;
            foreach (WNode File in Files)
            {
                File.DataBlocks = (File.Data.Length + BlockSize - 1) / BlockSize;
                TotalDataBlocks += File.DataBlocks;
                if (File.DataBlocks > 0)
                {
                    ulong Count = (ulong)File.DataBlocks;
                    ulong MaxExtent = V.MaxExtentBlocks;
                    ExtentEntryCount += (int)((Count + MaxExtent - 1) / MaxExtent);
                }
            }

            // Extent B-tree extra metadata blocks.
            ExtentExtraBlocks = 0;
            if (ExtentEntryCount > 0)
            {
                int LeafCap = ExtentLeafCapacity(BlockSize, V.ExtentLeafSize);
                int IdxCap = ExtentIndexCapacity(BlockSize);
                if (ExtentEntryCount > LeafCap)
                {
                    int Leaves = (ExtentEntryCount + LeafCap - 1) / LeafCap;
                    ExtentExtraBlocks += Leaves;
                    int Level = Leaves;
                    while (Level > IdxCap)
                    {
                        Level = (Level + IdxCap - 1) / IdxCap;
                        ExtentExtraBlocks += Level;
                    }
                }
            }

            // Object node tree height and extra metadata blocks.
            int LeafCapN = (BlockSize - 20) / 10;
            int IdxCapN = (BlockSize - 20) / 4;
            int Height = 1;
            long Capacity = LeafCapN;
            while (Capacity < MaxNodeId)
            {
                Height++;
                Capacity = checked(Capacity * IdxCapN);
            }
            NodeTreeExtraBlocks = 0;
            if (Height > 1)
            {
                int Level = (MaxNodeId + LeafCapN - 1) / LeafCapN;
                NodeTreeExtraBlocks += Level;
                for (int Depth = Height - 2; Depth >= 1; Depth--)
                {
                    Level = (Level + IdxCapN - 1) / IdxCapN;
                    NodeTreeExtraBlocks += Level;
                }
            }

            int FixedNonAdmc = 5 + (Recycled ? 1 : 0);
            // When recycled is enabled the first container of the root directory is
            // the fixed R+6 container that holds the .recycled record.
            int FixedRootContainer = (Recycled && (Root.ContainerPlans.Count > 0)) ? 1 : 0;
            int DynamicContainers = ExtraContainers - FixedRootContainer;
            int MetadataCount = FixedNonAdmc + DynamicContainers + ExtraHtabs + SymLinks.Count +
                ExtentExtraBlocks + NodeTreeExtraBlocks;
            int SlotsPerArea = SfsFormat.AdminArea - 1;
            AdminAreas = Math.Max(1, (MetadataCount + SlotsPerArea - 1) / SlotsPerArea);
            if (MetadataCount > AdminAreas * SlotsPerArea)
                throw new InvalidOperationException("SFS: internal metadata area calculation failed");
        }

        private static int BitmapCount(int TotalBlocks, int BlockSize)
        {
            long BitsPerBlock = (long)(BlockSize - 12) * 8;
            return (int)((TotalBlocks + BitsPerBlock - 1) / BitsPerBlock);
        }

        private void ChooseTotalBlocks(LinuxFilesystem Fs)
        {
            long RequiredAfterData = ReservedStart + (long)AdminAreas * SfsFormat.AdminArea +
                1 + TotalDataBlocks + ReservedEnd;
            long MinTotal;
            if (Fs.FsSize > 0)
            {
                if ((Fs.FsSize % BlockSize) != 0)
                    throw new InvalidOperationException("SFS: FsSize must be a multiple of the block size");
                MinTotal = Fs.FsSize / BlockSize;
                if (MinTotal < 4)
                    throw new InvalidOperationException("SFS: filesystem is too small");
            }
            else if (HasExplicitBlocks)
            {
                MinTotal = ExplicitBlocks;
            }
            else
            {
                // Auto size: at least 4 MiB, otherwise the next 4 MiB multiple that fits.
                int Step = Math.Max(1, (4 * 1024 * 1024) / BlockSize);
                long Need = Math.Max(RequiredAfterData, Step);
                MinTotal = ((Need + Step - 1) / Step) * Step;
            }
            if (MinTotal > Int32.MaxValue)
                throw new InvalidOperationException("SFS: volume is too large for an in-memory image");

            long Total = MinTotal;
            if ((Fs.FsSize <= 0) && !HasExplicitBlocks)
            {
                int Step = Math.Max(1, (4 * 1024 * 1024) / BlockSize);
                while (true)
                {
                    int Nb = BitmapCount((int)Total, BlockSize);
                    long DataStartL = ReservedStart + (long)AdminAreas * SfsFormat.AdminArea + Nb;
                    if (Total >= DataStartL + TotalDataBlocks + ReservedEnd)
                        break;
                    Total += Step;
                    if (Total > Int32.MaxValue)
                        throw new InvalidOperationException("SFS: filesystem is too large");
                }
            }
            else
            {
                int Nb = BitmapCount((int)Total, BlockSize);
                long DataStartL = ReservedStart + (long)AdminAreas * SfsFormat.AdminArea + Nb;
                if (Total < DataStartL + TotalDataBlocks + ReservedEnd)
                    throw new InvalidOperationException("SFS: filesystem is too small for the tree");
            }

            if ((Total * BlockSize) > Int32.MaxValue)
                throw new InvalidOperationException("SFS: image exceeds 2 GiB in-memory limit");
            TotalBlocks = (int)Total;
            BitmapBlocks = BitmapCount(TotalBlocks, BlockSize);
            DataStart = checked((int)(ReservedStart + AdminAreas * SfsFormat.AdminArea + BitmapBlocks));
            if (DataStart + TotalDataBlocks + ReservedEnd > TotalBlocks)
                throw new InvalidOperationException("SFS: filesystem does not have enough data blocks");
        }

        private void AllocateMetadataAndData(byte[] Image)
        {
            Allocator = new AdminAllocator(AdminAreas);
            RootContainerBlock = ReservedStart + 1;
            RootHtabBlock = ReservedStart + 2;
            TrokBlock = ReservedStart + 3;
            ExtentRootBlock = ReservedStart + 4;
            NodeRootBlock = ReservedStart + 5;
            Allocator.NextSlot = 5;
            Allocator.MarkFixed(RootContainerBlock);
            Allocator.MarkFixed(RootHtabBlock);
            Allocator.MarkFixed(TrokBlock);
            Allocator.MarkFixed(ExtentRootBlock);
            Allocator.MarkFixed(NodeRootBlock);
            uint RecycledContainerBlock = 0;
            if (Recycled)
            {
                RecycledContainerBlock = ReservedStart + 6;
                Allocator.MarkFixed(RecycledContainerBlock);
                Allocator.NextSlot = 6;
            }

            // Assign container blocks: root's first child container is fixed for .recycled.
            foreach (WNode Dir in Directories)
            {
                for (int I = 0; I < Dir.ContainerPlans.Count; I++)
                {
                    ContainerPlan Plan = Dir.ContainerPlans[I];
                    if (Dir.IsRoot && (I == 0) && Recycled)
                        Plan.Block = RecycledContainerBlock;
                    else
                        Plan.Block = Allocator.Alloc();
                    foreach (WNode Child in Plan.Records)
                        Child.ContainerBlock = Plan.Block;
                }
                Dir.FirstDirBlock = Dir.ContainerPlans.Count > 0 ? Dir.ContainerPlans[0].Block : 0;
            }
            if (RecycledNode != null)
            {
                RecycledNode.ContainerBlock = RecycledContainerBlock;
                RecycledNode.FirstDirBlock = 0;
                RecycledNode.Hashtable = 0;
            }
            Root.ContainerBlock = RootContainerBlock;
            Root.Hashtable = RootHtabBlock;

            // Hash tables for every user directory.
            foreach (WNode Dir in Directories)
            {
                if (Dir.IsRoot || Dir.IsRecycled)
                    continue;
                Dir.Hashtable = Allocator.Alloc();
            }

            // Soft link target blocks.
            foreach (WNode Link in SymLinks)
                Link.SymlinkBlock = Allocator.Alloc();

            // Allocate data blocks sequentially.
            int NextData = DataStart;
            foreach (WNode File in Files)
            {
                if (File.DataBlocks == 0)
                {
                    File.DataBlockStart = 0;
                    File.FirstExtentBlock = 0;
                    continue;
                }
                File.DataBlockStart = (uint)NextData;
                File.FirstExtentBlock = File.DataBlockStart;
                NextData += File.DataBlocks;
                if (NextData > TotalBlocks - ReservedEnd)
                    throw new InvalidOperationException("SFS: data does not fit");
                if (File.Data.Length > 0)
                    Buffer.BlockCopy(File.Data, 0, Image, checked((int)File.DataBlockStart * BlockSize), File.Data.Length);
            }
            if (NextData != DataStart + TotalDataBlocks)
                throw new InvalidOperationException("SFS: internal data allocation mismatch");

            PrepareHashes();
            BuildExtentTree();
            BuildNodeTree();
        }

        private void PrepareHashes()
        {
            int Slots = (BlockSize - 16) / 4;
            foreach (WNode Dir in Directories)
            {
                if (Dir.IsRecycled)
                    continue;
                uint[] Heads = new uint[Slots];
                foreach (WNode Child in Dir.Children)
                {
                    ushort Hash = SfsFormat.HashName(Child.NameBytes, CaseSensitive);
                    int Slot = Hash % Slots;
                    Child.Hash16 = Hash;
                    Child.HashNext = Heads[Slot];
                    Heads[Slot] = Child.NodeId;
                }
                byte[] Raw = new byte[BlockSize];
                SfsFormat.WriteBe32(Raw, 0, SfsFormat.HtabId);
                SfsFormat.WriteBe32(Raw, 8, Dir.Hashtable);
                SfsFormat.WriteBe32(Raw, 12, Dir.NodeId);
                for (int I = 0; I < Slots; I++)
                    SfsFormat.WriteBe32(Raw, 16 + I * 4, Heads[I]);
                SfsFormat.SealBlock(Raw, Sfs2);
                StoreMetadataBlock(Dir.Hashtable, Raw);
            }
        }

        private void BuildExtentTree()
        {
            var AllExtents = new List<ExtentEntry>();
            foreach (WNode File in Files)
            {
                if (File.DataBlocks == 0)
                    continue;
                uint NodeId = File.NodeId;
                uint Start = File.DataBlockStart;
                int Remaining = File.DataBlocks;
                uint PreviousKey = 0x80000000u | NodeId;
                uint FirstKey = Start;
                int ChunkIndex = 0;
                while (Remaining > 0)
                {
                    int Chunk = (int)Math.Min((ulong)Remaining, V.MaxExtentBlocks);
                    uint Key = Start + (uint)(File.DataBlocks - Remaining);
                    var Ext = new ExtentEntry
                    {
                        Key = Key,
                        Previous = ChunkIndex == 0 ? (0x80000000u | NodeId) : PreviousKey,
                        Blocks = (uint)Chunk,
                        Next = 0
                    };
                    // Next is linked below once the following chunk is known.
                    AllExtents.Add(Ext);
                    PreviousKey = Key;
                    Remaining -= Chunk;
                    ChunkIndex++;
                    if (ChunkIndex == 1)
                        File.FirstExtentBlock = FirstKey;
                }
            }
            // Rebuild chains by matching file ranges: sort by key and link extents that are adjacent
            // chunks belonging to the same object.
            var ByKey = new Dictionary<uint, ExtentEntry>();
            foreach (ExtentEntry E in AllExtents)
                ByKey[E.Key] = E;
            AllExtents.Sort((A, B) => A.Key.CompareTo(B.Key));
            // Determine each extent's successor from file records.
            foreach (WNode File in Files)
            {
                if (File.DataBlocks == 0)
                    continue;
                uint Start = File.DataBlockStart;
                int Remaining = File.DataBlocks;
                uint PrevKey = 0;
                while (Remaining > 0)
                {
                    int Chunk = (int)Math.Min((ulong)Remaining, V.MaxExtentBlocks);
                    uint Key = Start + (uint)(File.DataBlocks - Remaining);
                    Remaining -= Chunk;
                    uint NextKey = Remaining > 0 ? Start + (uint)(File.DataBlocks - Remaining) : 0;
                    if (ByKey.TryGetValue(Key, out ExtentEntry E))
                    {
                        E.Previous = PrevKey == 0 ? (0x80000000u | File.NodeId) : PrevKey;
                        E.Next = NextKey;
                    }
                    PrevKey = Key;
                }
            }

            // Root leaf for empty extent tree.
            if (AllExtents.Count == 0)
            {
                var RootPlan = new ExtentNodePlan
                {
                    Block = ExtentRootBlock,
                    Leaf = true,
                    NodeSize = (ushort)V.ExtentLeafSize
                };
                ExtentPlans.Add(RootPlan);
                return;
            }

            int LeafCap = ExtentLeafCapacity(BlockSize, V.ExtentLeafSize);
            int IdxCap = ExtentIndexCapacity(BlockSize);
            List<ExtentNodePlan> Current = new List<ExtentNodePlan>();
            if (AllExtents.Count <= LeafCap)
            {
                var RootPlan = new ExtentNodePlan
                {
                    Block = ExtentRootBlock,
                    Leaf = true,
                    NodeSize = (ushort)V.ExtentLeafSize
                };
                RootPlan.Extents.AddRange(AllExtents);
                ExtentPlans.Add(RootPlan);
                return;
            }

            int LeafCount = (AllExtents.Count + LeafCap - 1) / LeafCap;
            int BaseSize = AllExtents.Count / LeafCount;
            int Rem = AllExtents.Count % LeafCount;
            int Off = 0;
            for (int I = 0; I < LeafCount; I++)
            {
                int Size = BaseSize + (I < Rem ? 1 : 0);
                var Leaf = new ExtentNodePlan
                {
                    Block = Allocator.Alloc(),
                    Leaf = true,
                    NodeSize = (ushort)V.ExtentLeafSize
                };
                for (int J = 0; J < Size; J++)
                    Leaf.Extents.Add(AllExtents[Off + J]);
                Off += Size;
                ExtentPlans.Add(Leaf);
                Current.Add(Leaf);
            }

            var ChildRefs = Current.Select(N => new ExtentEntry
            {
                Key = N.Extents[0].Key,
                Blocks = N.Block
            }).ToList();

            while (ChildRefs.Count > IdxCap)
            {
                int ParentCount = (ChildRefs.Count + IdxCap - 1) / IdxCap;
                int GroupBase = ChildRefs.Count / ParentCount;
                int GroupRem = ChildRefs.Count % ParentCount;
                var NextLevel = new List<ExtentEntry>();
                int RefOff = 0;
                for (int P = 0; P < ParentCount; P++)
                {
                    int Size = GroupBase + (P < GroupRem ? 1 : 0);
                    var Parent = new ExtentNodePlan
                    {
                        Block = Allocator.Alloc(),
                        Leaf = false,
                        NodeSize = 8
                    };
                    for (int J = 0; J < Size; J++)
                        Parent.Children.Add(ChildRefs[RefOff + J]);
                    RefOff += Size;
                    ExtentPlans.Add(Parent);
                    NextLevel.Add(new ExtentEntry
                    {
                        Key = Parent.Children[0].Key,
                        Blocks = Parent.Block
                    });
                }
                ChildRefs = NextLevel;
            }

            var RootIndex = new ExtentNodePlan
            {
                Block = ExtentRootBlock,
                Leaf = false,
                NodeSize = 8
            };
            RootIndex.Children.AddRange(ChildRefs);
            ExtentPlans.Add(RootIndex);
        }

        private void BuildNodeTree()
        {
            int LeafCap = (BlockSize - 20) / 10;
            int IdxCap = (BlockSize - 20) / 4;
            int Shift = V.NodeShift(BlockSize);

            // Entries for all node numbers 1..MaxNodeId.
            var Entries = new Dictionary<uint, NodeTreeEntry>();
            Entries[SfsFormat.RootNode] = new NodeTreeEntry
            {
                Data = RootContainerBlock,
                Next = 0,
                Hash = 0
            };
            for (int I = 2; I <= MaxNodeId; I++)
                Entries[(uint)I] = new NodeTreeEntry { Data = SfsFormat.ReservedNode, Next = 0, Hash = 0 };
            if (RecycledNode != null)
            {
                Entries[SfsFormat.RecycledNode] = new NodeTreeEntry
                {
                    Data = RecycledNode.ContainerBlock,
                    Next = RecycledNode.HashNext,
                    Hash = RecycledNode.Hash16
                };
            }
            foreach (WNode Node in Nodes)
            {
                Entries[Node.NodeId] = new NodeTreeEntry
                {
                    Data = Node.ContainerBlock,
                    Next = Node.HashNext,
                    Hash = Node.Hash16
                };
            }

            int Height = 1;
            long Capacity = LeafCap;
            while (Capacity < MaxNodeId)
            {
                Height++;
                Capacity = checked(Capacity * IdxCap);
            }

            long CapacityForHeight(int H)
            {
                long C = LeafCap;
                for (int K = 1; K < H; K++)
                    C *= IdxCap;
                return C;
            }

            bool BuildNode(uint Block, int HeightRemaining, long FirstId)
            {
                byte[] Raw = new byte[BlockSize];
                SfsFormat.WriteBe32(Raw, 0, SfsFormat.NodcId);
                SfsFormat.WriteBe32(Raw, 8, Block);
                // nodenumber @12, nodes @16, entries @20
                SfsFormat.WriteBe32(Raw, 12, (uint)FirstId);
                if (HeightRemaining == 1)
                {
                    SfsFormat.WriteBe32(Raw, 16, 1);
                    bool Full = true;
                    for (int I = 0; I < LeafCap; I++)
                    {
                        long Id = FirstId + I;
                        int Off = 20 + I * 10;
                        if ((Id >= 1) && (Id <= MaxNodeId) && Entries.TryGetValue((uint)Id, out NodeTreeEntry E))
                        {
                            SfsFormat.WriteBe32(Raw, Off, E.Data);
                            SfsFormat.WriteBe32(Raw, Off + 4, E.Next);
                            SfsFormat.WriteBe16(Raw, Off + 8, E.Hash);
                            if (E.Data == 0)
                                Full = false;
                        }
                        else
                            Full = false;
                    }
                    SfsFormat.SealBlock(Raw, Sfs2);
                    Buffer.BlockCopy(Raw, 0, Image, checked((int)Block * BlockSize), BlockSize);
                    return Full;
                }
                long ChildCapacity = CapacityForHeight(HeightRemaining - 1);
                SfsFormat.WriteBe32(Raw, 16, (uint)ChildCapacity);
                bool NodeFull = true;
                for (int Slot = 0; Slot < IdxCap; Slot++)
                {
                    long ChildFirst = FirstId + Slot * ChildCapacity;
                    int Off = 20 + Slot * 4;
                    if (ChildFirst > MaxNodeId)
                    {
                        NodeFull = false;
                        continue;
                    }
                    uint ChildBlock = Allocator.Alloc();
                    bool ChildFull = BuildNode(ChildBlock, HeightRemaining - 1, ChildFirst);
                    uint Ptr = (uint)((ulong)ChildBlock << Shift);
                    if (ChildFull)
                        Ptr |= 1u;
                    else
                        NodeFull = false;
                    SfsFormat.WriteBe32(Raw, Off, Ptr);
                }
                SfsFormat.SealBlock(Raw, Sfs2);
                Buffer.BlockCopy(Raw, 0, Image, checked((int)Block * BlockSize), BlockSize);
                return NodeFull;
            }

            BuildNode(NodeRootBlock, Height, 1);
        }

        private void StoreMetadataBlock(uint Block, byte[] Raw)
        {
            Buffer.BlockCopy(Raw, 0, Image, checked((int)Block * BlockSize), Raw.Length);
        }

        private byte[] Image;

        private byte[] BuildImage(LinuxFilesystem Fs)
        {
            Reset();
            if ((Fs == null) || (Fs.Fs?.Root == null))
                throw new InvalidOperationException("SFS: empty filesystem tree");
            ParseOptions(Fs);
            BuildTree(Fs);
            PlanContainers();
            PlanCounts();
            ChooseTotalBlocks(Fs);
            Image = new byte[checked(TotalBlocks * BlockSize)];
            AllocateMetadataAndData(Image);
            // TROK marker block.
            byte[] Trok = new byte[BlockSize];
            SfsFormat.WriteBe32(Trok, 0, SfsFormat.TrokId);
            SfsFormat.WriteBe32(Trok, 8, TrokBlock);
            SfsFormat.SealBlock(Trok, Sfs2);
            StoreMetadataBlock(TrokBlock, Trok);
            WriteRootContainer();
            WriteChildContainers();
            WriteSoftLinks();
            WriteExtentBlocks();
            WriteAdminBlocks();
            WriteBitmapBlocks();
            WriteRootBlocks();
            return Image;
        }

        private void Reset()
        {
            FsData = null;
            Image = null;
            Root = null;
            RecycledNode = null;
            Nodes.Clear();
            Directories.Clear();
            Files.Clear();
            SymLinks.Clear();
            ExtentPlans.Clear();
            ExtraContainers = 0;
            ExtraHtabs = 0;
            TotalDataBlocks = 0;
            ExtentEntryCount = 0;
            ExtentExtraBlocks = 0;
            NodeTreeExtraBlocks = 0;
            AdminAreas = 0;
            BitmapBlocks = 0;
            DataStart = 0;
            TotalBlocks = 0;
        }

        private void WriteRootContainer()
        {
            byte[] Raw = new byte[BlockSize];
            SfsFormat.WriteBe32(Raw, 0, SfsFormat.ObjcId);
            SfsFormat.WriteBe32(Raw, 8, RootContainerBlock);
            // parent, next, previous = 0
            byte[] Record = SfsFormat.BuildRecord(V, Root.NameBytes, Array.Empty<byte>(),
                SfsFormat.RootNode, Root.StoredProtection, RootHtabBlock, Root.FirstDirBlock,
                SfsFormat.DateTimeToAmigaSeconds(Root.Time), SfsFormat.OtypeDir,
                (ushort)Root.Uid, (ushort)Root.Gid, true);
            if (SfsFormat.ObjcFirst + Record.Length > BlockSize - SfsFormat.RootInfoSize)
                throw new InvalidOperationException("SFS: root object record does not fit");
            Buffer.BlockCopy(Record, 0, Raw, SfsFormat.ObjcFirst, Record.Length);
            int InfoOff = BlockSize - SfsFormat.RootInfoSize;
            SfsFormat.WriteBe32(Raw, InfoOff, 0); // deleted blocks
            SfsFormat.WriteBe32(Raw, InfoOff + 4, 0); // deleted files
            SfsFormat.WriteBe32(Raw, InfoOff + 8, (uint)(TotalBlocks - (DataStart + TotalDataBlocks + ReservedEnd)));
            SfsFormat.WriteBe32(Raw, InfoOff + 12, SfsFormat.DateTimeToAmigaSeconds(Root.Time));
            SfsFormat.SealBlock(Raw, Sfs2);
            StoreMetadataBlock(RootContainerBlock, Raw);
        }

        private void WriteChildContainers()
        {
            foreach (WNode Dir in Directories)
            {
                var Plans = Dir.ContainerPlans;
                for (int I = 0; I < Plans.Count; I++)
                {
                    ContainerPlan Plan = Plans[I];
                    byte[] Raw = new byte[BlockSize];
                    SfsFormat.WriteBe32(Raw, 0, SfsFormat.ObjcId);
                    SfsFormat.WriteBe32(Raw, 8, Plan.Block);
                    SfsFormat.WriteBe32(Raw, 12, Dir.NodeId);
                    SfsFormat.WriteBe32(Raw, 16, I + 1 < Plans.Count ? Plans[I + 1].Block : 0);
                    SfsFormat.WriteBe32(Raw, 20, I > 0 ? Plans[I - 1].Block : 0);
                    int Off = SfsFormat.ObjcFirst;
                    foreach (WNode Child in Plan.Records)
                    {
                        uint DataField;
                        ulong SizeField;
                        bool IsDir = Child.Kind == WKind.Directory;
                        if (IsDir)
                        {
                            DataField = Child.IsRecycled ? 0 : Child.Hashtable;
                            SizeField = Child.FirstDirBlock;
                        }
                        else if (Child.Kind == WKind.SymLink)
                        {
                            DataField = Child.SymlinkBlock;
                            SizeField = 0;
                        }
                        else
                        {
                            DataField = Child.FirstExtentBlock;
                            SizeField = Child.Size;
                        }
                        byte[] Rec = SfsFormat.BuildRecord(V, Child.NameBytes, Child.CommentBytes,
                            Child.NodeId, Child.StoredProtection, DataField, SizeField,
                            SfsFormat.DateTimeToAmigaSeconds(Child.Time), Child.Bits,
                            (ushort)Child.Uid, (ushort)Child.Gid, IsDir);
                        if (Off + Rec.Length > BlockSize)
                            throw new InvalidOperationException("SFS: object record overflow in container");
                        Buffer.BlockCopy(Rec, 0, Raw, Off, Rec.Length);
                        Off += Rec.Length;
                    }
                    SfsFormat.SealBlock(Raw, Sfs2);
                    StoreMetadataBlock(Plan.Block, Raw);
                }
            }
        }

        private void WriteSoftLinks()
        {
            foreach (WNode Link in SymLinks)
            {
                byte[] Target = Link.TargetBytes;
                byte[] Raw = new byte[BlockSize];
                SfsFormat.WriteBe32(Raw, 0, SfsFormat.SlnkId);
                SfsFormat.WriteBe32(Raw, 8, Link.SymlinkBlock);
                SfsFormat.WriteBe32(Raw, 12, Link.NodeId);
                Buffer.BlockCopy(Target, 0, Raw, 24, Target.Length);
                SfsFormat.SealBlock(Raw, Sfs2);
                StoreMetadataBlock(Link.SymlinkBlock, Raw);
            }
        }

        private void WriteExtentBlocks()
        {
            foreach (ExtentNodePlan Plan in ExtentPlans)
            {
                byte[] Raw = new byte[BlockSize];
                SfsFormat.WriteBe32(Raw, 0, SfsFormat.BndcId);
                SfsFormat.WriteBe32(Raw, 8, Plan.Block);
                SfsFormat.WriteBe16(Raw, 12, (uint)(Plan.Leaf ? Plan.Extents.Count : Plan.Children.Count));
                Raw[14] = (byte)(Plan.Leaf ? 1 : 0);
                Raw[15] = (byte)Plan.NodeSize;
                int Off = 16;
                if (Plan.Leaf)
                {
                    foreach (ExtentEntry E in Plan.Extents.OrderBy(X => X.Key))
                    {
                        SfsFormat.WriteBe32(Raw, Off, E.Key);
                        SfsFormat.WriteBe32(Raw, Off + 4, E.Next);
                        SfsFormat.WriteBe32(Raw, Off + 8, E.Previous);
                        if (Sfs2)
                            SfsFormat.WriteBe32(Raw, Off + 12, E.Blocks);
                        else
                            SfsFormat.WriteBe16(Raw, Off + 12, E.Blocks);
                        Off += Plan.NodeSize;
                    }
                }
                else
                {
                    foreach (ExtentEntry C in Plan.Children)
                    {
                        SfsFormat.WriteBe32(Raw, Off, C.Key);
                        SfsFormat.WriteBe32(Raw, Off + 4, C.Blocks);
                        Off += 8;
                    }
                }
                SfsFormat.SealBlock(Raw, Sfs2);
                StoreMetadataBlock(Plan.Block, Raw);
            }
        }

        private void WriteAdminBlocks()
        {
            // Ensure all metadata blocks are known before computing area bitmaps.
            for (int A = 0; A < AdminAreas; A++)
            {
                uint Base = ReservedStart + (uint)(A * SfsFormat.AdminArea);
                uint Next = A + 1 < AdminAreas ? ReservedStart + (uint)((A + 1) * SfsFormat.AdminArea) : 0;
                uint Prev = A > 0 ? ReservedStart + (uint)((A - 1) * SfsFormat.AdminArea) : 0;
                uint Bits = 0;
                foreach (uint Block in Allocator.MetadataBlocks)
                {
                    if ((Block >= Base) && (Block < Base + SfsFormat.AdminArea))
                        Bits |= 0x80000000u >> (int)(Block - Base);
                }
                byte[] Raw = new byte[BlockSize];
                SfsFormat.WriteBe32(Raw, 0, SfsFormat.AdmcId);
                SfsFormat.WriteBe32(Raw, 8, Base);
                SfsFormat.WriteBe32(Raw, 12, Next);
                SfsFormat.WriteBe32(Raw, 16, Prev);
                Raw[20] = (byte)SfsFormat.AdminArea;
                SfsFormat.WriteBe32(Raw, 24, Base);
                SfsFormat.WriteBe32(Raw, 28, Bits);
                SfsFormat.SealBlock(Raw, Sfs2);
                StoreMetadataBlock(Base, Raw);
            }
        }

        private void WriteBitmapBlocks()
        {
            int BitsPerBlock = (BlockSize - 12) * 8;
            int UsedEnd = DataStart + TotalDataBlocks;
            int FreeEnd = TotalBlocks - (int)ReservedEnd;
            for (int I = 0; I < BitmapBlocks; I++)
            {
                byte[] Raw = new byte[BlockSize];
                SfsFormat.WriteBe32(Raw, 0, SfsFormat.BtmpId);
                SfsFormat.WriteBe32(Raw, 8, (uint)(DataStart - BitmapBlocks + I));
                long BaseBit = (long)I * BitsPerBlock;
                for (int ByteIndex = 0; ByteIndex < BlockSize - 12; ByteIndex++)
                {
                    byte Value = 0;
                    for (int Bit = 0; Bit < 8; Bit++)
                    {
                        long N = BaseBit + (long)ByteIndex * 8 + Bit;
                        if ((N >= UsedEnd) && (N < FreeEnd) && (N < TotalBlocks))
                            Value |= (byte)(0x80 >> Bit);
                    }
                    Raw[12 + ByteIndex] = Value;
                }
                SfsFormat.SealBlock(Raw, Sfs2);
                StoreMetadataBlock((uint)(DataStart - BitmapBlocks + I), Raw);
            }
        }

        private void WriteRootBlocks()
        {
            for (int Copy = 0; Copy < 2; Copy++)
            {
                uint Block = Copy == 0 ? 0u : (uint)(TotalBlocks - 1);
                byte[] Raw = new byte[BlockSize];
                SfsFormat.WriteBe32(Raw, 0, V.RootId);
                SfsFormat.WriteBe32(Raw, 8, Block);
                SfsFormat.WriteBe16(Raw, 12, V.Version);
                SfsFormat.WriteBe16(Raw, 14, 0);
                SfsFormat.WriteBe32(Raw, 16, SfsFormat.DateTimeToAmigaSeconds(Root.Time));
                Raw[20] = (byte)((CaseSensitive ? SfsFormat.RootBitCaseSensitive : 0) |
                    (Recycled ? SfsFormat.RootBitRecycled : 0));
                SfsFormat.WriteBe64(Raw, 32, 0);
                SfsFormat.WriteBe64(Raw, 40, (ulong)TotalBlocks * (ulong)BlockSize);
                SfsFormat.WriteBe32(Raw, 48, (uint)TotalBlocks);
                SfsFormat.WriteBe32(Raw, 52, (uint)BlockSize);
                SfsFormat.WriteBe32(Raw, 96, (uint)(DataStart - BitmapBlocks));
                SfsFormat.WriteBe32(Raw, 100, ReservedStart);
                SfsFormat.WriteBe32(Raw, 104, RootContainerBlock);
                SfsFormat.WriteBe32(Raw, 108, ExtentRootBlock);
                SfsFormat.WriteBe32(Raw, 112, NodeRootBlock);
                SfsFormat.SealBlock(Raw, Sfs2);
                StoreMetadataBlock(Block, Raw);
            }
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            try
            {
                new SfsWriter(Sfs2).BuildImage(Fs);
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
                FsData = new SfsWriter(Sfs2).BuildImage(Fs);
            }
            catch (Exception E)
            {
                throw new InvalidOperationException(
                    "SFS writer cannot build the filesystem (check names, types, size or free space): " +
                    E.Message, E);
            }
        }
    }
}
