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
    /// Builds a fresh RedoxFS (version 8) volume. Uses 4096-byte blocks,
    /// a header ring, the four-level global object tree, H-tree directories
    /// (DirList leaves and HTreeNode index blocks), inline and record-based
    /// files/symlinks, uncompressed records, Unix metadata, hardlinks and a
    /// clean allocation log with a free range. Bootloader/reserved prefix
    /// support is reader-side; the writer starts the filesystem at block 0.
    /// </summary>
    public sealed class RedoxFsWriter : Writer
    {
        private enum WKind
        {
            File,
            Directory,
            SymLink
        }

        private sealed class WNode
        {
            public bool IsRoot;
            public bool IsAlias;
            public WNode AliasTarget;
            public string Name = "";
            public byte[] NameBytes = Array.Empty<byte>();
            public WNode Parent;
            public WKind Kind;
            public uint Uid;
            public uint Gid;
            public uint Perm;
            public uint TreeId;
            public uint Links;
            public DateTime Ctime;
            public DateTime Mtime;
            public DateTime Atime;
            public byte[] Data = Array.Empty<byte>();
            public byte[] TargetBytes = Array.Empty<byte>();
            public ulong Size;
            public bool Inline;
            public int RecordLevel;
            public byte[] InlineBytes = Array.Empty<byte>();
            public readonly List<RedoxFsFormat.BlockPtr> RecordPtrs = new List<RedoxFsFormat.BlockPtr>();
            public readonly Dictionary<int, RedoxFsFormat.BlockPtr> Level1Tables = new Dictionary<int, RedoxFsFormat.BlockPtr>();
            public readonly List<WNode> Children = new List<WNode>();
            // Directory storage.
            public int DirLevels;
            public int DirStorageBlocks;
            public RedoxFsFormat.BlockPtr DirRootPtr;
            // Node block.
            public ulong NodeBlocks = 1;
            public int NodeBlock;
            public RedoxFsFormat.BlockPtr NodePtr;
            public ulong RecordContentBlocks;

            public WNode Effective => AliasTarget ?? this;
        }

        private sealed class DirEntryData
        {
            public uint TreeId;
            public byte[] NameBytes;
            public uint Hash;
            public byte[] Serialized;
        }

        private sealed class TreeGroup
        {
            public int I1;
            public List<WNode> Nodes = new List<WNode>();
            public int Block;
            public RedoxFsFormat.BlockPtr Ptr;
            public bool Full;
        }

        private sealed class HChild
        {
            public RedoxFsFormat.BlockPtr Ptr;
            public uint MaxHash;
        }

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private const string Prefix = "redoxfs";
        private const int FixedL3Block = 257;
        private const int FixedAllocBlock = 258;
        private const int FixedRootBlock = 259;
        private const int FixedL2Block = 260;
        private const int FixedL1Block = 261;

        private long ExplicitBlocks;
        private bool HasExplicitBlocks;
        private string UuidOption = "";
        private WNode Root;
        private readonly List<WNode> CanonicalNodes = new List<WNode>();
        private readonly Dictionary<uint, WNode> NodesByTreeId = new Dictionary<uint, WNode>();
        private readonly Dictionary<ulong, WNode> Hardlinks = new Dictionary<ulong, WNode>();
        private readonly Dictionary<int, byte[]> Blocks = new Dictionary<int, byte[]>();
        private readonly Dictionary<int, byte[]> TreeBlocks = new Dictionary<int, byte[]>();
        private int NextFreeBlock = 262;

        // ---------------------------------------------------------------- options
        private static DateTime PickTime(FilesystemItem Item)
        {
            DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            if ((Item.Modified != DateTime.MinValue) && (Item.Modified > Epoch))
                return Item.Modified;
            if ((Item.Created != DateTime.MinValue) && (Item.Created > Epoch))
                return Item.Created;
            return Item.Modified != DateTime.MinValue ? Item.Modified : DateTime.MinValue;
        }

        private static bool IsValidName(byte[] Name)
        {
            if ((Name == null) || (Name.Length == 0) || (Name.Length > RedoxFsFormat.DirEntryMaxLength))
                return false;
            if ((Name.Length == 1) && (Name[0] == (byte)'.'))
                return false;
            if ((Name.Length == 2) && (Name[0] == (byte)'.') && (Name[1] == (byte)'.'))
                return false;
            foreach (byte B in Name)
            {
                if ((B == 0) || (B == (byte)'/') || (B == (byte)':'))
                    return false;
            }
            return true;
        }

        private void ParseOptions(LinuxFilesystem Fs)
        {
            HasExplicitBlocks = false;
            ExplicitBlocks = 0;
            string BlocksOpt = Fs.GetFilesystemOption(Prefix, "blocks", "0");
            if (!String.IsNullOrWhiteSpace(BlocksOpt))
            {
                if (!Int64.TryParse(BlocksOpt.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out ExplicitBlocks) || (ExplicitBlocks < 0))
                    throw new InvalidOperationException("RedoxFS: invalid blocks option");
                HasExplicitBlocks = ExplicitBlocks > 0;
            }
            UuidOption = Fs.GetFilesystemOption(Prefix, "uuid", "") ?? "";
            if (!String.IsNullOrWhiteSpace(UuidOption))
                ParseUuid(UuidOption.Trim());
        }

        private static byte[] ParseUuid(string Text)
        {
            string Hex = Text.Replace("-", "").Trim();
            if (Hex.Length != 32)
                throw new InvalidOperationException("RedoxFS: uuid must contain 32 hexadecimal digits");
            byte[] Result = new byte[16];
            for (int I = 0; I < 16; I++)
            {
                if (!Byte.TryParse(Hex.Substring(I * 2, 2), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out Result[I]))
                    throw new InvalidOperationException("RedoxFS: invalid uuid");
            }
            return Result;
        }

        // ---------------------------------------------------------------- tree
        private WNode ConvertNode(FilesystemItem Item, WNode Parent, int Depth, HashSet<string> SiblingNames)
        {
            if (Depth > 64)
                throw new InvalidOperationException("RedoxFS: directory tree is too deep");
            WKind Kind;
            byte[] Data = Array.Empty<byte>();
            byte[] Target = Array.Empty<byte>();
            switch (Item.ItemType)
            {
                case FilesystemItemType.Directory:
                    Kind = WKind.Directory;
                    break;
                case FilesystemItemType.File:
                    Kind = WKind.File;
                    Data = ((NyaFs.Filesystem.Universal.Items.File)Item).Content ?? Array.Empty<byte>();
                    break;
                case FilesystemItemType.SymLink:
                    Kind = WKind.SymLink;
                    Target = RedoxFsFormat.EncodeUtf8(((NyaFs.Filesystem.Universal.Items.SymLink)Item).Target ?? "");
                    if ((Target.Length == 0) || (Target.Length > 512 * 1024))
                        throw new InvalidOperationException("RedoxFS: invalid or too long symlink target");
                    break;
                default:
                    throw new InvalidOperationException("RedoxFS: unsupported item type " + Item.ItemType);
            }

            string Name = Item.ShortFilename ?? "";
            byte[] NameBytes = RedoxFsFormat.EncodeUtf8(Name);
            if (!IsValidName(NameBytes))
                throw new InvalidOperationException("RedoxFS: invalid filename '" + Name + "'");
            string Key = Encoding.UTF8.GetString(NameBytes);
            if (!SiblingNames.Add(Key))
                throw new InvalidOperationException("RedoxFS: duplicate filename '" + Name + "'");

            DateTime Time = PickTime(Item);
            var Node = new WNode
            {
                Name = Name,
                NameBytes = NameBytes,
                Parent = Parent,
                Kind = Kind,
                Uid = Item.User,
                Gid = Item.Group,
                Perm = Item.Mode & RedoxFsFormat.NodePermMask,
                Ctime = Time,
                Mtime = Time,
                Atime = Time,
                Data = Data,
                TargetBytes = Target,
                Size = Kind == WKind.File ? (ulong)Data.Length : (ulong)Target.Length
            };

            if ((Kind == WKind.File) && Item.HardlinkId.HasValue)
            {
                if (Hardlinks.TryGetValue(Item.HardlinkId.Value, out WNode Existing))
                {
                    Node.IsAlias = true;
                    Node.AliasTarget = Existing;
                    Node.Data = Array.Empty<byte>();
                    Node.Size = Existing.Size;
                    return Node;
                }
                Hardlinks[Item.HardlinkId.Value] = Node;
            }

            if (Kind == WKind.Directory)
            {
                var Dir = (NyaFs.Filesystem.Universal.Items.Dir)Item;
                var ChildNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (FilesystemItem ChildItem in Dir.Items)
                {
                    WNode Child = ConvertNode(ChildItem, Node, Depth + 1, ChildNames);
                    Node.Children.Add(Child);
                }
            }
            CanonicalNodes.Add(Node);
            return Node;
        }

        private void BuildTree(LinuxFilesystem Fs)
        {
            Root = new WNode
            {
                IsRoot = true,
                Kind = WKind.Directory,
                Uid = Fs.Fs.Root.User,
                Gid = Fs.Fs.Root.Group,
                Perm = Fs.Fs.Root.Mode & RedoxFsFormat.NodePermMask,
                Ctime = PickTime(Fs.Fs.Root),
                Mtime = PickTime(Fs.Fs.Root),
                Atime = PickTime(Fs.Fs.Root)
            };
            Root.NodeBlocks = 1;
            CanonicalNodes.Add(Root);
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (FilesystemItem Item in Fs.Fs.Root.Items)
            {
                WNode Child = ConvertNode(Item, Root, 0, Names);
                Root.Children.Add(Child);
            }
        }

        private uint NextTreeId(int Group, int IndexInGroup)
        {
            return ((uint)Group << 8) | (uint)IndexInGroup;
        }

        private void AssignTreeIds()
        {
            int Group = 0;
            int Slot = 2; // id 1 belongs to root; slot 0 of group 0 is reserved
            Root.TreeId = 1;
            NodesByTreeId[1] = Root;
            foreach (WNode Node in CanonicalNodes)
            {
                if (Node.IsRoot)
                    continue;
                while (true)
                {
                    if (Group == 0)
                    {
                        if (Slot <= 253)
                        {
                            Node.TreeId = NextTreeId(0, Slot++);
                            break;
                        }
                        Group = 1;
                        Slot = 0;
                    }
                    else
                    {
                        if (Slot <= 253)
                        {
                            Node.TreeId = NextTreeId(Group, Slot++);
                            break;
                        }
                        Group++;
                        Slot = 0;
                        if (Group > RedoxFsFormat.MaxTreeI1)
                            throw new InvalidOperationException("RedoxFS: too many objects for the object tree");
                    }
                }
                if (NodesByTreeId.ContainsKey(Node.TreeId))
                    throw new InvalidOperationException("RedoxFS: duplicate tree id");
                NodesByTreeId[Node.TreeId] = Node;
            }
        }

        private void CountLinks()
        {
            Root.Links = 1;
            foreach (WNode Node in CanonicalNodes)
            {
                if (!Node.IsRoot)
                    Node.Links = 0;
            }
            foreach (WNode Dir in CanonicalNodes)
            {
                if (Dir.Kind != WKind.Directory)
                    continue;
                foreach (WNode Child in Dir.Children)
                    Child.Effective.Links++;
            }
            foreach (WNode Node in CanonicalNodes)
            {
                if (!Node.IsRoot && Node.Links == 0)
                    Node.Links = 1;
            }
        }

        // ---------------------------------------------------------------- blocks
        private int AllocBlock() => NextFreeBlock++;
        private int AllocBlocks(int Count)
        {
            int Start = NextFreeBlock;
            NextFreeBlock += Count;
            return Start;
        }

        private void PutBlocks(int StartBlock, byte[] Data)
        {
            int BlockCount = (Data.Length + RedoxFsFormat.BlockSize - 1) / RedoxFsFormat.BlockSize;
            for (int I = 0; I < BlockCount; I++)
            {
                byte[] Raw = new byte[RedoxFsFormat.BlockSize];
                int Off = I * RedoxFsFormat.BlockSize;
                int Len = Math.Min(RedoxFsFormat.BlockSize, Data.Length - Off);
                if (Len > 0)
                    Buffer.BlockCopy(Data, Off, Raw, 0, Len);
                Blocks[StartBlock + I] = Raw;
            }
        }

        private static void SetFullFlag(byte[] Raw, int Index)
        {
            if (Index < 128)
            {
                Raw[4064 + (Index / 8)] |= (byte)(1 << (Index % 8));
            }
            else
            {
                int I = Index - 128;
                Raw[4080 + (I / 8)] |= (byte)(1 << (I % 8));
            }
        }

        private static bool AllFull(byte[] Raw)
        {
            // full_flags is [u128; 2] in little-endian layout: 254 used bits,
            // indices 0..127 in bytes 4064..4079 and 128..253 in bytes 4080..4095.
            for (int I = 0; I < 16; I++)
                if (Raw[4064 + I] != 0xFF)
                    return false;
            for (int I = 0; I < 15; I++)
                if (Raw[4080 + I] != 0xFF)
                    return false;
            // bits 248..253 are low 6 bits of byte 4095 (bits 254..255 unused).
            if ((Raw[4095] & 0x3F) != 0x3F)
                return false;
            return true;
        }

        private static byte[] BuildDirList(List<DirEntryData> Entries)
        {
            byte[] Raw = new byte[RedoxFsFormat.BlockSize];
            int Pos = 0;
            foreach (DirEntryData E in Entries)
            {
                if (Pos + E.Serialized.Length > 4092)
                    throw new InvalidOperationException("RedoxFS: DirList overflow");
                Buffer.BlockCopy(E.Serialized, 0, Raw, Pos, E.Serialized.Length);
                Pos += E.Serialized.Length;
            }
            RedoxFsFormat.WriteLe16(Raw, 4092, (uint)Entries.Count);
            RedoxFsFormat.WriteLe16(Raw, 4094, (uint)Pos);
            return Raw;
        }

        private static byte[] BuildHTreeNode(List<HChild> Children)
        {
            if (Children.Count > RedoxFsFormat.HTreeIndexEntries)
                throw new InvalidOperationException("RedoxFS: HTreeNode overflow");
            byte[] Raw = new byte[RedoxFsFormat.BlockSize];
            // Unused HTreePtr entries are HTreePtr::default(): hash = u32::MAX, null pointer.
            for (int I = 0; I < RedoxFsFormat.HTreeIndexEntries; I++)
                RedoxFsFormat.WriteLe32(Raw, I * 20, UInt32.MaxValue);
            int Index = 0;
            foreach (HChild Child in Children.OrderBy(C => C.MaxHash))
            {
                int Off = Index * 20;
                RedoxFsFormat.WriteLe32(Raw, Off, Child.MaxHash);
                RedoxFsFormat.WritePtr(Raw, Off + 4, Child.Ptr);
                Index++;
            }
            return Raw;
        }

        private byte[] BuildDirListBlock(List<DirEntryData> Entries, out RedoxFsFormat.BlockPtr Ptr)
        {
            byte[] Raw = BuildDirList(Entries);
            int Block = AllocBlock();
            PutBlocks(Block, Raw);
            Ptr = RedoxFsFormat.MakePtr((ulong)Block, RedoxFsFormat.SeaHash(Raw));
            return Raw;
        }

        private byte[] BuildHTreeNodeBlock(List<HChild> Children, out RedoxFsFormat.BlockPtr Ptr)
        {
            byte[] Raw = BuildHTreeNode(Children);
            int Block = AllocBlock();
            PutBlocks(Block, Raw);
            Ptr = RedoxFsFormat.MakePtr((ulong)Block, RedoxFsFormat.SeaHash(Raw));
            return Raw;
        }

        private void BuildDirectoryStorage(WNode Dir)
        {
            if (Dir.Children.Count == 0)
            {
                Dir.DirLevels = 0;
                Dir.DirStorageBlocks = 0;
                Dir.DirRootPtr = RedoxFsFormat.NullPtr;
                return;
            }
            var Entries = new List<DirEntryData>();
            int TotalBytes = 0;
            foreach (WNode Child in Dir.Children)
            {
                WNode Target = Child.Effective;
                byte[] Name = Child.NameBytes;
                byte[] Serialized = new byte[5 + Name.Length];
                RedoxFsFormat.WriteLe32(Serialized, 0, Target.TreeId);
                Serialized[4] = (byte)Name.Length;
                Buffer.BlockCopy(Name, 0, Serialized, 5, Name.Length);
                Entries.Add(new DirEntryData
                {
                    TreeId = Target.TreeId,
                    NameBytes = Name,
                    Hash = RedoxFsFormat.HTreeHash(Name),
                    Serialized = Serialized
                });
                TotalBytes += Serialized.Length;
            }

            if (TotalBytes <= 4092)
            {
                BuildDirListBlock(Entries, out RedoxFsFormat.BlockPtr LeafPtr);
                Dir.DirLevels = 0;
                Dir.DirStorageBlocks = 1;
                Dir.DirRootPtr = LeafPtr;
                return;
            }

            // Sort by name hash for H-tree leaves and partition into leaves of <=4092 bytes.
            var Sorted = Entries.OrderBy(E => E.Hash).ThenBy(E => E.NameBytes, ByteArrayComparer.Instance).ToList();
            var Leaves = new List<HChild>();
            int LeafBlocks = 0;
            int Pos = 0;
            while (Pos < Sorted.Count)
            {
                var LeafEntries = new List<DirEntryData>();
                int Bytes = 0;
                while (Pos < Sorted.Count)
                {
                    DirEntryData E = Sorted[Pos];
                    if ((LeafEntries.Count > 0) && (Bytes + E.Serialized.Length > 4092))
                        break;
                    LeafEntries.Add(E);
                    Bytes += E.Serialized.Length;
                    Pos++;
                }
                if (LeafEntries.Count == 0)
                    throw new InvalidOperationException("RedoxFS: directory entry does not fit a DirList");
                BuildDirListBlock(LeafEntries, out RedoxFsFormat.BlockPtr LeafPtr);
                LeafBlocks++;
                Leaves.Add(new HChild { Ptr = LeafPtr, MaxHash = LeafEntries[LeafEntries.Count - 1].Hash });
            }
            Leaves = Leaves.OrderBy(C => C.MaxHash).ToList();

            var Current = Leaves;
            int HTreeNodes = 0;
            int Levels = 0;
            while (Current.Count > RedoxFsFormat.HTreeIndexEntries)
            {
                int ParentCount = (Current.Count + RedoxFsFormat.HTreeIndexEntries - 1) / RedoxFsFormat.HTreeIndexEntries;
                int BaseSize = Current.Count / ParentCount;
                int Rem = Current.Count % ParentCount;
                var Next = new List<HChild>();
                int Off = 0;
                for (int P = 0; P < ParentCount; P++)
                {
                    int Size = BaseSize + (P < Rem ? 1 : 0);
                    var Group = new List<HChild>();
                    for (int J = 0; J < Size; J++)
                        Group.Add(Current[Off + J]);
                    Off += Size;
                    Group = Group.OrderBy(C => C.MaxHash).ToList();
                    BuildHTreeNodeBlock(Group, out RedoxFsFormat.BlockPtr ParentPtr);
                    HTreeNodes++;
                    Next.Add(new HChild { Ptr = ParentPtr, MaxHash = Group[Group.Count - 1].MaxHash });
                }
                Levels++;
                Current = Next.OrderBy(C => C.MaxHash).ToList();
            }
            BuildHTreeNodeBlock(Current, out RedoxFsFormat.BlockPtr RootPtr);
            HTreeNodes++;
            Levels++;
            Dir.DirLevels = Levels;
            Dir.DirStorageBlocks = LeafBlocks + HTreeNodes;
            Dir.DirRootPtr = RootPtr;
        }

        private sealed class ByteArrayComparer : IComparer<byte[]>
        {
            public static readonly ByteArrayComparer Instance = new ByteArrayComparer();
            public int Compare(byte[] X, byte[] Y)
            {
                if (ReferenceEquals(X, Y)) return 0;
                if (X == null) return -1;
                if (Y == null) return 1;
                int Len = Math.Min(X.Length, Y.Length);
                for (int I = 0; I < Len; I++)
                {
                    if (X[I] != Y[I])
                        return X[I].CompareTo(Y[I]);
                }
                return X.Length.CompareTo(Y.Length);
            }
        }

        private void BuildContentStorage(WNode Node)
        {
            if (Node.Kind == WKind.Directory)
                return;
            byte[] Content = Node.Kind == WKind.File ? Node.Data : Node.TargetBytes;
            Node.Size = (ulong)Content.Length;
            Node.RecordLevel = Node.Kind == WKind.File ? RedoxFsFormat.RecordLevel : 0;
            if (Content.Length < RedoxFsFormat.NodeInlineDataSize)
            {
                Node.Inline = true;
                Node.InlineBytes = Content;
                Node.NodeBlocks = 1;
                Node.RecordContentBlocks = 0;
                return;
            }
            Node.Inline = false;
            int RecordSize = RedoxFsFormat.BlockSize << Node.RecordLevel;
            int RecordCount = (Content.Length + RecordSize - 1) / RecordSize;
            if (RecordCount > 128 + 64 * 256)
                throw new InvalidOperationException("RedoxFS: file is too large for the writer");
            ulong ContentBlocks = 0;
            var RecordPtrs = new List<RedoxFsFormat.BlockPtr>();
            for (int I = 0; I < RecordCount; I++)
            {
                int Off = I * RecordSize;
                int Len = Math.Min(RecordSize, Content.Length - Off);
                int Level = RedoxFsFormat.LevelForBytes(Len);
                int BlockCount = 1 << Level;
                int ByteLen = RedoxFsFormat.BlockSize << Level;
                byte[] Raw = new byte[ByteLen];
                Buffer.BlockCopy(Content, Off, Raw, 0, Len);
                int Start = AllocBlocks(BlockCount);
                PutBlocks(Start, Raw);
                var Ptr = RedoxFsFormat.MakePtr((ulong)Start, RedoxFsFormat.SeaHash(Raw), Level);
                RecordPtrs.Add(Ptr);
                ContentBlocks += (ulong)BlockCount;
            }
            // Build BlockList level-1 tables for records 128+.
            if (RecordCount > 128)
            {
                int LastI1 = (RecordCount - 1 - 128) / 256;
                for (int I1 = 0; I1 <= LastI1; I1++)
                {
                    byte[] Table = new byte[RedoxFsFormat.BlockSize];
                    int FirstRec = 128 + I1 * 256;
                    int LastRec = Math.Min(RecordCount, FirstRec + 256);
                    for (int Rec = FirstRec; Rec < LastRec; Rec++)
                    {
                        int I0 = Rec - FirstRec;
                        RedoxFsFormat.WritePtr(Table, I0 * 16, RecordPtrs[Rec]);
                    }
                    int Start = AllocBlock();
                    PutBlocks(Start, Table);
                    Node.Level1Tables[I1] = RedoxFsFormat.MakePtr((ulong)Start, RedoxFsFormat.SeaHash(Table));
                    ContentBlocks++;
                }
            }
            Node.RecordPtrs.Clear();
            Node.RecordPtrs.AddRange(RecordPtrs);
            Node.RecordContentBlocks = ContentBlocks;
            Node.NodeBlocks = 1 + ContentBlocks;
        }

        private byte[] BuildNodeRaw(WNode Node)
        {
            byte[] Raw = new byte[RedoxFsFormat.BlockSize];
            uint Type;
            switch (Node.Kind)
            {
                case WKind.Directory: Type = RedoxFsFormat.NodeModeDir; break;
                case WKind.SymLink: Type = RedoxFsFormat.NodeModeSymlink; break;
                default: Type = RedoxFsFormat.NodeModeFile; break;
            }
            RedoxFsFormat.WriteLe16(Raw, 0, Type | (Node.Perm & RedoxFsFormat.NodePermMask));
            RedoxFsFormat.WriteLe32(Raw, 2, Node.Uid);
            RedoxFsFormat.WriteLe32(Raw, 6, Node.Gid);
            RedoxFsFormat.WriteLe32(Raw, 10, Node.Links);
            RedoxFsFormat.WriteLe64(Raw, 14, Node.Size);
            RedoxFsFormat.DateTimeToUnix(Node.Ctime, out ulong Cs, out uint Cn);
            RedoxFsFormat.DateTimeToUnix(Node.Mtime, out ulong Ms, out uint Mn);
            RedoxFsFormat.DateTimeToUnix(Node.Atime, out ulong As, out uint An);
            RedoxFsFormat.WriteLe64(Raw, 22, Node.NodeBlocks);
            RedoxFsFormat.WriteLe64(Raw, 30, Cs);
            RedoxFsFormat.WriteLe32(Raw, 38, Cn);
            RedoxFsFormat.WriteLe64(Raw, 42, Ms);
            RedoxFsFormat.WriteLe32(Raw, 50, Mn);
            RedoxFsFormat.WriteLe64(Raw, 54, As);
            RedoxFsFormat.WriteLe32(Raw, 62, An);
            RedoxFsFormat.WriteLe32(Raw, 66, (uint)Node.RecordLevel);
            uint Flags = 0;
            if (Node.Kind == WKind.Directory)
            {
                if (Node.Children.Count > 0)
                {
                    RedoxFsFormat.WritePtr(Raw, RedoxFsFormat.NodeTableL0Offset, RedoxFsFormat.MakeMarker(Node.DirLevels));
                    RedoxFsFormat.WritePtr(Raw, RedoxFsFormat.NodeTableL0Offset + 16, Node.DirRootPtr);
                }
                Node.Size = (ulong)Node.DirStorageBlocks * RedoxFsFormat.BlockSize;
                Node.NodeBlocks = 1 + (ulong)Node.DirStorageBlocks;
                RedoxFsFormat.WriteLe64(Raw, 14, Node.Size);
                RedoxFsFormat.WriteLe64(Raw, 22, Node.NodeBlocks);
            }
            else if (Node.Inline)
            {
                Flags |= RedoxFsFormat.NodeFlagInlineData;
                if (Node.InlineBytes.Length > 0)
                    Buffer.BlockCopy(Node.InlineBytes, 0, Raw, RedoxFsFormat.NodeHeaderSize, Node.InlineBytes.Length);
            }
            else
            {
                int Direct = Math.Min(Node.RecordPtrs.Count, 128);
                for (int I = 0; I < Direct; I++)
                    RedoxFsFormat.WritePtr(Raw, RedoxFsFormat.NodeTableL0Offset + I * 16, Node.RecordPtrs[I]);
                foreach (var Pair in Node.Level1Tables)
                    RedoxFsFormat.WritePtr(Raw, RedoxFsFormat.NodeTableL1Offset + Pair.Key * 16, Pair.Value);
            }
            RedoxFsFormat.WriteLe32(Raw, 70, Flags);
            return Raw;
        }

        private void BuildNodeBlocks()
        {
            foreach (WNode Node in CanonicalNodes)
            {
                if (Node.IsAlias)
                    continue;
                byte[] Raw;
                if (Node.Kind == WKind.Directory)
                {
                    // Size/blocks must reflect directory storage before writing.
                    Node.Size = (ulong)Node.DirStorageBlocks * RedoxFsFormat.BlockSize;
                    Node.NodeBlocks = 1 + (ulong)Node.DirStorageBlocks;
                }
                Raw = BuildNodeRaw(Node);
                int Block = Node.IsRoot ? FixedRootBlock : AllocBlock();
                Node.NodeBlock = Block;
                PutBlocks(Block, Raw);
                Node.NodePtr = RedoxFsFormat.MakePtr((ulong)Block, RedoxFsFormat.SeaHash(Raw));
            }
        }

        private void BuildTreeBlocks()
        {
            var Groups = new Dictionary<int, TreeGroup>();
            foreach (WNode Node in CanonicalNodes)
            {
                int I1 = (int)((Node.TreeId >> 8) & 0xFF);
                if (!Groups.TryGetValue(I1, out TreeGroup G))
                {
                    G = new TreeGroup { I1 = I1 };
                    Groups[I1] = G;
                }
                G.Nodes.Add(Node);
            }
            var OrderedGroups = Groups.OrderBy(P => P.Key).Select(P => P.Value).ToList();
            foreach (TreeGroup G in OrderedGroups)
            {
                byte[] Raw = new byte[RedoxFsFormat.BlockSize];
                if (G.I1 == 0)
                    SetFullFlag(Raw, 0); // slot 0 of the first group is reserved
                foreach (WNode Node in G.Nodes)
                {
                    int I0 = (int)(Node.TreeId & 0xFF);
                    if (I0 >= 254)
                        throw new InvalidOperationException("RedoxFS: invalid tree slot");
                    RedoxFsFormat.WritePtr(Raw, I0 * 16, Node.NodePtr);
                    SetFullFlag(Raw, I0);
                }
                G.Full = AllFull(Raw);
                int Block = AllocBlock();
                G.Block = Block;
                PutBlocks(Block, Raw);
                G.Ptr = RedoxFsFormat.MakePtr((ulong)Block, RedoxFsFormat.SeaHash(Raw));
            }

            byte[] L1 = new byte[RedoxFsFormat.BlockSize];
            foreach (TreeGroup G in OrderedGroups)
            {
                RedoxFsFormat.WritePtr(L1, G.I1 * 16, G.Ptr);
                if (G.Full)
                    SetFullFlag(L1, G.I1);
            }
            bool L1Full = AllFull(L1);
            PutBlocks(FixedL1Block, L1);
            RedoxFsFormat.BlockPtr L1Ptr = RedoxFsFormat.MakePtr(FixedL1Block, RedoxFsFormat.SeaHash(L1));

            byte[] L2 = new byte[RedoxFsFormat.BlockSize];
            RedoxFsFormat.WritePtr(L2, 0, L1Ptr);
            if (L1Full)
                SetFullFlag(L2, 0);
            bool L2Full = AllFull(L2);
            PutBlocks(FixedL2Block, L2);
            RedoxFsFormat.BlockPtr L2Ptr = RedoxFsFormat.MakePtr(FixedL2Block, RedoxFsFormat.SeaHash(L2));

            byte[] L3 = new byte[RedoxFsFormat.BlockSize];
            RedoxFsFormat.WritePtr(L3, 0, L2Ptr);
            if (L2Full)
                SetFullFlag(L3, 0);
            PutBlocks(FixedL3Block, L3);
            RedoxFsFormat.BlockPtr L3Ptr = RedoxFsFormat.MakePtr(FixedL3Block, RedoxFsFormat.SeaHash(L3));
            RootTreePtr = L3Ptr;
        }

        private RedoxFsFormat.BlockPtr RootTreePtr;

        private byte[] BuildImage(LinuxFilesystem Fs)
        {
            Reset();
            if ((Fs == null) || (Fs.Fs?.Root == null))
                throw new InvalidOperationException("RedoxFS: empty filesystem tree");
            ParseOptions(Fs);
            BuildTree(Fs);
            AssignTreeIds();
            CountLinks();
            foreach (WNode Node in CanonicalNodes)
            {
                if (Node.Kind == WKind.Directory)
                    BuildDirectoryStorage(Node);
            }
            // Recompute links after aliases have been created (already counted above).
            foreach (WNode Node in CanonicalNodes)
            {
                if (Node.Kind != WKind.Directory)
                    BuildContentStorage(Node);
            }
            BuildNodeBlocks();
            BuildTreeBlocks();

            int UsedEnd = NextFreeBlock;
            long TotalBlocks;
            if (Fs.FsSize > 0)
            {
                if ((Fs.FsSize % RedoxFsFormat.BlockSize) != 0)
                    throw new InvalidOperationException("RedoxFS: FsSize must be a multiple of 4096 bytes");
                TotalBlocks = Fs.FsSize / RedoxFsFormat.BlockSize;
            }
            else if (HasExplicitBlocks)
            {
                TotalBlocks = ExplicitBlocks;
            }
            else
            {
                const long Step = 1024; // 4 MiB
                long Need = Math.Max((long)UsedEnd + 1, Step);
                TotalBlocks = ((Need + Step - 1) / Step) * Step;
            }
            if (TotalBlocks <= UsedEnd)
                throw new InvalidOperationException("RedoxFS: filesystem is too small for the tree");
            if (TotalBlocks * RedoxFsFormat.BlockSize > Int32.MaxValue)
                throw new InvalidOperationException("RedoxFS: image exceeds 2 GiB in-memory limit");

            // AllocList: one free range from UsedEnd to the end of the volume.
            byte[] AllocRaw = new byte[RedoxFsFormat.BlockSize];
            long FreeCount = TotalBlocks - UsedEnd;
            RedoxFsFormat.WriteLe64(AllocRaw, 16, (ulong)UsedEnd);
            RedoxFsFormat.WriteLe64Signed(AllocRaw, 24, FreeCount);
            PutBlocks(FixedAllocBlock, AllocRaw);
            RedoxFsFormat.BlockPtr AllocPtr = RedoxFsFormat.MakePtr(FixedAllocBlock, RedoxFsFormat.SeaHash(AllocRaw));

            byte[] Image = new byte[checked((int)(TotalBlocks * RedoxFsFormat.BlockSize))];
            foreach (var Pair in Blocks)
            {
                int Off = Pair.Key * RedoxFsFormat.BlockSize;
                if ((Off < 0) || (Off + RedoxFsFormat.BlockSize > Image.Length))
                    throw new InvalidOperationException("RedoxFS: internal block outside image");
                Buffer.BlockCopy(Pair.Value, 0, Image, Off, RedoxFsFormat.BlockSize);
            }

            byte[] Uuid = String.IsNullOrWhiteSpace(UuidOption)
                ? Guid.NewGuid().ToByteArray()
                : ParseUuid(UuidOption.Trim());

            byte[] MakeHeader(ulong Generation)
            {
                byte[] H = new byte[RedoxFsFormat.BlockSize];
                Buffer.BlockCopy(RedoxFsFormat.Signature, 0, H, 0, 8);
                RedoxFsFormat.WriteLe64(H, 8, RedoxFsFormat.Version);
                Buffer.BlockCopy(Uuid, 0, H, 16, 16);
                RedoxFsFormat.WriteLe64(H, 32, (ulong)TotalBlocks * RedoxFsFormat.BlockSize);
                RedoxFsFormat.WriteLe64(H, 40, Generation);
                RedoxFsFormat.WritePtr(H, 48, RootTreePtr);
                RedoxFsFormat.WritePtr(H, 64, AllocPtr);
                // key_slots remain zero; release pointer remains null; padding zero.
                RedoxFsFormat.SealHeader(H);
                return H;
            }
            byte[] Header0 = MakeHeader(0);
            byte[] Header1 = MakeHeader(1);
            Buffer.BlockCopy(Header0, 0, Image, 0, RedoxFsFormat.BlockSize);
            Buffer.BlockCopy(Header1, 0, Image, RedoxFsFormat.BlockSize, RedoxFsFormat.BlockSize);
            return Image;
        }

        private void Reset()
        {
            FsData = null;
            Root = null;
            CanonicalNodes.Clear();
            NodesByTreeId.Clear();
            Hardlinks.Clear();
            Blocks.Clear();
            TreeBlocks.Clear();
            NextFreeBlock = 262;
            RootTreePtr = RedoxFsFormat.NullPtr;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            try
            {
                new RedoxFsWriter().BuildImage(Fs);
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
                FsData = new RedoxFsWriter().BuildImage(Fs);
            }
            catch (Exception E)
            {
                throw new InvalidOperationException(
                    "RedoxFS writer cannot build the filesystem (check names, types, UUID or free space): " +
                    E.Message, E);
            }
        }
    }
}
