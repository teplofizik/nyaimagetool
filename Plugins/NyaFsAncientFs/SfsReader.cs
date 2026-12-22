using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only Amiga Smart File System reader. Handles classic SFS\0
    /// (structure version 3) and AmigaOS 4 / MorphOS SFS\2 (version 4),
    /// raw partitions and Amiga RDB (.hdf) disk images, block sizes
    /// 512..32768, 64-bit SFS2 file sizes, SFS extent B-trees, multi-block
    /// directories, soft links, Latin-1 names up to 107 bytes, SFS comments,
    /// UID/GID/protection bits and timestamps.
    /// </summary>
    public sealed class SfsReader : IFilesystemReader, IRootFsInfo, IDirectoryIdentity, IReadCompleteness
    {
        private enum NodeKind
        {
            File,
            Directory,
            SymLink
        }

        private sealed class Node
        {
            public uint NodeId;
            public string Name = "";
            public byte[] NameBytes = Array.Empty<byte>();
            public string Path = "";
            public string Comment = "";
            public Node Parent;
            public NodeKind Kind;
            public byte Bits;
            public uint Uid;
            public uint Gid;
            public uint Mode;
            public uint StoredProtection;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public uint FirstDirBlock;
            public uint Hashtable;
            public uint Data;
            public ulong Size;
            public string LinkTarget;
            public readonly List<Node> Children = new List<Node>();
            public readonly Dictionary<string, Node> ByName = new Dictionary<string, Node>(StringComparer.Ordinal);
        }

        private sealed class RawRecord
        {
            public byte[] NameBytes = Array.Empty<byte>();
            public byte[] CommentBytes = Array.Empty<byte>();
            public string Name = "";
            public string Comment = "";
            public ushort Uid;
            public ushort Gid;
            public uint NodeId;
            public uint StoredProtection;
            public uint Data;
            public uint FirstDirBlock;
            public uint Hashtable;
            public ulong Size;
            public uint Date;
            public byte Bits;
            public bool IsDirectory => ((Bits & SfsFormat.OtypeDir) != 0) &&
                ((Bits & SfsFormat.OtypeLink) == 0);
            public bool IsLink => (Bits & SfsFormat.OtypeLink) != 0;
            public bool IsHardLink => (Bits & SfsFormat.OtypeHardLink) != 0;
            public bool IsHidden => (Bits & SfsFormat.OtypeHidden) != 0;
        }

        private sealed class RootInfo
        {
            public int RootBlockNumber;
            public uint TotalBlocks;
            public int BlockSize;
            public ushort Version;
            public ushort Sequence;
            public uint DateCreated;
            public byte Bits;
            public ulong FirstByte;
            public ulong LastByte;
            public uint BitmapBase;
            public uint AdminContainer;
            public uint RootObjectContainer;
            public uint ExtentRoot;
            public uint NodeRoot;
        }

        private sealed class ExtentInfo
        {
            public uint Next;
            public uint Previous;
            public uint Blocks;
        }

        private readonly byte[] Data;
        private readonly SfsFormat.Variant Variant;
        private readonly long BaseOffset;
        private readonly Node Root;
        private readonly Dictionary<uint, Node> NodesById = new Dictionary<uint, Node>();
        private readonly HashSet<uint> LoadingDirectories = new HashSet<uint>();

        public long VolumeBytes { get; private set; }
        public string VolumeName { get; private set; } = "";
        public uint TotalBlocks { get; private set; }
        public uint FreeBlocks { get; private set; }
        public uint DeletedBlocks { get; private set; }
        public uint DeletedFiles { get; private set; }
        public int BlockSize { get; private set; }
        public bool IsSfs2 => Variant.IsSfs2;
        public bool CaseSensitive { get; private set; }
        public bool IsComplete { get; private set; } = true;

        public SfsReader(byte[] Data, string SourceName = null, bool? ExpectSfs2 = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!SfsFormat.TryFindVolume(this.Data, ExpectSfs2, out long Offset, out long Length, out bool Sfs2))
                throw new InvalidOperationException("Not an SFS/SFS2 filesystem image");

            BaseOffset = Offset;
            Variant = SfsFormat.GetVariant(Sfs2);

            RootInfo Info = LoadRootBlock();
            RootExtentRoot = Info.ExtentRoot;
            RootNodeRoot = Info.NodeRoot;
            TotalBlocks = Info.TotalBlocks;
            BlockSize = Info.BlockSize;
            VolumeBytes = checked((long)TotalBlocks * BlockSize);
            if ((VolumeBytes <= 0) || (BaseOffset + VolumeBytes > Data.Length))
                throw new InvalidOperationException("SFS volume extends past the end of the image");
            CaseSensitive = (Info.Bits & SfsFormat.RootBitCaseSensitive) != 0;

            byte[] RootContainer = ReadMetadataBlock(Info.RootObjectContainer, SfsFormat.ObjcId);
            if (RootContainer == null)
                throw new InvalidOperationException("SFS root object container is unreadable");

            int RootInfoOff = BlockSize - SfsFormat.RootInfoSize;
            DeletedBlocks = SfsFormat.ReadBe32(RootContainer, RootInfoOff);
            DeletedFiles = SfsFormat.ReadBe32(RootContainer, RootInfoOff + 4);
            FreeBlocks = SfsFormat.ReadBe32(RootContainer, RootInfoOff + 8);
            uint InfoDateCreated = SfsFormat.ReadBe32(RootContainer, RootInfoOff + 12);

            var Records = ParseContainerRecords(RootContainer, true);
            RawRecord RootRecord = null;
            foreach (RawRecord R in Records)
            {
                if (R.NodeId == SfsFormat.RootNode)
                {
                    RootRecord = R;
                    break;
                }
            }
            if (RootRecord == null)
            {
                if (Records.Count == 0)
                    throw new InvalidOperationException("SFS root object record is missing");
                RootRecord = Records[0];
            }

            Root = BuildNode(RootRecord, null, "");
            Root.NodeId = SfsFormat.RootNode;
            Root.Path = "";
            Root.Name = SfsFormat.DecodeLatin1(RootRecord.NameBytes);
            VolumeName = Root.Name;
            if ((InfoDateCreated != 0) && (Root.Created == DateTime.MinValue))
                Root.Created = SfsFormat.AmigaSecondsToDateTime(InfoDateCreated);
            NodesById[Root.NodeId] = Root;

            // The root record points to the first container of the root directory's
            // children. The root container itself holds only the volume root record.
            Root.FirstDirBlock = RootRecord.FirstDirBlock;
            Root.Hashtable = RootRecord.Hashtable;
            LoadDirectory(Root, 0);
        }

        private RootInfo LoadRootBlock()
        {
            long Start = BaseOffset;
            if ((Start + 56) > Data.Length)
                throw new InvalidOperationException("SFS root block is truncated");
            uint RawTotal = SfsFormat.ReadBe32(Data, checked((int)Start + 48));
            uint RawBs = SfsFormat.ReadBe32(Data, checked((int)Start + 52));
            if ((RawTotal < 4) || (RawBs < 512) || (RawBs > 32768) ||
                !SfsFormat.IsPowerOfTwo(RawBs))
                throw new InvalidOperationException("SFS root block has invalid geometry");
            long ExpectedLength = (long)RawTotal * RawBs;
            if (Start + ExpectedLength > Data.Length)
                throw new InvalidOperationException("SFS volume is larger than the image");

            if (TryReadRootAt(0, RawTotal, checked((int)RawBs), out RootInfo Primary))
                return Primary;
            if (TryReadRootAt(checked((int)(RawTotal - 1)), RawTotal, checked((int)RawBs), out RootInfo Secondary))
            {
                IsComplete = false;
                return Secondary;
            }
            throw new InvalidOperationException("SFS root block validation failed");
        }

        private bool TryReadRootAt(int BlockNumber, uint ExpectedTotal, int ExpectedBs,
            out RootInfo Info)
        {
            Info = null;
            long Off = BaseOffset + (long)BlockNumber * ExpectedBs;
            if ((BlockNumber < 0) || (Off < BaseOffset) || (Off + ExpectedBs > Data.Length))
                return false;
            if (SfsFormat.ReadBe32(Data, checked((int)Off)) != Variant.RootId)
                return false;
            if (SfsFormat.ReadBe16(Data, checked((int)Off + 12)) != Variant.Version)
                return false;
            if (SfsFormat.ReadBe32(Data, checked((int)Off + 48)) != ExpectedTotal ||
                SfsFormat.ReadBe32(Data, checked((int)Off + 52)) != (uint)ExpectedBs)
                return false;
            if (!SfsFormat.VerifyBlock(Data, checked((int)Off), ExpectedBs, Variant.RootId,
                    (uint)BlockNumber, Variant.IsSfs2))
                return false;

            uint Bitmap = SfsFormat.ReadBe32(Data, checked((int)Off + 96));
            uint Admin = SfsFormat.ReadBe32(Data, checked((int)Off + 100));
            uint RootCont = SfsFormat.ReadBe32(Data, checked((int)Off + 104));
            uint Extent = SfsFormat.ReadBe32(Data, checked((int)Off + 108));
            uint Nodes = SfsFormat.ReadBe32(Data, checked((int)Off + 112));
            if ((Bitmap == 0) || (Bitmap >= ExpectedTotal) || (Admin == 0) || (Admin >= ExpectedTotal) ||
                (RootCont == 0) || (RootCont >= ExpectedTotal) ||
                (Extent == 0) || (Extent >= ExpectedTotal) ||
                (Nodes == 0) || (Nodes >= ExpectedTotal))
                return false;

            Info = new RootInfo
            {
                RootBlockNumber = BlockNumber,
                TotalBlocks = ExpectedTotal,
                BlockSize = ExpectedBs,
                Version = SfsFormat.ReadBe16(Data, checked((int)Off + 12)),
                Sequence = SfsFormat.ReadBe16(Data, checked((int)Off + 14)),
                DateCreated = SfsFormat.ReadBe32(Data, checked((int)Off + 16)),
                Bits = Data[checked((int)Off + 20)],
                FirstByte = SfsFormat.ReadBe64(Data, checked((int)Off + 32)),
                LastByte = SfsFormat.ReadBe64(Data, checked((int)Off + 40)),
                BitmapBase = Bitmap,
                AdminContainer = Admin,
                RootObjectContainer = RootCont,
                ExtentRoot = Extent,
                NodeRoot = Nodes
            };
            return true;
        }

        private byte[] ReadMetadataBlock(uint BlockNumber, uint ExpectedId)
        {
            try
            {
                if ((BlockNumber >= TotalBlocks) || (BlockNumber == 0))
                    return null;
                long Off = BaseOffset + (long)BlockNumber * BlockSize;
                if ((Off < BaseOffset) || (Off + BlockSize > Data.Length))
                    return null;
                if (!SfsFormat.VerifyBlock(Data, checked((int)Off), BlockSize, ExpectedId,
                        BlockNumber, Variant.IsSfs2))
                    return null;
                byte[] Result = new byte[BlockSize];
                Buffer.BlockCopy(Data, checked((int)Off), Result, 0, BlockSize);
                return Result;
            }
            catch
            {
                return null;
            }
        }

        private List<RawRecord> ParseContainerRecords(byte[] Block, bool IsRootContainer)
        {
            var Result = new List<RawRecord>();
            int End = BlockSize - (IsRootContainer ? SfsFormat.RootInfoSize : 0);
            int Off = SfsFormat.ObjcFirst;
            int Fixed = Variant.RecordHeaderSize;
            int ParseGuard = 0;
            while ((Off + Fixed + 2 <= End) && (ParseGuard++ < BlockSize))
            {
                // The first byte of the name is the record-list terminator.
                if (Block[Off + Fixed] == 0)
                    break;
                int NameOff = Off + Fixed;
                int NameEnd = Array.IndexOf(Block, (byte)0, NameOff, End - NameOff);
                if (NameEnd < 0)
                    throw new InvalidOperationException("SFS object record name is unterminated");
                int CommentOff = NameEnd + 1;
                if (CommentOff > End)
                    throw new InvalidOperationException("SFS object record comment is missing");
                int CommentEnd = Array.IndexOf(Block, (byte)0, CommentOff, End - CommentOff);
                if (CommentEnd < 0)
                    throw new InvalidOperationException("SFS object record comment is unterminated");

                var R = new RawRecord();
                R.Uid = SfsFormat.ReadBe16(Block, Off);
                R.Gid = SfsFormat.ReadBe16(Block, Off + 2);
                R.NodeId = SfsFormat.ReadBe32(Block, Off + 4);
                R.StoredProtection = SfsFormat.ReadBe32(Block, Off + 8);
                R.Data = SfsFormat.ReadBe32(Block, Off + 12);
                R.Bits = Block[Off + Variant.BitsOffset];
                R.Date = SfsFormat.ReadBe32(Block, Off + Variant.DateOffset);
                if (R.IsDirectory)
                {
                    R.FirstDirBlock = SfsFormat.ReadBe32(Block, Off + 16);
                    R.Hashtable = R.Data;
                    R.Size = 0;
                }
                else
                {
                    R.FirstDirBlock = 0;
                    R.Hashtable = 0;
                    if (Variant.IsSfs2)
                        R.Size = ((ulong)SfsFormat.ReadBe16(Block, Off + 16) << 32) |
                            SfsFormat.ReadBe32(Block, Off + 18);
                    else
                        R.Size = SfsFormat.ReadBe32(Block, Off + 16);
                }
                int NameLen = NameEnd - NameOff;
                int CommentLen = CommentEnd - CommentOff;
                R.NameBytes = new byte[NameLen];
                Buffer.BlockCopy(Block, NameOff, R.NameBytes, 0, NameLen);
                R.CommentBytes = new byte[CommentLen];
                Buffer.BlockCopy(Block, CommentOff, R.CommentBytes, 0, CommentLen);
                R.Name = SfsFormat.DecodeLatin1(R.NameBytes);
                R.Comment = SfsFormat.DecodeLatin1(R.CommentBytes);
                Result.Add(R);

                int Length = CommentEnd + 1 - Off;
                if ((Length & 1) != 0)
                    Length++;
                if (Length <= 0)
                    throw new InvalidOperationException("SFS object record has zero length");
                Off += Length;
            }
            return Result;
        }

        private Node BuildNode(RawRecord R, Node Parent, string ParentPath)
        {
            var N = new Node
            {
                NodeId = R.NodeId,
                Name = R.Name,
                NameBytes = R.NameBytes,
                Comment = R.Comment,
                Parent = Parent,
                Bits = R.Bits,
                Uid = R.Uid,
                Gid = R.Gid,
                StoredProtection = R.StoredProtection,
                Modified = SfsFormat.AmigaSecondsToDateTime(R.Date),
                Created = SfsFormat.AmigaSecondsToDateTime(R.Date),
                FirstDirBlock = R.FirstDirBlock,
                Hashtable = R.Hashtable,
                Data = R.Data,
                Size = R.Size
            };
            N.Path = String.IsNullOrEmpty(ParentPath) ? N.Name : ParentPath + "/" + N.Name;
            N.Mode = SfsFormat.ProtectionToPerm(R.StoredProtection, R.IsDirectory);
            if (!R.IsDirectory && R.IsLink && !R.IsHardLink)
                N.Kind = NodeKind.SymLink;
            else if (R.IsDirectory)
                N.Kind = NodeKind.Directory;
            else
                N.Kind = NodeKind.File;
            return N;
        }

        private string Key(byte[] Name, bool CaseSensitive)
        {
            char[] Chars = new char[Name.Length];
            for (int I = 0; I < Name.Length; I++)
                Chars[I] = (char)SfsFormat.UpperByte(Name[I], CaseSensitive);
            return new string(Chars);
        }

        private string Key(string Name)
        {
            byte[] Bytes = SfsFormat.EncodeLatin1(Name, true);
            return Key(Bytes, CaseSensitive);
        }

        private string ReadLinkTarget(Node Link)
        {
            byte[] Block = ReadMetadataBlock(Link.Data, SfsFormat.SlnkId);
            if (Block == null)
            {
                IsComplete = false;
                return "";
            }
            if (SfsFormat.ReadBe32(Block, 12) != Link.NodeId)
            {
                IsComplete = false;
                return "";
            }
            int End = Array.IndexOf(Block, (byte)0, 24);
            if (End < 0)
            {
                IsComplete = false;
                return "";
            }
            return SfsFormat.DecodeLatin1(Block, 24, End - 24);
        }

        private void LoadDirectory(Node Dir, int Depth)
        {
            if (Depth > 64)
            {
                IsComplete = false;
                return;
            }
            if (!LoadingDirectories.Add(Dir.NodeId))
            {
                IsComplete = false;
                return;
            }
            try
            {
                var SeenContainers = new HashSet<uint>();
                uint ExpectedPrevious = 0;
                uint BlockNumber = Dir.FirstDirBlock;
                int Guard = 0;
                while ((BlockNumber != 0) && (Guard++ < MaxDirContainers))
                {
                    if (!SeenContainers.Add(BlockNumber) || (BlockNumber >= TotalBlocks))
                    {
                        IsComplete = false;
                        break;
                    }
                    byte[] Container = ReadMetadataBlock(BlockNumber, SfsFormat.ObjcId);
                    if (Container == null)
                    {
                        IsComplete = false;
                        break;
                    }
                    uint Parent = SfsFormat.ReadBe32(Container, 12);
                    uint Next = SfsFormat.ReadBe32(Container, 16);
                    uint Previous = SfsFormat.ReadBe32(Container, 20);
                    if ((Parent != Dir.NodeId) || (Previous != ExpectedPrevious))
                        IsComplete = false;

                    List<RawRecord> Records;
                    try
                    {
                        Records = ParseContainerRecords(Container, false);
                    }
                    catch
                    {
                        IsComplete = false;
                        break;
                    }
                    if (Records.Count == 0)
                        IsComplete = false;

                    foreach (RawRecord R in Records)
                    {
                        if (R.IsHidden)
                            continue;
                        if (R.NameBytes.Length == 0)
                        {
                            IsComplete = false;
                            continue;
                        }
                        Node Child = BuildNode(R, Dir, Dir.Path);
                        if (Child.Kind == NodeKind.SymLink)
                            Child.LinkTarget = ReadLinkTarget(Child);

                        string ChildKey = Key(R.NameBytes, CaseSensitive);
                        if (Dir.ByName.ContainsKey(ChildKey))
                        {
                            IsComplete = false;
                            continue;
                        }
                        Dir.ByName[ChildKey] = Child;
                        Dir.Children.Add(Child);
                        if (!NodesById.ContainsKey(Child.NodeId))
                            NodesById[Child.NodeId] = Child;
                        else
                            IsComplete = false;

                        if (Child.Kind == NodeKind.Directory)
                            LoadDirectory(Child, Depth + 1);
                    }

                    ExpectedPrevious = BlockNumber;
                    BlockNumber = Next;
                }
                if (BlockNumber != 0)
                    IsComplete = false;
            }
            finally
            {
                LoadingDirectories.Remove(Dir.NodeId);
            }
        }

        private const int MaxDirContainers = 1_000_000;

        private Node Resolve(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/"))
                return Root;
            string Norm = Path.Replace('\\', '/');
            string[] Parts = Norm.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            Node Cur = Root;
            foreach (string Part in Parts)
            {
                if (Cur.Kind != NodeKind.Directory)
                    return null;
                if (!Cur.ByName.TryGetValue(Key(Part), out Node Next))
                    return null;
                Cur = Next;
            }
            return Cur;
        }

        private bool TryReadExtent(uint KeyBlock, out ExtentInfo Info)
        {
            Info = null;
            uint BlockNumber = 0;
            // The caller caches the extent root separately; it is stored in the root block.
            BlockNumber = RootExtentRoot;
            var Seen = new HashSet<uint>();
            for (int Depth = 0; Depth < 32; Depth++)
            {
                if (!Seen.Add(BlockNumber) || (BlockNumber >= TotalBlocks))
                    return false;
                byte[] Block = ReadMetadataBlock(BlockNumber, SfsFormat.BndcId);
                if (Block == null)
                    return false;
                ushort Count = SfsFormat.ReadBe16(Block, 12);
                bool IsLeaf = Block[14] != 0;
                int NodeSize = Block[15];
                int ExpectedSize = IsLeaf ? Variant.ExtentLeafSize : 8;
                if ((NodeSize != ExpectedSize) || (SfsFormat.BTreeHeaderSize + Count * NodeSize > BlockSize))
                    return false;
                // Validate ordering as this tree is used for random extent lookups.
                uint LastKey = 0;
                for (int I = 0; I < Count; I++)
                {
                    uint EntryKey = SfsFormat.ReadBe32(Block, SfsFormat.BTreeHeaderSize + I * NodeSize);
                    if ((I > 0) && (EntryKey <= LastKey))
                        return false;
                    LastKey = EntryKey;
                }
                if (IsLeaf)
                {
                    for (int I = 0; I < Count; I++)
                    {
                        int Off = SfsFormat.BTreeHeaderSize + I * NodeSize;
                        uint EntryKey = SfsFormat.ReadBe32(Block, Off);
                        if (EntryKey != KeyBlock)
                            continue;
                        uint Next = SfsFormat.ReadBe32(Block, Off + 4);
                        uint Previous = SfsFormat.ReadBe32(Block, Off + 8);
                        uint Blocks = Variant.IsSfs2
                            ? SfsFormat.ReadBe32(Block, Off + 12)
                            : SfsFormat.ReadBe16(Block, Off + 12);
                        if ((Blocks == 0) || ((ulong)EntryKey + Blocks > TotalBlocks))
                            return false;
                        Info = new ExtentInfo { Next = Next, Previous = Previous, Blocks = Blocks };
                        return true;
                    }
                    return false;
                }
                if (Count == 0)
                    return false;
                int Selected = 0;
                for (int I = 0; I < Count; I++)
                {
                    uint EntryKey = SfsFormat.ReadBe32(Block, SfsFormat.BTreeHeaderSize + I * 8);
                    if (EntryKey <= KeyBlock)
                        Selected = I;
                    else
                        break;
                }
                uint Child = SfsFormat.ReadBe32(Block, SfsFormat.BTreeHeaderSize + Selected * 8 + 4);
                if ((Child == 0) || (Child >= TotalBlocks))
                    return false;
                BlockNumber = Child;
            }
            return false;
        }

        // Captured from the selected root block before directory loading.
        private uint RootExtentRoot;
        private uint RootNodeRoot;

        private byte[] ReadFile(Node Node)
        {
            if (Node.Size == 0)
                return Array.Empty<byte>();
            if (Node.Size > Int32.MaxValue)
            {
                IsComplete = false;
                return Array.Empty<byte>();
            }
            byte[] Result = new byte[(int)Node.Size];
            int Written = 0;
            ulong Remaining = Node.Size;
            uint Key = Node.Data;
            uint ExpectedPrevious = 0x80000000u | Node.NodeId;
            var Seen = new HashSet<uint>();
            int Guard = 0;
            while (Key != 0 && Guard++ < SfsFormat.MaxChain)
            {
                if (!Seen.Add(Key))
                {
                    IsComplete = false;
                    break;
                }
                if (!TryReadExtent(Key, out ExtentInfo Ext))
                {
                    IsComplete = false;
                    break;
                }
                if (Ext.Previous != ExpectedPrevious)
                    IsComplete = false;
                ulong ExtentBytes = (ulong)Ext.Blocks * (uint)BlockSize;
                int Take = (int)Math.Min(Remaining, ExtentBytes);
                long Offset = BaseOffset + (long)Key * BlockSize;
                if ((Offset < BaseOffset) || (Offset + Take > Data.Length))
                {
                    IsComplete = false;
                    break;
                }
                Buffer.BlockCopy(Data, checked((int)Offset), Result, Written, Take);
                Written += Take;
                Remaining -= (uint)Take;
                ExpectedPrevious = Key;
                Key = Ext.Next;
                if (Remaining == 0)
                    break;
            }
            if ((Remaining != 0) || (Written != (int)Node.Size))
            {
                IsComplete = false;
                if (Written == 0)
                    return Array.Empty<byte>();
                Array.Resize(ref Result, Written);
            }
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
                var Entry = new FilesystemEntry(Type, Child.Path, Child.Uid, Child.Gid,
                    Child.Mode, EntrySize)
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    InodeId = Child.NodeId,
                    LinkCount = 1
                };
                if (!String.IsNullOrEmpty(Child.Comment))
                {
                    Entry.Xattrs = new Dictionary<string, byte[]>(StringComparer.Ordinal)
                    {
                        ["user.sfs.comment"] = SfsFormat.EncodeLatin1(Child.Comment)
                    };
                }
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public string ReadLink(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.SymLink))
                return null;
            return Node.LinkTarget ?? "";
        }

        public byte[] Read(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.File))
                return null;
            return ReadFile(Node);
        }

        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root.Uid;
            Group = Root.Gid;
            Mode = Root.Mode;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || (Dir.Kind != NodeKind.Directory))
                return null;
            return "sfs:" + Dir.NodeId.ToString();
        }
    }
}
