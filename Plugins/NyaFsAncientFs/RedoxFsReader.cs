using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only RedoxFS (Redox OS default copy-on-write filesystem,
    /// on-disk structure version 8) reader. Supports raw RedoxFS images
    /// (with or without a reserved bootloader prefix), 4 KiB blocks,
    /// multi-generation header ring, global object tree, H-tree directories,
    /// inline and record-based files/symlinks, raw and LZ4-compressed records,
    /// Unix metadata, hardlink identities and data/block checksums.
    /// </summary>
    public sealed class RedoxFsReader : IFilesystemReader, IRootFsInfo, IDirectoryIdentity, IReadCompleteness
    {
        private enum NodeKind
        {
            File,
            Directory,
            SymLink
        }

        private sealed class Node
        {
            public uint TreeId;
            public string Name = "";
            public byte[] NameBytes = Array.Empty<byte>();
            public string Path = "";
            public Node Parent;
            public NodeKind Kind;
            public uint Mode;
            public uint User;
            public uint Group;
            public uint Links;
            public ulong Size;
            public ulong Blocks;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public DateTime Accessed = DateTime.MinValue;
            public bool Inline;
            public byte[] InlineData;
            public byte[] NodeRaw;
            public string LinkTarget;
            public readonly List<Node> Children = new List<Node>();
            public readonly Dictionary<string, Node> ByName = new Dictionary<string, Node>(StringComparer.Ordinal);
        }

        private sealed class DirEntry
        {
            public uint TreeId;
            public byte[] NameBytes;
            public string Name;
        }

        private readonly byte[] Data;
        private readonly int BaseBlock;
        private readonly int VolumeBlocks;
        private readonly RedoxFsFormat.HeaderInfo Header;
        private readonly Node Root;
        private readonly HashSet<uint> LoadingDirs = new HashSet<uint>();

        public long VolumeBytes { get; private set; }
        public int BlockSize => RedoxFsFormat.BlockSize;
        public ulong TotalBlocks => (ulong)VolumeBlocks;
        public ulong Generation => Header.Generation;
        public byte[] Uuid => (byte[])Header.Uuid.Clone();
        public string VolumeName => "";
        public bool IsComplete { get; private set; } = true;

        public RedoxFsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!RedoxFsFormat.TryFindVolume(this.Data, out Header))
                throw new InvalidOperationException("Not a RedoxFS filesystem image");
            if (Header.Size < (ulong)(RedoxFsFormat.BlockSize * 260))
                throw new InvalidOperationException("RedoxFS volume is too small");
            BaseBlock = Header.BaseBlock;
            VolumeBlocks = checked((int)(Header.Size / RedoxFsFormat.BlockSize));
            if ((ulong)(BaseBlock + VolumeBlocks) * RedoxFsFormat.BlockSize > (ulong)Data.Length)
                throw new InvalidOperationException("RedoxFS volume extends past the end of the image");
            VolumeBytes = checked((long)Header.Size);

            // Validate the root of the global tree and read root node (TreePtr::root() == 1).
            if (!TryReadTreeRoot(out _))
                throw new InvalidOperationException("RedoxFS root tree is unreadable");
            byte[] RootRaw = ReadNodeRaw(1);
            if (RootRaw == null)
                throw new InvalidOperationException("RedoxFS root node is unreadable");
            Root = ParseNode(1, RootRaw, null, "");
            if (Root.Kind != NodeKind.Directory)
                throw new InvalidOperationException("RedoxFS root node is not a directory");
            LoadDirectory(Root, 0);
        }

        public static bool IsRedoxFs(byte[] Data) => RedoxFsFormat.IsRedoxFs(Data);

        private bool TryGetBlock(ulong RelativeIndex, int BlockCount, out byte[] Bytes)
        {
            Bytes = null;
            if ((BlockCount <= 0) || (RelativeIndex + (ulong)BlockCount > (ulong)VolumeBlocks))
                return false;
            long Offset = (long)(BaseBlock + (long)RelativeIndex) * RedoxFsFormat.BlockSize;
            long Length = (long)BlockCount * RedoxFsFormat.BlockSize;
            if ((Offset < 0) || (Offset + Length > Data.Length))
                return false;
            Bytes = new byte[Length];
            Buffer.BlockCopy(Data, checked((int)Offset), Bytes, 0, checked((int)Length));
            return true;
        }

        private bool TryReadPtrBlock(RedoxFsFormat.BlockPtr Ptr, out byte[] Block)
        {
            Block = null;
            if (Ptr.IsNull || Ptr.Level != 0 || Ptr.DecompLevel != 0)
                return false;
            if (!TryGetBlock(Ptr.Index, 1, out Block))
                return false;
            if (RedoxFsFormat.SeaHash(Block) != Ptr.Hash)
            {
                Block = null;
                return false;
            }
            return true;
        }

        private bool TryReadTreeRoot(out byte[] L3Block)
        {
            return TryReadPtrBlock(Header.Tree, out L3Block);
        }

        private byte[] ReadNodeRaw(uint TreeId)
        {
            if (TreeId == 0)
                return null;
            uint I3 = (TreeId >> 24) & 0xFF;
            uint I2 = (TreeId >> 16) & 0xFF;
            uint I1 = (TreeId >> 8) & 0xFF;
            uint I0 = TreeId & 0xFF;
            if ((I3 >= 254) || (I2 >= 254) || (I1 >= 254) || (I0 >= 254))
                return null;
            if (!TryReadTreeRoot(out byte[] L3))
                return null;
            var P = RedoxFsFormat.ReadPtr(L3, checked((int)I3 * 16));
            if (!TryReadPtrBlock(P, out byte[] L2))
                return null;
            P = RedoxFsFormat.ReadPtr(L2, checked((int)I2 * 16));
            if (!TryReadPtrBlock(P, out byte[] L1))
                return null;
            P = RedoxFsFormat.ReadPtr(L1, checked((int)I1 * 16));
            if (!TryReadPtrBlock(P, out byte[] L0))
                return null;
            P = RedoxFsFormat.ReadPtr(L0, checked((int)I0 * 16));
            if (!TryReadPtrBlock(P, out byte[] Raw))
                return null;
            return Raw;
        }

        private Node ParseNode(uint TreeId, byte[] Raw, Node Parent, string Path)
        {
            uint FullMode = RedoxFsFormat.ReadLe16(Raw, 0);
            uint Type = FullMode & RedoxFsFormat.NodeModeMask;
            var N = new Node
            {
                TreeId = TreeId,
                Parent = Parent,
                Path = Path,
                Mode = FullMode & RedoxFsFormat.NodePermMask,
                User = RedoxFsFormat.ReadLe32(Raw, 2),
                Group = RedoxFsFormat.ReadLe32(Raw, 6),
                Links = RedoxFsFormat.ReadLe32(Raw, 10),
                Size = RedoxFsFormat.ReadLe64(Raw, 14),
                Blocks = RedoxFsFormat.ReadLe64(Raw, 22),
                Created = RedoxFsFormat.UnixToDateTime(RedoxFsFormat.ReadLe64(Raw, 30), RedoxFsFormat.ReadLe32(Raw, 38)),
                Modified = RedoxFsFormat.UnixToDateTime(RedoxFsFormat.ReadLe64(Raw, 42), RedoxFsFormat.ReadLe32(Raw, 50)),
                Accessed = RedoxFsFormat.UnixToDateTime(RedoxFsFormat.ReadLe64(Raw, 54), RedoxFsFormat.ReadLe32(Raw, 62))
            };
            if (Type == RedoxFsFormat.NodeModeDir)
                N.Kind = NodeKind.Directory;
            else if (Type == RedoxFsFormat.NodeModeSymlink)
                N.Kind = NodeKind.SymLink;
            else if (Type == RedoxFsFormat.NodeModeFile)
                N.Kind = NodeKind.File;
            else
            {
                // Sockets and unknown node types cannot be represented; expose as regular files
                // with no data only if they actually have a name; mark the volume incomplete.
                IsComplete = false;
                N.Kind = NodeKind.File;
                N.Size = 0;
            }
            uint Flags = RedoxFsFormat.ReadLe32(Raw, 70);
            N.Inline = (Flags & RedoxFsFormat.NodeFlagInlineData) != 0;
            if ((N.Kind == NodeKind.File || N.Kind == NodeKind.SymLink) && N.Inline)
            {
                int Len = (int)Math.Min(N.Size, (ulong)RedoxFsFormat.NodeInlineDataSize);
                N.InlineData = new byte[Len];
                Buffer.BlockCopy(Raw, RedoxFsFormat.NodeHeaderSize, N.InlineData, 0, Len);
                if (N.Size > (ulong)RedoxFsFormat.NodeInlineDataSize)
                    IsComplete = false;
            }
            else if (N.Kind == NodeKind.File || N.Kind == NodeKind.SymLink)
            {
                N.NodeRaw = Raw;
            }
            return N;
        }

        private void LoadDirectory(Node Dir, int Depth)
        {
            if (Depth > 64)
            {
                IsComplete = false;
                return;
            }
            if (!LoadingDirs.Add(Dir.TreeId))
            {
                IsComplete = false;
                return;
            }
            try
            {
                byte[] Raw = ReadNodeRaw(Dir.TreeId);
                if (Raw == null)
                {
                    IsComplete = false;
                    return;
                }
                if (Dir.Size == 0)
                    return;
                RedoxFsFormat.BlockPtr Marker = RedoxFsFormat.ReadPtr(Raw, RedoxFsFormat.NodeTableL0Offset);
                if (Marker.IsNull)
                    return;
                if (!Marker.IsMarker)
                {
                    IsComplete = false;
                    return;
                }
                int HLevels = Marker.MarkerLevel;
                RedoxFsFormat.BlockPtr RootPtr = RedoxFsFormat.ReadPtr(Raw, RedoxFsFormat.NodeTableL0Offset + 16);
                if (RootPtr.IsNull)
                {
                    IsComplete = false;
                    return;
                }
                var Entries = new List<DirEntry>();
                if (HLevels == 0)
                {
                    if (!TryReadDirList(RootPtr, Entries))
                        IsComplete = false;
                }
                else
                {
                    var Seen = new HashSet<ulong>();
                    if (!TryReadHTree(RootPtr, HLevels, Entries, Seen, 0))
                        IsComplete = false;
                }
                foreach (DirEntry E in Entries)
                {
                    if ((E.TreeId == 0) || (E.NameBytes == null) || (E.NameBytes.Length == 0))
                        continue;
                    string ChildPath = String.IsNullOrEmpty(Dir.Path) ? E.Name : Dir.Path + "/" + E.Name;
                    byte[] ChildRaw = ReadNodeRaw(E.TreeId);
                    if (ChildRaw == null)
                    {
                        IsComplete = false;
                        continue;
                    }
                    Node Child = ParseNode(E.TreeId, ChildRaw, Dir, ChildPath);
                    Child.Name = E.Name;
                    Child.NameBytes = E.NameBytes;
                    if (Dir.ByName.ContainsKey(E.Name))
                    {
                        IsComplete = false;
                        continue;
                    }
                    Dir.ByName[E.Name] = Child;
                    Dir.Children.Add(Child);
                    if (Child.Kind == NodeKind.Directory)
                        LoadDirectory(Child, Depth + 1);
                    else if (Child.Kind == NodeKind.SymLink)
                        Child.LinkTarget = ReadSymlinkTarget(Child, false);
                }
            }
            finally
            {
                LoadingDirs.Remove(Dir.TreeId);
            }
        }

        private bool TryReadHTree(RedoxFsFormat.BlockPtr Ptr, int Levels, List<DirEntry> Entries,
            HashSet<ulong> Seen, int Depth)
        {
            if ((Levels <= 0) || (Depth > 16))
                return false;
            if (Ptr.Index == 0 || !Seen.Add(Ptr.Index))
                return false;
            if (!TryReadPtrBlock(Ptr, out byte[] Block))
                return false;
            bool Ok = true;
            for (int I = 0; I < RedoxFsFormat.HTreeIndexEntries; I++)
            {
                int Off = I * 20;
                RedoxFsFormat.BlockPtr ChildPtr = RedoxFsFormat.ReadPtr(Block, Off + 4);
                if (ChildPtr.IsNull)
                    continue;
                if (Levels == 1)
                {
                    if (!TryReadDirList(ChildPtr, Entries))
                        Ok = false;
                }
                else
                {
                    if (!TryReadHTree(ChildPtr, Levels - 1, Entries, Seen, Depth + 1))
                        Ok = false;
                }
            }
            return Ok;
        }

        private bool TryReadDirList(RedoxFsFormat.BlockPtr Ptr, List<DirEntry> Entries)
        {
            if (!TryReadPtrBlock(Ptr, out byte[] Block))
                return false;
            int Count = RedoxFsFormat.ReadLe16(Block, 4092);
            int ByteLen = RedoxFsFormat.ReadLe16(Block, 4094);
            if (ByteLen > 4092)
                return false;
            int Pos = 0;
            bool Ok = true;
            for (int I = 0; I < Count; I++)
            {
                if (Pos + 5 > ByteLen || Pos + 5 > 4092)
                {
                    Ok = false;
                    break;
                }
                uint NodeId = RedoxFsFormat.ReadLe32(Block, Pos);
                int NameLen = Block[Pos + 4];
                if ((NameLen < 1) || (NameLen > RedoxFsFormat.DirEntryMaxLength) ||
                    (Pos + 5 + NameLen > ByteLen) || (Pos + 5 + NameLen > 4092))
                {
                    Ok = false;
                    break;
                }
                byte[] NameBytes = new byte[NameLen];
                Buffer.BlockCopy(Block, Pos + 5, NameBytes, 0, NameLen);
                string Name;
                try
                {
                    Name = Encoding.UTF8.GetString(NameBytes);
                }
                catch
                {
                    Ok = false;
                    Name = Encoding.UTF8.GetString(NameBytes);
                }
                Entries.Add(new DirEntry { TreeId = NodeId, NameBytes = NameBytes, Name = Name });
                Pos += 5 + NameLen;
            }
            return Ok;
        }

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
                if (!Cur.ByName.TryGetValue(Part, out Node Next))
                    return null;
                Cur = Next;
            }
            return Cur;
        }

        private RedoxFsFormat.BlockPtr GetRecordPtr(byte[] NodeRaw, ulong RecordIndex)
        {
            if (RecordIndex < 128)
                return RedoxFsFormat.ReadPtr(NodeRaw, RedoxFsFormat.NodeTableL0Offset + checked((int)RecordIndex * 16));
            ulong Rem = RecordIndex - 128;
            // Level 1: 64 tables x 256 pointers.
            if (Rem < 64UL * 256)
            {
                int I1 = (int)(Rem >> 8);
                int I0 = (int)(Rem & 255);
                var TablePtr = RedoxFsFormat.ReadPtr(NodeRaw, RedoxFsFormat.NodeTableL1Offset + I1 * 16);
                if (!TryReadPtrBlock(TablePtr, out byte[] Table))
                    return RedoxFsFormat.NullPtr;
                return RedoxFsFormat.ReadPtr(Table, I0 * 16);
            }
            Rem -= 64UL * 256;
            // Level 2: 32 outer pointers -> 256 L1 tables -> 256 records.
            const ulong L2Cap = 256UL * 256UL;
            if (Rem < 32UL * L2Cap)
            {
                int I2 = (int)(Rem / L2Cap);
                ulong R = Rem % L2Cap;
                int I1 = (int)(R >> 8);
                int I0 = (int)(R & 255);
                var P = RedoxFsFormat.ReadPtr(NodeRaw, RedoxFsFormat.NodeTableL2Offset + I2 * 16);
                if (!TryReadPtrBlock(P, out byte[] T2))
                    return RedoxFsFormat.NullPtr;
                P = RedoxFsFormat.ReadPtr(T2, I1 * 16);
                if (!TryReadPtrBlock(P, out byte[] T1))
                    return RedoxFsFormat.NullPtr;
                return RedoxFsFormat.ReadPtr(T1, I0 * 16);
            }
            Rem -= 32UL * L2Cap;
            // Level 3: 16 outer pointers -> 256 L2 tables -> 256 L1 tables -> records.
            const ulong L3Cap = 256UL * L2Cap;
            if (Rem < 16UL * L3Cap)
            {
                int I3 = (int)(Rem / L3Cap);
                ulong R = Rem % L3Cap;
                int I2 = (int)(R / L2Cap);
                R %= L2Cap;
                int I1 = (int)(R >> 8);
                int I0 = (int)(R & 255);
                var P = RedoxFsFormat.ReadPtr(NodeRaw, RedoxFsFormat.NodeTableL3Offset + I3 * 16);
                if (!TryReadPtrBlock(P, out byte[] T3))
                    return RedoxFsFormat.NullPtr;
                P = RedoxFsFormat.ReadPtr(T3, I2 * 16);
                if (!TryReadPtrBlock(P, out byte[] T2))
                    return RedoxFsFormat.NullPtr;
                P = RedoxFsFormat.ReadPtr(T2, I1 * 16);
                if (!TryReadPtrBlock(P, out byte[] T1))
                    return RedoxFsFormat.NullPtr;
                return RedoxFsFormat.ReadPtr(T1, I0 * 16);
            }
            Rem -= 16UL * L3Cap;
            // Level 4: 8 outer pointers -> 256 L3 -> 256 L2 -> 256 L1 -> records.
            const ulong L4Cap = 256UL * L3Cap;
            if (Rem < 8UL * L4Cap)
            {
                int I4 = (int)(Rem / L4Cap);
                ulong R = Rem % L4Cap;
                int I3 = (int)(R / L3Cap);
                R %= L3Cap;
                int I2 = (int)(R / L2Cap);
                R %= L2Cap;
                int I1 = (int)(R >> 8);
                int I0 = (int)(R & 255);
                var P = RedoxFsFormat.ReadPtr(NodeRaw, RedoxFsFormat.NodeTableL4Offset + I4 * 16);
                if (!TryReadPtrBlock(P, out byte[] T4))
                    return RedoxFsFormat.NullPtr;
                P = RedoxFsFormat.ReadPtr(T4, I3 * 16);
                if (!TryReadPtrBlock(P, out byte[] T3))
                    return RedoxFsFormat.NullPtr;
                P = RedoxFsFormat.ReadPtr(T3, I2 * 16);
                if (!TryReadPtrBlock(P, out byte[] T2))
                    return RedoxFsFormat.NullPtr;
                P = RedoxFsFormat.ReadPtr(T2, I1 * 16);
                if (!TryReadPtrBlock(P, out byte[] T1))
                    return RedoxFsFormat.NullPtr;
                return RedoxFsFormat.ReadPtr(T1, I0 * 16);
            }
            return RedoxFsFormat.NullPtr;
        }

        private byte[] ReadContentBytes(Node Node)
        {
            if (Node.Kind != NodeKind.File && Node.Kind != NodeKind.SymLink)
                return null;
            if (Node.Size > Int32.MaxValue)
            {
                IsComplete = false;
                return Array.Empty<byte>();
            }
            int Size = (int)Node.Size;
            if (Node.Inline)
            {
                if (Node.InlineData == null)
                    return Array.Empty<byte>();
                if (Node.InlineData.Length >= Size)
                {
                    byte[] R = new byte[Size];
                    Buffer.BlockCopy(Node.InlineData, 0, R, 0, Size);
                    return R;
                }
                IsComplete = false;
                return (byte[])Node.InlineData.Clone();
            }
            byte[] Raw = Node.NodeRaw ?? ReadNodeRaw(Node.TreeId);
            if (Raw == null)
            {
                IsComplete = false;
                return Array.Empty<byte>();
            }
            int RecordLevel = (int)RedoxFsFormat.ReadLe32(Raw, 66);
            if (RecordLevel < 0 || RecordLevel > 10)
            {
                IsComplete = false;
                return Array.Empty<byte>();
            }
            long RecordSizeL = (long)RedoxFsFormat.BlockSize << RecordLevel;
            if (RecordSizeL <= 0 || RecordSizeL > Int32.MaxValue)
            {
                IsComplete = false;
                return Array.Empty<byte>();
            }
            int RecordSize = (int)RecordSizeL;
            byte[] Result = new byte[Size];
            int Written = 0;
            ulong RecordCount = ((ulong)Size + (ulong)RecordSize - 1) / (ulong)RecordSize;
            for (ulong RecIdx = 0; RecIdx < RecordCount && Written < Size; RecIdx++)
            {
                RedoxFsFormat.BlockPtr Ptr = GetRecordPtr(Raw, RecIdx);
                int Need = Math.Min(RecordSize, Size - Written);
                byte[] RecordBytes = null;
                if (Ptr.IsNull)
                {
                    RecordBytes = new byte[RecordSize];
                }
                else
                {
                    int Level = Ptr.Level;
                    if (Level < 0 || Level > 16)
                    {
                        IsComplete = false;
                        break;
                    }
                    int BlockCount = 1 << Level;
                    int ActualBytes = checked(RedoxFsFormat.BlockSize << Level);
                    if (!TryGetBlock(Ptr.Index, BlockCount, out byte[] RawRecord))
                    {
                        IsComplete = false;
                        break;
                    }
                    if (RedoxFsFormat.SeaHash(RawRecord) != Ptr.Hash)
                    {
                        IsComplete = false;
                        break;
                    }
                    if (Ptr.DecompLevel != 0)
                    {
                        if (Ptr.DecompLevel > 10)
                        {
                            IsComplete = false;
                            break;
                        }
                        int DecompressedSize = checked(RedoxFsFormat.BlockSize << Ptr.DecompLevel);
                        byte[] Decomp = new byte[DecompressedSize];
                        if (RawRecord.Length < 2)
                        {
                            IsComplete = false;
                            break;
                        }
                        int CompLen = RawRecord[0] | (RawRecord[1] << 8);
                        if ((CompLen <= 0) || (2 + CompLen > RawRecord.Length))
                        {
                            IsComplete = false;
                            break;
                        }
                        if (!RedoxFsFormat.Lz4Decompress(RawRecord, 2, CompLen, Decomp))
                        {
                            IsComplete = false;
                            break;
                        }
                        RecordBytes = Decomp;
                    }
                    else
                    {
                        RecordBytes = RawRecord;
                    }
                    if (RecordBytes.Length < RecordSize)
                    {
                        byte[] Padded = new byte[RecordSize];
                        Buffer.BlockCopy(RecordBytes, 0, Padded, 0, RecordBytes.Length);
                        RecordBytes = Padded;
                    }
                    else if (RecordBytes.Length > RecordSize)
                    {
                        byte[] Trim = new byte[RecordSize];
                        Buffer.BlockCopy(RecordBytes, 0, Trim, 0, RecordSize);
                        RecordBytes = Trim;
                    }
                }
                Buffer.BlockCopy(RecordBytes, 0, Result, Written, Need);
                Written += Need;
            }
            if (Written != Size)
            {
                IsComplete = false;
                if (Written == 0)
                    return Array.Empty<byte>();
                Array.Resize(ref Result, Written);
            }
            return Result;
        }

        private string ReadSymlinkTarget(Node Node, bool MarkIncomplete)
        {
            byte[] Bytes = ReadContentBytes(Node);
            if (Bytes == null)
                return "";
            try
            {
                return Encoding.UTF8.GetString(Bytes);
            }
            catch
            {
                if (MarkIncomplete)
                    IsComplete = false;
                return Encoding.UTF8.GetString(Bytes);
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
                FilesystemItemType Type = Child.Kind == NodeKind.Directory
                    ? FilesystemItemType.Directory
                    : Child.Kind == NodeKind.SymLink
                        ? FilesystemItemType.SymLink
                        : FilesystemItemType.File;
                uint Size = Child.Kind == NodeKind.Directory
                    ? 0u
                    : (uint)Math.Min(Child.Size, UInt32.MaxValue);
                var Entry = new FilesystemEntry(Type, Child.Path, Child.User, Child.Group,
                    Child.Mode, Size)
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    InodeId = Child.TreeId,
                    LinkCount = Child.Links == 0 ? 1u : Child.Links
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
            return ReadContentBytes(Node);
        }

        public string ReadLink(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.SymLink))
                return null;
            if (Node.LinkTarget == null)
                Node.LinkTarget = ReadSymlinkTarget(Node, true);
            return Node.LinkTarget;
        }

        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root.User;
            Group = Root.Group;
            Mode = Root.Mode;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || (Dir.Kind != NodeKind.Directory))
                return null;
            return "redoxfs:" + Dir.TreeId;
        }
    }
}
