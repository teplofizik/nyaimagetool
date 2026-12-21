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
    /// Builds a fresh QNX4 filesystem image (512-byte blocks, 64-byte
    /// directory/inode records). Supports nested directories, files,
    /// symlinks, hard links, long names through .longfilenames (up to
    /// 505 bytes), extent chains with IamXblk blocks and timestamps.
    /// </summary>
    public sealed class Qnx4Writer : Writer
    {
        private const int BlockSize = Qnx4Reader.BlockSize;
        private const int EntrySize = Qnx4Reader.EntrySize;
        private const int EntriesPerBlock = 8;
        private const int MaxExtentsPerXblk = Qnx4Reader.MaxExtentsPerXblk;
        private const int MaxNameBytes = 505;

        private const byte FileUsed = 0x01;
        private const byte FileLink = 0x08;
        private const byte FileInode = 0x10;
        private const byte FsysClean = 0x20;

        private const ushort TypeDir = 0x4000;
        private const ushort TypeReg = 0x8000;
        private const ushort TypeLink = 0xA000;

        private enum NodeKind
        {
            File,
            Directory,
            SymLink
        }

        private enum StorageKind
        {
            Direct,
            InodesFile,
            RootSuper,
            SuperInodes,
            SuperBoot,
            SuperAltBoot,
            SystemDirect
        }

        private sealed class Extent
        {
            public int Start; // zero-based block
            public int Count;
        }

        private sealed class Inode
        {
            public NodeKind Kind;
            public uint Perm;
            public uint Uid;
            public uint Gid;
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content;
            public StorageKind Storage;
            public uint Size;
            public List<Extent> Extents = new List<Extent>();
            public List<int> XblkBlocks = new List<int>();
            public int SourceBlockZb = -1;
            public int SourceSlot = -1;
            public int InodeSlot = -1;
            public int LinkCount = 1;
            public readonly List<Node> Names = new List<Node>();

            public ushort FullMode
            {
                get
                {
                    ushort Type;
                    switch (Kind)
                    {
                        case NodeKind.Directory: Type = TypeDir; break;
                        case NodeKind.SymLink: Type = TypeLink; break;
                        default: Type = TypeReg; break;
                    }
                    return (ushort)(Type | (Perm & 0xFFF));
                }
            }
        }

        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public NodeKind Kind => Inode.Kind;
            public Inode Inode;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public int EntryIndex = -1;
            public int LfnBlockZb = -1;
            public byte[] LfnAlias;
            public DirLayout Layout;
        }

        private sealed class DirLayout
        {
            public Node Node;
            public int StartZb;
            public int Blocks;
            public readonly List<Entry> Entries = new List<Entry>();
        }

        private enum EntryKind
        {
            Dot,
            DotDot,
            Child,
            SystemBitmap,
            SystemInodes,
            SystemBoot,
            SystemAltBoot,
            SystemLongNames
        }

        private sealed class Entry
        {
            public EntryKind Kind;
            public string Name;
            public byte[] NameBytes;
            public bool IsLink;
            public Inode DirectInode;
            public int TargetBlockZb;
            public int TargetSlot;
            public int LfnBlockZb = -1;
            public byte[] LfnAlias;
            public Node ChildNode;
            public int Index;
        }

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private int TotalBlocks;
        private int BitmapBlocks;
        private int BitmapBytes;
        private int RootBlocks;
        private int InodeBlocks;
        private int RootStartZb;
        private int InodeStartZb;
        private int LfnStartZb;
        private int LfnBlocks;
        private int NextFreeZb;
        private int ExtentBlocksOption;
        private int InodeBlocksOption;

        private Node RootNode;
        private Inode RootInode;
        private Inode BootInode;
        private Inode AltBootInode;
        private Inode BitmapInode;
        private Inode InodesSuperInode;
        private Inode LongNamesInode;
        private readonly List<Inode> UserInodes = new List<Inode>();
        private readonly List<Inode> ContentInodes = new List<Inode>();
        private readonly List<Node> LongNameNodes = new List<Node>();
        private readonly List<Node> DirectoryNodes = new List<Node>();
        private readonly List<DirLayout> Layouts = new List<DirLayout>();
        private readonly Dictionary<ulong, Inode> HardlinkInodes = new Dictionary<ulong, Inode>();

        private static string ShortName(string Filename)
        {
            if (String.IsNullOrEmpty(Filename))
                return "";
            int Pos = Filename.LastIndexOf('/');
            return (Pos >= 0) ? Filename.Substring(Pos + 1) : Filename;
        }

        private static void WriteU16(byte[] B, int O, uint V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
        }

        private static void WriteU32(byte[] B, int O, uint V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
            B[O + 2] = (byte)(V >> 16);
            B[O + 3] = (byte)(V >> 24);
        }

        private static uint ToUnix(DateTime Time)
        {
            if (Time <= DateTime.UnixEpoch)
                return 0;
            long Sec = new DateTimeOffset(DateTime.SpecifyKind(Time, DateTimeKind.Utc)).ToUnixTimeSeconds();
            if (Sec <= 0)
                return 0;
            if (Sec > UInt32.MaxValue)
                return UInt32.MaxValue;
            return (uint)Sec;
        }

        private static void ValidateName(string Name, byte[] Bytes, bool InRoot)
        {
            if (String.IsNullOrEmpty(Name) || (Bytes.Length == 0) || (Bytes.Length > MaxNameBytes))
                throw new InvalidOperationException("QNX4: invalid file name length: '" + Name + "'");
            if ((Name == ".") || (Name == ".."))
                throw new InvalidOperationException("QNX4: invalid file name '" + Name + "'");
            foreach (byte B in Bytes)
                if ((B == 0) || (B == (byte)'/'))
                    throw new InvalidOperationException("QNX4: invalid character in file name '" + Name + "'");
            if (InRoot && ((Name == ".bitmap") || (Name == ".inodes") || (Name == ".longfilenames")))
                throw new InvalidOperationException("QNX4: reserved root name '" + Name + "'");
        }

        private Inode CreateUserInode(NodeKind Kind, FilesystemItem Item, byte[] Content)
        {
            return new Inode
            {
                Kind = Kind,
                Perm = Item.Mode & 0xFFF,
                Uid = Item.User,
                Gid = Item.Group,
                Created = Item.Created,
                Modified = Item.Modified,
                Content = Content
            };
        }

        private void CollectChildren(Dir Dir, Node Parent, bool InRoot)
        {
            var Seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (FilesystemItem Item in Dir.Items)
            {
                string Name = ShortName(Item.Filename);
                byte[] NameBytes = Encoding.UTF8.GetBytes(Name ?? "");
                ValidateName(Name, NameBytes, InRoot);
                if (!Seen.Add(Name))
                    throw new InvalidOperationException("QNX4: duplicate name '" + Name + "' in directory");

                if (InRoot && ((Name == ".boot") || (Name == ".altboot")))
                {
                    if (Item.ItemType != FilesystemItemType.File)
                        throw new InvalidOperationException("QNX4: " + Name + " must be a regular file");
                    var FileItem = (File)Item;
                    var SpecialInode = CreateUserInode(NodeKind.File, Item, FileItem.Content ?? Array.Empty<byte>());
                    SpecialInode.Storage = (Name == ".boot") ? StorageKind.SuperBoot : StorageKind.SuperAltBoot;
                    SpecialInode.LinkCount = 1;
                    if (Name == ".boot")
                        BootInode = SpecialInode;
                    else
                        AltBootInode = SpecialInode;
                    ContentInodes.Add(SpecialInode);
                    continue;
                }

                NodeKind Kind;
                byte[] Content = null;
                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Kind = NodeKind.Directory;
                        break;
                    case FilesystemItemType.File:
                        Kind = NodeKind.File;
                        Content = ((File)Item).Content ?? Array.Empty<byte>();
                        break;
                    case FilesystemItemType.SymLink:
                        Kind = NodeKind.SymLink;
                        Content = Encoding.UTF8.GetBytes(((SymLink)Item).Target ?? "");
                        break;
                    default:
                        throw new InvalidOperationException("QNX4: unsupported item type " + Item.ItemType);
                }

                Inode Inode = null;
                if ((Kind != NodeKind.Directory) && Item.HardlinkId.HasValue)
                    HardlinkInodes.TryGetValue(Item.HardlinkId.Value, out Inode);
                if (Inode == null)
                {
                    Inode = CreateUserInode(Kind, Item, Content);
                    if (Kind != NodeKind.Directory)
                        ContentInodes.Add(Inode);
                    if ((Kind != NodeKind.Directory) && Item.HardlinkId.HasValue)
                        HardlinkInodes[Item.HardlinkId.Value] = Inode;
                    UserInodes.Add(Inode);
                }

                var Node = new Node
                {
                    Name = Name,
                    NameBytes = NameBytes,
                    Inode = Inode,
                    Parent = Parent
                };
                Inode.Names.Add(Node);
                Parent.Children.Add(Node);

                if (Kind == NodeKind.Directory)
                    CollectChildren((Dir)Item, Node, false);
            }
        }

        private static void SortTree(Node Dir)
        {
            Dir.Children.Sort((A, B) => String.CompareOrdinal(A.Name, B.Name));
            foreach (Node Child in Dir.Children)
                if (Child.Kind == NodeKind.Directory)
                    SortTree(Child);
        }

        private static void CollectDirectoryNodes(Node Dir, List<Node> Result, bool IncludeRoot)
        {
            if (IncludeRoot)
                Result.Add(Dir);
            foreach (Node Child in Dir.Children)
                if (Child.Kind == NodeKind.Directory)
                {
                    Result.Add(Child);
                    CollectDirectoryNodes(Child, Result, false);
                }
        }

        private static void ComputeDirectoryLinkCounts(Node Dir, ref int Subdirs)
        {
            int Count = 0;
            foreach (Node Child in Dir.Children)
            {
                if (Child.Kind == NodeKind.Directory)
                {
                    Count++;
                    int Dummy = 0;
                    ComputeDirectoryLinkCounts(Child, ref Dummy);
                }
            }
            Dir.Inode.LinkCount = 2 + Count;
            Subdirs = Count;
        }

        private void CollectAllUserNodes(Node Dir, List<Node> Result)
        {
            foreach (Node Child in Dir.Children)
            {
                Result.Add(Child);
                if (Child.Kind == NodeKind.Directory)
                    CollectAllUserNodes(Child, Result);
            }
        }

        private static byte[] BuildLfnAlias(byte[] NameBytes, uint LfnBlock1Based)
        {
            // QNX's fallback 48-byte name keeps the original extension and
            // appends "~XXXXXXXX" where XXXXXXXX is the 1-based LFN block.
            string Hash = "~" + LfnBlock1Based.ToString("x8", CultureInfo.InvariantCulture);
            int LastDot = -1;
            for (int I = NameBytes.Length - 1; I >= 1; I--)
            {
                if (NameBytes[I] == (byte)'.')
                {
                    LastDot = I;
                    break;
                }
            }
            byte[] Ext = Array.Empty<byte>();
            if ((LastDot > 0) && ((NameBytes.Length - LastDot) <= 16))
            {
                int ExtLen = NameBytes.Length - LastDot;
                if (ExtLen + Hash.Length < 47)
                {
                    Ext = new byte[ExtLen];
                    Buffer.BlockCopy(NameBytes, LastDot, Ext, 0, ExtLen);
                }
            }
            int PrefixLimit = 47 - Hash.Length - Ext.Length;
            int PrefixLen = Math.Min(LastDot > 0 && Ext.Length > 0 ? LastDot : NameBytes.Length, PrefixLimit);
            if (PrefixLen < 0)
                PrefixLen = 0;
            var Result = new List<byte>(48);
            for (int I = 0; I < PrefixLen; I++)
                Result.Add(NameBytes[I]);
            foreach (char Ch in Hash)
                Result.Add((byte)Ch);
            foreach (byte B in Ext)
                Result.Add(B);
            if (Result.Count > 47)
                Result.RemoveRange(47, Result.Count - 47);
            return Result.ToArray();
        }

        private bool ParseOptions(LinuxFilesystem Fs)
        {
            long Size = Fs.FsSize;
            if (Size > 0)
            {
                if ((Size % BlockSize) != 0)
                    throw new InvalidOperationException("QNX4: filesystem size must be a multiple of 512 bytes");
                long Blocks = Size / BlockSize;
                if ((Blocks < 4) || (Blocks > (Int32.MaxValue / BlockSize)))
                    throw new InvalidOperationException("QNX4: unsupported filesystem size");
                TotalBlocks = (int)Blocks;
            }
            else
            {
                string Opt = (Fs.GetFilesystemOption("qnx4", "blocks", "2048") ?? "2048").Trim();
                int Blocks;
                if (!Int32.TryParse(Opt, NumberStyles.Integer, CultureInfo.InvariantCulture, out Blocks) ||
                    (Blocks < 4) || (Blocks > (Int32.MaxValue / BlockSize)))
                    throw new InvalidOperationException("QNX4: invalid qnx4.blocks option");
                TotalBlocks = Blocks;
            }

            string InodeOpt = (Fs.GetFilesystemOption("qnx4", "inode-blocks", "16") ?? "16").Trim();
            if (!Int32.TryParse(InodeOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out InodeBlocksOption) ||
                (InodeBlocksOption < 1))
                throw new InvalidOperationException("QNX4: invalid qnx4.inode-blocks option");

            string ExtOpt = (Fs.GetFilesystemOption("qnx4", "extent-blocks", "0") ?? "0").Trim();
            if (!Int32.TryParse(ExtOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out ExtentBlocksOption) ||
                (ExtentBlocksOption < 0))
                throw new InvalidOperationException("QNX4: invalid qnx4.extent-blocks option");

            return true;
        }

        private static byte[] ReadBeBytes(string Text) => Encoding.UTF8.GetBytes(Text ?? "");

        private byte[] BuildImage(LinuxFilesystem Fs)
        {
            Reset();
            if ((Fs == null) || (Fs.Fs?.Root == null))
                throw new InvalidOperationException("QNX4: empty filesystem tree");
            ParseOptions(Fs);

            Dir RootDir = Fs.Fs.Root;
            RootNode = new Node
            {
                Name = "/",
                NameBytes = new byte[] { (byte)'/' },
                Inode = new Inode
                {
                    Kind = NodeKind.Directory,
                    Perm = RootDir.Mode & 0xFFF,
                    Uid = RootDir.User,
                    Gid = RootDir.Group,
                    Created = RootDir.Created,
                    Modified = RootDir.Modified,
                    Storage = StorageKind.RootSuper,
                    LinkCount = 2
                }
            };
            RootInode = RootNode.Inode;
            RootNode.Inode.Names.Add(RootNode);

            CollectChildren(RootDir, RootNode, true);
            SortTree(RootNode);
            int Dummy = 0;
            ComputeDirectoryLinkCounts(RootNode, ref Dummy);

            if (BootInode == null)
            {
                BootInode = new Inode
                {
                    Kind = NodeKind.File,
                    Perm = 0x180, // 0600
                    Uid = 0,
                    Gid = 0,
                    Created = RootDir.Created,
                    Modified = RootDir.Modified,
                    Content = Array.Empty<byte>(),
                    Storage = StorageKind.SuperBoot,
                    LinkCount = 1
                };
                ContentInodes.Add(BootInode);
            }
            if (AltBootInode == null)
            {
                AltBootInode = new Inode
                {
                    Kind = NodeKind.File,
                    Perm = 0x180,
                    Uid = 0,
                    Gid = 0,
                    Created = RootDir.Created,
                    Modified = RootDir.Modified,
                    Content = Array.Empty<byte>(),
                    Storage = StorageKind.SuperAltBoot,
                    LinkCount = 1
                };
                ContentInodes.Add(AltBootInode);
            }

            var AllNodes = new List<Node>();
            CollectAllUserNodes(RootNode, AllNodes);
            DirectoryNodes.Clear();
            foreach (Node Node in AllNodes)
                if (Node.Kind == NodeKind.Directory)
                    DirectoryNodes.Add(Node);

            // Assign inode storage and link counts.
            foreach (Inode Inode in UserInodes)
            {
                if (Inode.Kind == NodeKind.Directory)
                {
                    Node N = Inode.Names[0];
                    Inode.Storage = (N.NameBytes.Length <= 16) ? StorageKind.Direct : StorageKind.InodesFile;
                    continue;
                }
                Inode.LinkCount = Math.Max(1, Inode.Names.Count);
                bool NeedFile = (Inode.Names.Count > 1);
                foreach (Node N in Inode.Names)
                    if (N.NameBytes.Length > 16)
                        NeedFile = true;
                Inode.Storage = NeedFile ? StorageKind.InodesFile : StorageKind.Direct;
            }

            int LinkedInodes = 0;
            foreach (Inode Inode in UserInodes)
                if (Inode.Storage == StorageKind.InodesFile)
                    LinkedInodes++;

            LongNameNodes.Clear();
            foreach (Node Node in AllNodes)
                if (Node.NameBytes.Length > 48)
                    LongNameNodes.Add(Node);
            bool HasLongNames = LongNameNodes.Count > 0;
            LfnBlocks = LongNameNodes.Count;

            BitmapBlocks = (TotalBlocks + 4095) / 4096;
            if (BitmapBlocks < 1)
                BitmapBlocks = 1;
            BitmapBytes = (TotalBlocks + 7) / 8;

            int RootEntryCount = 6 + (HasLongNames ? 1 : 0) + RootNode.Children.Count;
            RootBlocks = Math.Max(4, (RootEntryCount + 7) / 8);
            int NeededInodeBlocks = (LinkedInodes + 8) / 8;
            InodeBlocks = Math.Max(InodeBlocksOption, Math.Max(1, NeededInodeBlocks));

            RootStartZb = 2 + BitmapBlocks;
            InodeStartZb = RootStartZb + RootBlocks;
            LfnStartZb = InodeStartZb + InodeBlocks;
            NextFreeZb = LfnStartZb + LfnBlocks;
            if (NextFreeZb > TotalBlocks)
                throw new InvalidOperationException("QNX4: filesystem too small for metadata");

            // Assign slots in /.inodes.
            int Slot = 1;
            foreach (Inode Inode in UserInodes)
            {
                if (Inode.Storage != StorageKind.InodesFile)
                    continue;
                if (Slot >= InodeBlocks * EntriesPerBlock)
                    throw new InvalidOperationException("QNX4: .inodes file is full");
                Inode.InodeSlot = Slot;
                Inode.SourceBlockZb = InodeStartZb + (Slot / EntriesPerBlock);
                Inode.SourceSlot = Slot % EntriesPerBlock;
                Slot++;
            }

            // Assign long file name blocks.
            for (int I = 0; I < LongNameNodes.Count; I++)
            {
                Node Node = LongNameNodes[I];
                Node.LfnBlockZb = LfnStartZb + I;
                Node.LfnAlias = BuildLfnAlias(Node.NameBytes, (uint)(Node.LfnBlockZb + 1));
            }

            RootInode.Storage = StorageKind.RootSuper;
            RootInode.SourceBlockZb = 1;
            RootInode.SourceSlot = 0;
            RootInode.Extents = new List<Extent> { new Extent { Start = RootStartZb, Count = RootBlocks } };
            RootInode.Size = (uint)(RootBlocks * BlockSize);

            BitmapInode = new Inode
            {
                Kind = NodeKind.File,
                Perm = 0x124, // 0444
                Uid = 0,
                Gid = 0,
                Created = RootDir.Created,
                Modified = RootDir.Modified,
                Storage = StorageKind.SystemDirect,
                Size = (uint)BitmapBytes,
                LinkCount = 1,
                Extents = new List<Extent> { new Extent { Start = 2, Count = BitmapBlocks } }
            };
            InodesSuperInode = new Inode
            {
                Kind = NodeKind.File,
                Perm = 0x124,
                Uid = 0,
                Gid = 0,
                Created = RootDir.Created,
                Modified = RootDir.Modified,
                Storage = StorageKind.SuperInodes,
                Size = (uint)(InodeBlocks * BlockSize),
                LinkCount = 1,
                Extents = new List<Extent> { new Extent { Start = InodeStartZb, Count = InodeBlocks } }
            };
            if (HasLongNames)
            {
                LongNamesInode = new Inode
                {
                    Kind = NodeKind.File,
                    Perm = 0x124,
                    Uid = 0,
                    Gid = 0,
                    Created = RootDir.Created,
                    Modified = RootDir.Modified,
                    Storage = StorageKind.SystemDirect,
                    Size = (uint)(LfnBlocks * BlockSize),
                    LinkCount = 1,
                    Extents = new List<Extent> { new Extent { Start = LfnStartZb, Count = LfnBlocks } }
                };
            }

            // Root layout (allocated at the fixed location after the bitmap).
            RootNode.Layout = new DirLayout { Node = RootNode, StartZb = RootStartZb, Blocks = RootBlocks };
            Layouts.Clear();
            Layouts.Add(RootNode.Layout);

            // Allocate subdirectory data blocks.
            foreach (Node DirNode in DirectoryNodes)
            {
                int Entries = 2 + DirNode.Children.Count;
                int Blocks = Math.Max(1, (Entries + 7) / 8);
                if (NextFreeZb + Blocks > TotalBlocks)
                    throw new InvalidOperationException("QNX4: filesystem is full");
                DirNode.Inode.Extents = new List<Extent> { new Extent { Start = NextFreeZb, Count = Blocks } };
                DirNode.Inode.Size = (uint)(Blocks * BlockSize);
                DirNode.Layout = new DirLayout { Node = DirNode, StartZb = NextFreeZb, Blocks = Blocks };
                Layouts.Add(DirNode.Layout);
                NextFreeZb += Blocks;
            }

            // Allocate file and symlink content extents.
            foreach (Inode Inode in ContentInodes)
            {
                byte[] Content = Inode.Content ?? Array.Empty<byte>();
                Inode.Content = Content;
                Inode.Size = (uint)Content.Length;
                int Needed = (Content.Length + BlockSize - 1) / BlockSize;
                Inode.Extents = new List<Extent>();
                if (Needed == 0)
                    continue;
                int MaxChunk = (ExtentBlocksOption > 0) ? ExtentBlocksOption : Needed;
                if (MaxChunk < 1)
                    MaxChunk = 1;
                int Remaining = Needed;
                while (Remaining > 0)
                {
                    int Chunk = Math.Min(MaxChunk, Remaining);
                    if (NextFreeZb + Chunk > TotalBlocks)
                        throw new InvalidOperationException("QNX4: filesystem is full");
                    Inode.Extents.Add(new Extent { Start = NextFreeZb, Count = Chunk });
                    NextFreeZb += Chunk;
                    Remaining -= Chunk;
                }
            }

            // Allocate extent blocks for fragmented / multi-extent files.
            foreach (Inode Inode in ContentInodes)
            {
                if (Inode.Extents.Count <= 1)
                    continue;
                int XblkCount = (Inode.Extents.Count - 1 + MaxExtentsPerXblk - 1) / MaxExtentsPerXblk;
                if (NextFreeZb + XblkCount > TotalBlocks)
                    throw new InvalidOperationException("QNX4: filesystem is full");
                Inode.XblkBlocks.Clear();
                for (int I = 0; I < XblkCount; I++)
                {
                    Inode.XblkBlocks.Add(NextFreeZb);
                    NextFreeZb++;
                }
            }

            // Build directory layouts top-down so direct inode locations are known.
            BuildRootEntries(RootNode.Layout, HasLongNames);
            AssignEntryIndices(RootNode.Layout);

            var Queue = new Queue<Node>();
            foreach (Node Child in RootNode.Children)
                if (Child.Kind == NodeKind.Directory)
                    Queue.Enqueue(Child);
            while (Queue.Count > 0)
            {
                Node DirNode = Queue.Dequeue();
                BuildChildEntries(DirNode.Layout);
                AssignEntryIndices(DirNode.Layout);
                foreach (Node Child in DirNode.Children)
                    if (Child.Kind == NodeKind.Directory)
                        Queue.Enqueue(Child);
            }

            byte[] Image = new byte[checked(TotalBlocks * BlockSize)];

            // Bitmap: free valid blocks cleared, all padding bits set (matching dinit/chkfs).
            var Bitmap = new byte[BitmapBlocks * BlockSize];
            for (int I = 0; I < Bitmap.Length; I++)
                Bitmap[I] = 0xFF;
            for (int B = NextFreeZb; B < TotalBlocks; B++)
                Bitmap[B >> 3] &= (byte)~(1 << (B & 7));
            Buffer.BlockCopy(Bitmap, 0, Image, 2 * BlockSize, Bitmap.Length);

            // Write directories (including inline inode records).
            foreach (DirLayout Layout in Layouts)
            {
                byte[] Buf = new byte[Layout.Blocks * BlockSize];
                foreach (Entry E in Layout.Entries)
                {
                    byte[] Rec = BuildEntryRecord(Layout, E);
                    Buffer.BlockCopy(Rec, 0, Buf, E.Index * EntrySize, EntrySize);
                }
                Buffer.BlockCopy(Buf, 0, Image, Layout.StartZb * BlockSize, Buf.Length);
            }

            // Write .inodes file.
            var InodesData = new byte[InodeBlocks * BlockSize];
            byte[] Sig = Encoding.ASCII.GetBytes("IamTHE.inodeFILE");
            Buffer.BlockCopy(Sig, 0, InodesData, 0, 16);
            WriteU32(InodesData, 16, 0x00100000);
            foreach (Inode Inode in UserInodes)
            {
                if (Inode.Storage != StorageKind.InodesFile)
                    continue;
                byte[] Rec = BuildInodeRecord(Inode, Array.Empty<byte>(), (byte)(FileUsed | FileInode));
                Buffer.BlockCopy(Rec, 0, InodesData, Inode.InodeSlot * EntrySize, EntrySize);
            }
            Buffer.BlockCopy(InodesData, 0, Image, InodeStartZb * BlockSize, InodesData.Length);

            // Write .longfilenames blocks.
            foreach (Node Node in LongNameNodes)
            {
                int Off = Node.LfnBlockZb * BlockSize;
                WriteU32(Image, Off, 5);
                Image[Off + 4] = (byte)(Node.EntryIndex & 7);
                Image[Off + 5] = 1;
                int Len = Math.Min(Node.NameBytes.Length, MaxNameBytes);
                Buffer.BlockCopy(Node.NameBytes, 0, Image, Off + 6, Len);
            }

            // Write file/symlink data.
            foreach (Inode Inode in ContentInodes)
            {
                byte[] Content = Inode.Content ?? Array.Empty<byte>();
                if (Content.Length == 0)
                    continue;
                int Pos = 0;
                foreach (Extent E in Inode.Extents)
                {
                    for (int I = 0; I < E.Count && Pos < Content.Length; I++)
                    {
                        int Take = Math.Min(BlockSize, Content.Length - Pos);
                        Buffer.BlockCopy(Content, Pos, Image, (E.Start + I) * BlockSize, Take);
                        Pos += Take;
                    }
                    if (Pos >= Content.Length)
                        break;
                }
            }

            // Write extent blocks.
            foreach (Inode Inode in ContentInodes)
            {
                if (Inode.Extents.Count <= 1 || Inode.XblkBlocks.Count == 0)
                    continue;
                for (int K = 0; K < Inode.XblkBlocks.Count; K++)
                {
                    var Buf = new byte[BlockSize];
                    int SliceStart = 1 + K * MaxExtentsPerXblk;
                    int SliceCount = Math.Min(MaxExtentsPerXblk, Inode.Extents.Count - SliceStart);
                    if (SliceCount <= 0)
                        throw new InvalidOperationException("QNX4: internal extent chain error");
                    uint Next = (K + 1 < Inode.XblkBlocks.Count) ? (uint)(Inode.XblkBlocks[K + 1] + 1) : 0;
                    uint Prev = (K > 0) ? (uint)(Inode.XblkBlocks[K - 1] + 1) : 0;
                    WriteU32(Buf, 0, Next);
                    WriteU32(Buf, 4, Prev);
                    Buf[8] = (byte)SliceCount;
                    uint Total = 0;
                    for (int I = 0; I < SliceCount; I++)
                    {
                        Extent E = Inode.Extents[SliceStart + I];
                        WriteU32(Buf, 16 + I * 8, (uint)(E.Start + 1));
                        WriteU32(Buf, 20 + I * 8, (uint)E.Count);
                        Total += (uint)E.Count;
                    }
                    WriteU32(Buf, 12, Total);
                    byte[] XSig = Encoding.ASCII.GetBytes("IamXblk");
                    Buffer.BlockCopy(XSig, 0, Buf, 496, 7);
                    if (K == 0)
                    {
                        WriteU32(Buf, 504, (uint)(Inode.Extents[0].Start + 1));
                        WriteU32(Buf, 508, (uint)Inode.Extents[0].Count);
                    }
                    Buffer.BlockCopy(Buf, 0, Image, Inode.XblkBlocks[K] * BlockSize, BlockSize);
                }
            }

            // Write root block (block 2 / zero-based block 1): Root, .inodes, .boot, .altboot.
            int SuperOff = BlockSize;
            byte[] RootRec = BuildInodeRecord(RootInode, new byte[] { (byte)'/' }, (byte)(FileUsed | FsysClean));
            Buffer.BlockCopy(RootRec, 0, Image, SuperOff, EntrySize);
            byte[] InodesRec = BuildInodeRecord(InodesSuperInode, Array.Empty<byte>(), (byte)(FileUsed | FileInode));
            Buffer.BlockCopy(InodesRec, 0, Image, SuperOff + EntrySize, EntrySize);
            byte[] BootRec = BuildInodeRecord(BootInode, Array.Empty<byte>(), (byte)(FileUsed | FileInode));
            Buffer.BlockCopy(BootRec, 0, Image, SuperOff + 2 * EntrySize, EntrySize);
            byte[] AltRec = BuildInodeRecord(AltBootInode, Array.Empty<byte>(), (byte)(FileUsed | FileInode));
            Buffer.BlockCopy(AltRec, 0, Image, SuperOff + 3 * EntrySize, EntrySize);

            return Image;
        }

        private void Reset()
        {
            FsData = null;
            UserInodes.Clear();
            ContentInodes.Clear();
            LongNameNodes.Clear();
            DirectoryNodes.Clear();
            Layouts.Clear();
            HardlinkInodes.Clear();
            BootInode = null;
            AltBootInode = null;
            LongNamesInode = null;
            BitmapInode = null;
            InodesSuperInode = null;
            NextFreeZb = 0;
            LfnBlocks = 0;
            ExtentBlocksOption = 0;
            InodeBlocksOption = 16;
        }

        private void BuildRootEntries(DirLayout Layout, bool HasLongNames)
        {
            Layout.Entries.Clear();
            Layout.Entries.Add(new Entry { Kind = EntryKind.Dot, Name = ".", NameBytes = new byte[] { (byte)'.' }, IsLink = true, TargetBlockZb = 1, TargetSlot = 0 });
            Layout.Entries.Add(new Entry { Kind = EntryKind.DotDot, Name = "..", NameBytes = new byte[] { (byte)'.', (byte)'.' }, IsLink = true, TargetBlockZb = 1, TargetSlot = 0 });
            Layout.Entries.Add(new Entry { Kind = EntryKind.SystemBitmap, Name = ".bitmap", NameBytes = ReadBeBytes(".bitmap"), IsLink = false, DirectInode = BitmapInode });
            Layout.Entries.Add(new Entry { Kind = EntryKind.SystemInodes, Name = ".inodes", NameBytes = ReadBeBytes(".inodes"), IsLink = true, TargetBlockZb = 1, TargetSlot = 1 });
            Layout.Entries.Add(new Entry { Kind = EntryKind.SystemBoot, Name = ".boot", NameBytes = ReadBeBytes(".boot"), IsLink = true, TargetBlockZb = 1, TargetSlot = 2 });
            Layout.Entries.Add(new Entry { Kind = EntryKind.SystemAltBoot, Name = ".altboot", NameBytes = ReadBeBytes(".altboot"), IsLink = true, TargetBlockZb = 1, TargetSlot = 3 });
            if (HasLongNames)
                Layout.Entries.Add(new Entry { Kind = EntryKind.SystemLongNames, Name = ".longfilenames", NameBytes = ReadBeBytes(".longfilenames"), IsLink = false, DirectInode = LongNamesInode });

            foreach (Node Child in RootNode.Children)
                AddChildEntry(Layout, Child);
        }

        private void BuildChildEntries(DirLayout Layout)
        {
            Node DirNode = Layout.Node;
            Layout.Entries.Clear();
            Layout.Entries.Add(new Entry
            {
                Kind = EntryKind.Dot,
                Name = ".",
                NameBytes = new byte[] { (byte)'.' },
                IsLink = true,
                TargetBlockZb = DirNode.Inode.SourceBlockZb,
                TargetSlot = DirNode.Inode.SourceSlot
            });
            Layout.Entries.Add(new Entry
            {
                Kind = EntryKind.DotDot,
                Name = "..",
                NameBytes = new byte[] { (byte)'.', (byte)'.' },
                IsLink = true,
                TargetBlockZb = DirNode.Parent.Inode.SourceBlockZb,
                TargetSlot = DirNode.Parent.Inode.SourceSlot
            });
            foreach (Node Child in DirNode.Children)
                AddChildEntry(Layout, Child);
        }

        private void AddChildEntry(DirLayout Layout, Node Child)
        {
            bool Link = Child.Inode.Storage == StorageKind.InodesFile;
            var E = new Entry
            {
                Kind = EntryKind.Child,
                Name = Child.Name,
                NameBytes = Child.NameBytes,
                IsLink = Link,
                ChildNode = Child
            };
            if (Link)
            {
                E.TargetBlockZb = Child.Inode.SourceBlockZb;
                E.TargetSlot = Child.Inode.SourceSlot;
                if (Child.NameBytes.Length > 48)
                {
                    E.LfnBlockZb = Child.LfnBlockZb;
                    E.LfnAlias = Child.LfnAlias;
                }
            }
            else
            {
                E.DirectInode = Child.Inode;
            }
            Layout.Entries.Add(E);
        }

        private void AssignEntryIndices(DirLayout Layout)
        {
            for (int I = 0; I < Layout.Entries.Count; I++)
            {
                Entry E = Layout.Entries[I];
                E.Index = I;
                if (E.ChildNode != null)
                    E.ChildNode.EntryIndex = I;
                if (!E.IsLink)
                {
                    E.DirectInode.SourceBlockZb = Layout.StartZb + (I / EntriesPerBlock);
                    E.DirectInode.SourceSlot = I % EntriesPerBlock;
                }
            }
        }

        private byte[] BuildEntryRecord(DirLayout Layout, Entry E)
        {
            var Buf = new byte[EntrySize];
            if (E.Kind == EntryKind.Dot)
            {
                Buf[0] = (byte)'.';
                Buf[1] = 0;
                Buf[2] = (byte)'I';
                Buf[3] = 0x03;
                Buf[4] = (byte)'Q';
                Buf[5] = (byte)'N';
                Buf[6] = (byte)'X';
                Buf[7] = 0;
                WriteU32(Buf, 8, (uint)Layout.Node.Inode.Extents[0].Count);
                WriteU32(Buf, 48, (uint)(E.TargetBlockZb + 1));
                Buf[52] = (byte)E.TargetSlot;
                Buf[63] = FileLink;
                return Buf;
            }
            if (E.Kind == EntryKind.DotDot)
            {
                Buf[0] = (byte)'.';
                Buf[1] = (byte)'.';
                WriteU32(Buf, 48, (uint)(E.TargetBlockZb + 1));
                Buf[52] = (byte)E.TargetSlot;
                Buf[63] = FileLink;
                return Buf;
            }
            if (E.IsLink)
            {
                byte[] Name = (E.LfnBlockZb >= 0 && E.LfnAlias != null) ? E.LfnAlias : E.NameBytes;
                int Len = Math.Min(48, Name.Length);
                Buffer.BlockCopy(Name, 0, Buf, 0, Len);
                WriteU32(Buf, 48, (uint)(E.TargetBlockZb + 1));
                Buf[52] = (byte)E.TargetSlot;
                if (E.LfnBlockZb >= 0)
                    WriteU32(Buf, 53, (uint)(E.LfnBlockZb + 1));
                Buf[63] = FileLink;
                return Buf;
            }
            return BuildInodeRecord(E.DirectInode, E.NameBytes, FileUsed);
        }

        private static byte[] BuildInodeRecord(Inode Inode, byte[] NameBytes, byte Status)
        {
            var Buf = new byte[EntrySize];
            if ((NameBytes != null) && (NameBytes.Length > 0))
                Buffer.BlockCopy(NameBytes, 0, Buf, 0, Math.Min(16, NameBytes.Length));
            WriteU32(Buf, 16, Inode.Size);
            if ((Inode.Extents != null) && (Inode.Extents.Count > 0))
            {
                WriteU32(Buf, 20, (uint)(Inode.Extents[0].Start + 1));
                WriteU32(Buf, 24, (uint)Inode.Extents[0].Count);
            }
            if ((Inode.XblkBlocks != null) && (Inode.XblkBlocks.Count > 0))
                WriteU32(Buf, 28, (uint)(Inode.XblkBlocks[0] + 1));
            uint FTime = ToUnix(Inode.Created > DateTime.UnixEpoch ? Inode.Created : Inode.Modified);
            uint MTime = ToUnix(Inode.Modified);
            WriteU32(Buf, 32, FTime);
            WriteU32(Buf, 36, MTime);
            WriteU32(Buf, 40, MTime);
            WriteU32(Buf, 44, MTime);
            int NumExtents = (Inode.Extents == null) ? 0 : Inode.Extents.Count;
            WriteU16(Buf, 48, (uint)Math.Min(NumExtents, 65535));
            WriteU16(Buf, 50, Inode.FullMode);
            WriteU16(Buf, 52, Inode.Uid & 0xFFFF);
            WriteU16(Buf, 54, Inode.Gid & 0xFFFF);
            WriteU16(Buf, 56, (uint)Math.Min(Math.Max(Inode.LinkCount, 0), 65535));
            Buf[62] = 0;
            Buf[63] = Status;
            return Buf;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            try
            {
                BuildImage(Fs);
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
                Reset();
                FsData = BuildImage(Fs);
            }
            catch (Exception E)
            {
                throw new InvalidOperationException(
                    "QNX4 writer cannot build the filesystem (check names, types, size or free space): " + E.Message, E);
            }
        }
    }
}
