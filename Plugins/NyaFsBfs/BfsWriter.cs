using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using FChar = NyaFs.Filesystem.Universal.Items.Char;
using FBlock = NyaFs.Filesystem.Universal.Items.Block;

namespace NyaFsBfs
{
    /// <summary>
    /// Be File System (BFS) writer. Builds a clean little-endian BFS volume with
    /// 1/2/4/8 KiB blocks: superblock at offset 512, allocation group bitmaps,
    /// journal area, inodes (one per block), B+tree directory streams and the
    /// classic 12 direct + indirect + double-indirect data stream layout.
    /// </summary>
    public sealed class BfsWriter : Writer
    {
        private const uint IfFifo = 0x1000;
        private const uint IfChr = 0x2000;
        private const uint IfDir = 0x4000;
        private const uint IfBlk = 0x6000;
        private const uint IfReg = 0x8000;
        private const uint IfLnk = 0xA000;
        private const uint IfSock = 0xC000;

        private const uint StrIndex = 0x01000000;
        private const uint ExtAttrDir = 0x08000000;
        private const uint ExtAttr = 0x10000000;

        private const uint InodeMagic = 0x3BBE0AD9;
        private const uint InodeInUse = 0x00000001;
        private const uint InodeLongSymlink = 0x00000040;

        private const uint FileNameType = 0x43535452; // 'CSTR'
        private const uint XattrType = 0x52415754;    // 'RAWT'

        private const uint Magic1 = 0x42465331;      // 'BFS1'
        private const uint Magic2 = 0xDD121031;
        private const uint Magic3 = 0x15B6830E;
        private const uint ByteOrderLittle = 0x42494745; // 'BIGE'
        private const uint DiskClean = 0x434C454E;   // 'CLEN'

        private const uint TreeMagic = 0x69F6C2E8;
        private const int TreeNodeSize = 1024;
        private const int TreeNodeHeader = 28;
        private const long TreeNull = -1;

        private const int InodeFixedSize = 232;
        private const int ShortSymlinkSize = 144;
        private const int MaxDirectRuns = 12;
        private const int NumArrayBlocks = 4;

        private enum NodeKind
        {
            Dir,
            File,
            SymLink,
            Char,
            Block,
            Fifo,
            Socket,
            AttrDir,
            AttrFile
        }

        private struct BlockRun
        {
            public int Ag;
            public ushort Start;
            public ushort Length;

            public bool IsZero => (Ag == 0) && (Start == 0) && (Length == 0);
            public long ToBlock(int AgShift) => ((long)Ag << AgShift) | Start;
        }

        private sealed class StreamInfo
        {
            public readonly BlockRun[] Direct = new BlockRun[MaxDirectRuns];
            public long MaxDirect;
            public BlockRun Indirect;
            public long MaxIndirect;
            public BlockRun DoubleIndirect;
            public long MaxDouble;
            public long Size;
        }

        private sealed class SmallDatum
        {
            public uint Type;
            public byte[] Name;
            public byte[] Value;
        }

        private sealed class Node
        {
            public string Path;
            public byte[] NameBytes;
            public NodeKind Kind;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public uint Perm;
            public uint Uid;
            public uint Gid;
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content;
            public byte[] ShortTarget;
            public uint Major;
            public uint Minor;
            public uint AttrType;
            public readonly Dictionary<string, byte[]> Xattrs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            public readonly List<SmallDatum> SmallData = new List<SmallDatum>();
            public Node AttrDir;
            public BlockRun InodeRun;
            public StreamInfo Stream;
        }

        private sealed class BfsNoSpaceException : Exception
        {
            public BfsNoSpaceException(string Message) : base(Message) { }
        }

        private sealed class Allocator
        {
            private readonly long NumBlocks;
            private readonly int AgShift;
            private readonly int BlocksPerAg;
            private readonly int BitmapBlocks;
            private readonly int LogSize;
            private readonly byte[] Used;
            private long NextBlock;

            public long UsedCount { get; private set; }
            public int BitmapCount => BitmapBlocks;
            public int JournalBlocks => LogSize;
            public long JournalStart => BitmapBlocks + 1;

            public Allocator(long NumBlocks, int AgShift, int BlocksPerAg, int BitmapBlocks, int LogSize)
            {
                this.NumBlocks = NumBlocks;
                this.AgShift = AgShift;
                this.BlocksPerAg = BlocksPerAg;
                this.BitmapBlocks = BitmapBlocks;
                this.LogSize = LogSize;
                Used = new byte[checked((int)NumBlocks)];
                NextBlock = BitmapBlocks + 1 + LogSize;
                for (long B = 0; B < NextBlock; B++)
                    MarkUsed(B);
            }

            public bool IsUsed(long Block) => (Block >= 0) && (Block < NumBlocks) && (Used[Block] != 0);

            private void MarkUsed(long Block)
            {
                if ((Block < 0) || (Block >= NumBlocks))
                    throw new BfsNoSpaceException("BFS volume is full");
                if (Used[Block] == 0)
                {
                    Used[Block] = 1;
                    UsedCount++;
                }
            }

            /// <summary>Allocate up to maxBlocks in one contiguous block_run inside a single allocation group.</summary>
            public BlockRun AllocateRun(long MaxBlocks, int LimitRun)
            {
                if (MaxBlocks <= 0)
                    return default;
                if (NextBlock >= NumBlocks)
                    throw new BfsNoSpaceException("BFS volume is full");

                long GroupSize = 1L << AgShift;
                long GroupMask = GroupSize - 1;
                long Block = NextBlock;
                long Offset = Block & GroupMask;
                long Available = GroupSize - Offset;
                long Length = Math.Min(MaxBlocks, Available);
                if (LimitRun > 0)
                    Length = Math.Min(Length, LimitRun);
                if (Length > 65535)
                    Length = 65535;
                if (Length > (NumBlocks - Block))
                    Length = NumBlocks - Block;
                if (Length <= 0)
                    throw new BfsNoSpaceException("BFS volume is full");

                for (long I = 0; I < Length; I++)
                    MarkUsed(Block + I);
                NextBlock = Block + Length;

                return new BlockRun
                {
                    Ag = (int)(Block >> AgShift),
                    Start = (ushort)(Block & GroupMask),
                    Length = (ushort)Length
                };
            }

            /// <summary>Allocate exactly Length contiguous blocks inside one allocation group.</summary>
            public BlockRun AllocateContiguous(int Length)
            {
                if ((Length <= 0) || (Length > 65535))
                    throw new ArgumentOutOfRangeException(nameof(Length));
                if (NextBlock >= NumBlocks)
                    throw new BfsNoSpaceException("BFS volume is full");

                long GroupSize = 1L << AgShift;
                long GroupMask = GroupSize - 1;
                if (Length > GroupSize)
                    throw new BfsNoSpaceException("BFS block run is larger than an allocation group");

                long Block = NextBlock;
                long Offset = Block & GroupMask;
                if (Offset + Length > GroupSize)
                {
                    // skip the free tail of the current allocation group
                    Block = ((Block >> AgShift) + 1) << AgShift;
                    Offset = 0;
                    NextBlock = Block;
                }
                if (Block + Length > NumBlocks)
                    throw new BfsNoSpaceException("BFS volume is full");

                for (int I = 0; I < Length; I++)
                    MarkUsed(Block + I);
                NextBlock = Block + Length;

                return new BlockRun
                {
                    Ag = (int)(Block >> AgShift),
                    Start = (ushort)Offset,
                    Length = (ushort)Length
                };
            }
        }

        private sealed class TreeNode
        {
            public readonly List<byte[]> Keys = new List<byte[]>();
            public readonly List<long> Values = new List<long>();
            public readonly List<TreeNode> Children = new List<TreeNode>();
            public byte[] MaxKey;
            public long Offset;
            public long LeftLink = TreeNull;
            public long RightLink = TreeNull;
        }

        private readonly uint BlockSize;
        private readonly string VolumeLabel;
        private readonly int MaxRunBlocks;
        private readonly bool Growable;
        private long RequestedVolumeBytes;

        private byte[] Image;
        private long NumBlocks;
        private uint BlockShift;
        private int BitmapBlocks;
        private int BlocksPerAg;
        private int AgShift;
        private int NumAgs;
        private int LogSize;
        private Allocator Alloc;

        public override bool HasRawStreamData => Image != null;
        public override byte[] RawStream => Image;

        public BfsWriter(long VolumeBytes, uint BlockSize = 2048, string VolumeLabel = "NyaBFS",
            int MaxRunBlocks = 0, bool Growable = false)
        {
            if ((BlockSize != 1024) && (BlockSize != 2048) && (BlockSize != 4096) && (BlockSize != 8192))
                throw new ArgumentOutOfRangeException(nameof(BlockSize), "BFS block size must be 1024, 2048, 4096 or 8192");
            if (VolumeBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(VolumeBytes));
            if (MaxRunBlocks < 0)
                throw new ArgumentOutOfRangeException(nameof(MaxRunBlocks));

            this.BlockSize = BlockSize;
            this.VolumeLabel = String.IsNullOrEmpty(VolumeLabel) ? "NyaBFS" : VolumeLabel;
            this.MaxRunBlocks = MaxRunBlocks;
            this.Growable = Growable;
            RequestedVolumeBytes = VolumeBytes;
        }

        public static long ImageSize(LinuxFilesystem Fs, uint BlockSize = 2048)
        {
            long Block = BlockSize;
            if (Fs.FsSize > 0)
                return (Fs.FsSize / Block) * Block;

            long Content = Fs.GetContentSize();
            long Size = Content + Content / 2 + 4L * 1024 * 1024;
            if (Size < 4L * 1024 * 1024)
                Size = 4L * 1024 * 1024;
            Size = ((Size + Block - 1) / Block) * Block;
            return Size;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            if (BlockSize < 1024 || BlockSize > 8192)
                return false;

            try
            {
                var Root = new Node
                {
                    Path = "",
                    NameBytes = Array.Empty<byte>(),
                    Kind = NodeKind.Dir,
                    Perm = Fs.Fs.Root.Mode & 0xFFF,
                    Uid = Fs.Fs.Root.User,
                    Gid = Fs.Fs.Root.Group,
                    Created = Fs.Fs.Root.Created,
                    Modified = Fs.Fs.Root.Modified
                };
                CopyXattrs(Fs.Fs.Root, Root);
                CollectChildren(Fs.Fs.Root, Root, "");
                PrepareAttributes(Root);
                PrepareNodeNames(Root);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryBuild(Fs))
                throw new InvalidOperationException("BFS writer cannot build the filesystem (check names, attributes and free space)");
        }

        private bool TryBuild(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            long Blocks = RequestedVolumeBytes / BlockSize;
            if (Blocks < 10)
                Blocks = 10;

            for (int Attempt = 0; Attempt < 12; Attempt++)
            {
                try
                {
                    Image = Build(Fs, Blocks);
                    return true;
                }
                catch (BfsNoSpaceException)
                {
                    if (!Growable)
                        return false;
                    // Grow and retry; this is only used when the caller did not
                    // specify an explicit volume size.
                    long Grow = Math.Max(1024, Blocks / 4);
                    Blocks += Grow;
                    if (Blocks * BlockSize > int.MaxValue)
                        return false;
                }
                catch (ArgumentOutOfRangeException)
                {
                    return false;
                }
            }
            return false;
        }

        private byte[] Build(LinuxFilesystem Fs, long Blocks)
        {
            if (Blocks * BlockSize > int.MaxValue)
                throw new BfsNoSpaceException("BFS image is too large for an in-memory build");

            NumBlocks = Blocks;
            BlockShift = (uint)Math.Log2(BlockSize);
            ComputeGeometry();

            int ReservedEnd = BitmapBlocks + 1 + LogSize;
            if (ReservedEnd >= NumBlocks)
                throw new BfsNoSpaceException("BFS volume is too small for the bitmap and journal");

            // log run must fit in one allocation group
            {
                long LogStartBlock = BitmapBlocks + 1;
                long GroupSize = 1L << AgShift;
                long Offset = LogStartBlock & (GroupSize - 1);
                if (Offset + LogSize > GroupSize)
                    throw new BfsNoSpaceException("BFS journal does not fit in the first allocation group");
            }

            Alloc = new Allocator(NumBlocks, AgShift, BlocksPerAg, BitmapBlocks, LogSize);
            Image = new byte[checked((int)(NumBlocks * BlockSize))];

            var Root = new Node
            {
                Path = "",
                NameBytes = Array.Empty<byte>(),
                Kind = NodeKind.Dir,
                Perm = Fs.Fs.Root.Mode & 0xFFF,
                Uid = Fs.Fs.Root.User,
                Gid = Fs.Fs.Root.Group,
                Created = Fs.Fs.Root.Created,
                Modified = Fs.Fs.Root.Modified
            };
            Root.Parent = Root;
            CopyXattrs(Fs.Fs.Root, Root);
            CollectChildren(Fs.Fs.Root, Root, "");

            // Check names first so a bad tree fails cleanly.
            PrepareNodeNames(Root);

            // Build small_data / external attribute node lists.
            var RegularNodes = new List<Node>();
            var AttrDirs = new List<Node>();
            var AttrFiles = new List<Node>();
            CollectNodes(Root, RegularNodes);
            PrepareAttributes(Root, AttrDirs, AttrFiles);

            // Allocate inode blocks up front: trees and inodes refer to each other
            // by block number.
            foreach (var Node in RegularNodes)
                Node.InodeRun = AllocateInodeBlock();
            foreach (var Dir in AttrDirs)
                Dir.InodeRun = AllocateInodeBlock();
            foreach (var File in AttrFiles)
                File.InodeRun = AllocateInodeBlock();

            // Link attribute directories back into their owner inodes:
            // Node.AttrDir already points at the AttrDir instance whose InodeRun
            // was allocated above.

            // Directory B+trees.
            foreach (var Node in RegularNodes)
            {
                if (Node.Kind == NodeKind.Dir)
                    BuildDirectoryTree(Node);
            }
            foreach (var Dir in AttrDirs)
                BuildAttrDirectoryTree(Dir);

            // File data, long symlinks and attribute values.
            foreach (var Node in RegularNodes)
            {
                if (Node.Kind == NodeKind.File)
                    Node.Stream = BuildDataStream(Node.Content ?? Array.Empty<byte>());
            }
            // Symlink targets are stored as UTF-8 bytes; short links live in the
            // inode union, longer targets use the data stream.
            foreach (var Node in RegularNodes)
            {
                if (Node.Kind != NodeKind.SymLink)
                    continue;
                byte[] Target = Node.ShortTarget ?? Array.Empty<byte>();
                if (Target.Length < ShortSymlinkSize)
                    Node.Stream = null;
                else
                    Node.Stream = BuildDataStream(Target);
            }
            foreach (var File in AttrFiles)
                File.Stream = BuildDataStream(File.Content ?? Array.Empty<byte>());

            // Write all inode blocks.
            foreach (var Node in RegularNodes)
                WriteInodeBlock(Node);
            foreach (var Dir in AttrDirs)
                WriteInodeBlock(Dir);
            foreach (var File in AttrFiles)
                WriteInodeBlock(File);

            WriteBitmaps();
            WriteSuperBlock(Root.InodeRun);

            return Image;
        }

        private void ComputeGeometry()
        {
            int BitsPerBlock = (int)(BlockSize * 8);
            int Bitmap = (int)((NumBlocks + BitsPerBlock - 1) / BitsPerBlock);
            int BitmapPerGroup = 1;
            int Shift = 13;

            for (int I = 8192; I < BitsPerBlock; I *= 2)
                Shift++;

            while (true)
            {
                int Groups = (Bitmap + BitmapPerGroup - 1) / BitmapPerGroup;
                if (Groups > 56)
                {
                    if (Shift == 16)
                        break;
                    Shift++;
                    BitmapPerGroup *= 2;
                }
                else
                    break;
            }

            BitmapBlocks = Bitmap;
            BlocksPerAg = BitmapPerGroup;
            AgShift = Shift;
            NumAgs = (int)((NumBlocks + (1L << AgShift) - 1) >> AgShift);

            long VolumeBytes = NumBlocks * BlockSize;
            LogSize = 2048;
            if (NumBlocks <= 20480)
                LogSize = 512;
            if (VolumeBytes > 1024L * 1024 * 1024)
                LogSize = 4096;
        }

        private BlockRun AllocateInodeBlock()
        {
            // Inodes occupy one block each.
            return Alloc.AllocateContiguous(1);
        }

        private void CopyXattrs(FilesystemItem Item, Node Node)
        {
            if (Item.Xattrs == null)
                return;
            foreach (var X in Item.Xattrs)
            {
                if (X.Key == null || X.Value == null)
                    continue;
                Node.Xattrs[X.Key] = X.Value;
            }
        }

        private static string ShortName(string Filename)
        {
            if (String.IsNullOrEmpty(Filename))
                return "";
            int Pos = Filename.LastIndexOf('/');
            string Name = (Pos >= 0) ? Filename.Substring(Pos + 1) : Filename;
            return Name;
        }

        private void CollectChildren(Dir Dir, Node Parent, string ParentPath)
        {
            var Seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Dir.Items)
            {
                string Name = ShortName(Item.Filename);
                if ((Name.Length == 0) || (Name == ".") || (Name == "..") ||
                    (Name.IndexOf('\0') >= 0) || (Name.IndexOf('/') >= 0))
                    throw new InvalidOperationException("BFS: invalid file name '" + Item.Filename + "'");
                if (!Seen.Add(Name))
                    throw new InvalidOperationException("BFS: duplicate name '" + Name + "' in " + (ParentPath.Length == 0 ? "/" : ParentPath));

                byte[] NameBytes = Encoding.UTF8.GetBytes(Name);
                if ((NameBytes.Length == 0) || (NameBytes.Length > 255))
                    throw new InvalidOperationException("BFS: name is too long: '" + Name + "'");

                string ChildPath = ParentPath + "/" + Name;
                var Child = new Node
                {
                    Path = ChildPath,
                    NameBytes = NameBytes,
                    Parent = Parent,
                    Perm = Item.Mode & 0xFFF,
                    Uid = Item.User,
                    Gid = Item.Group,
                    Created = Item.Created,
                    Modified = Item.Modified
                };
                CopyXattrs(Item, Child);

                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Child.Kind = NodeKind.Dir;
                        Parent.Children.Add(Child);
                        CollectChildren((Dir)Item, Child, ChildPath);
                        continue;
                    case FilesystemItemType.File:
                        Child.Kind = NodeKind.File;
                        Child.Content = ((File)Item).Content ?? Array.Empty<byte>();
                        break;
                    case FilesystemItemType.SymLink:
                        Child.Kind = NodeKind.SymLink;
                        Child.ShortTarget = Encoding.UTF8.GetBytes(((SymLink)Item).Target ?? "");
                        break;
                    case FilesystemItemType.Character:
                        Child.Kind = NodeKind.Char;
                        Child.Major = ((FChar)Item).Major;
                        Child.Minor = ((FChar)Item).Minor;
                        break;
                    case FilesystemItemType.Block:
                        Child.Kind = NodeKind.Block;
                        Child.Major = ((FBlock)Item).Major;
                        Child.Minor = ((FBlock)Item).Minor;
                        break;
                    case FilesystemItemType.Fifo:
                        Child.Kind = NodeKind.Fifo;
                        break;
                    case FilesystemItemType.Socket:
                        Child.Kind = NodeKind.Socket;
                        break;
                    default:
                        throw new InvalidOperationException("BFS: unsupported item type " + Item.ItemType);
                }
                Parent.Children.Add(Child);
            }
        }

        private static void PrepareNodeNames(Node Node)
        {
            if ((Node.NameBytes != null) && (Node.NameBytes.Length > 255))
                throw new InvalidOperationException("BFS: name is too long");
            foreach (var Child in Node.Children)
                PrepareNodeNames(Child);
        }

        private static void CollectNodes(Node Node, List<Node> Result)
        {
            Result.Add(Node);
            foreach (var Child in Node.Children)
                CollectNodes(Child, Result);
        }

        private void PrepareAttributes(Node Node)
        {
            var Dirs = new List<Node>();
            var Files = new List<Node>();
            PrepareAttributes(Node, Dirs, Files);
        }

        private void PrepareAttributes(Node Node, List<Node> AttrDirs, List<Node> AttrFiles)
        {
            {
                int Limit = (int)BlockSize - InodeFixedSize;
                int Used = 0;
                if (Node.Path.Length > 0)
                {
                    Used += 8 + 1 + 3 + Node.NameBytes.Length + 1;
                    Node.SmallData.Add(new SmallDatum
                    {
                        Type = FileNameType,
                        Name = new byte[] { 0x13 },
                        Value = Node.NameBytes
                    });
                }

                var External = new List<KeyValuePair<byte[], byte[]>>();
                var Names = new List<string>(Node.Xattrs.Keys);
                Names.Sort(StringComparer.Ordinal);
                foreach (var Name in Names)
                {
                    byte[] Value = Node.Xattrs[Name];
                    byte[] NameBytes = Encoding.UTF8.GetBytes(Name);
                    if ((NameBytes.Length == 0) || (NameBytes.Length > 255) ||
                        (Name.IndexOf('\0') >= 0))
                        throw new InvalidOperationException("BFS: invalid attribute name '" + Name + "'");

                    long EntrySize = 8L + NameBytes.Length + 3 + Value.Length + 1;
                    if ((Value.Length <= 65535) && (EntrySize <= Limit - Used) && (EntrySize <= Limit))
                    {
                        Node.SmallData.Add(new SmallDatum
                        {
                            Type = XattrType,
                            Name = NameBytes,
                            Value = Value
                        });
                        Used += (int)EntrySize;
                    }
                    else
                    {
                        External.Add(new KeyValuePair<byte[], byte[]>(NameBytes, Value));
                    }
                }

                if (External.Count > 0)
                {
                    var AttrDir = new Node
                    {
                        Path = Node.Path + "\0attrs",
                        NameBytes = Array.Empty<byte>(),
                        Kind = NodeKind.AttrDir,
                        Parent = Node,
                        Perm = 0666,
                        Uid = Node.Uid,
                        Gid = Node.Gid,
                        Created = Node.Created,
                        Modified = Node.Modified
                    };
                    foreach (var Pair in External)
                    {
                        var AttrFile = new Node
                        {
                            Path = Node.Path + "\0attr:" + Encoding.UTF8.GetString(Pair.Key),
                            NameBytes = Pair.Key,
                            Kind = NodeKind.AttrFile,
                            Parent = AttrDir,
                            Perm = 0666,
                            Uid = Node.Uid,
                            Gid = Node.Gid,
                            Created = Node.Created,
                            Modified = Node.Modified,
                            Content = Pair.Value,
                            AttrType = XattrType
                        };
                        AttrDir.Children.Add(AttrFile);
                        AttrFiles.Add(AttrFile);
                    }
                    Node.AttrDir = AttrDir;
                    AttrDirs.Add(AttrDir);
                }
            }

            foreach (var Child in Node.Children)
                PrepareAttributes(Child, AttrDirs, AttrFiles);
        }

        private void BuildDirectoryTree(Node Dir)
        {
            var Entries = new List<(byte[] Key, long Value)>();
            if (Dir.Kind == NodeKind.Dir)
            {
                Entries.Add((Encoding.ASCII.GetBytes("."), Dir.InodeRun.ToBlock(AgShift)));
                long ParentBlock = (Dir.Parent != null && Dir.Parent.Kind == NodeKind.Dir)
                    ? Dir.Parent.InodeRun.ToBlock(AgShift)
                    : Dir.InodeRun.ToBlock(AgShift);
                Entries.Add((Encoding.ASCII.GetBytes(".."), ParentBlock));
            }

            foreach (var Child in Dir.Children)
                Entries.Add((Child.NameBytes, Child.InodeRun.ToBlock(AgShift)));

            byte[] Tree = BuildTree(Entries);
            Dir.Stream = BuildDataStream(Tree);
        }

        private void BuildAttrDirectoryTree(Node AttrDir)
        {
            var Entries = new List<(byte[] Key, long Value)>();
            foreach (var Child in AttrDir.Children)
                Entries.Add((Child.NameBytes, Child.InodeRun.ToBlock(AgShift)));
            byte[] Tree = BuildTree(Entries);
            AttrDir.Stream = BuildDataStream(Tree);
        }

        private void WriteInodeBlock(Node Node)
        {
            var Buf = new byte[BlockSize];
            uint Mode = MakeMode(Node);
            uint Flags = InodeInUse | ((Node.Kind == NodeKind.SymLink && Node.Stream != null) ? InodeLongSymlink : 0);

            WriteU32(Buf, 0, InodeMagic);
            WriteRun(Buf, 4, Node.InodeRun);
            WriteU32(Buf, 12, Node.Uid);
            WriteU32(Buf, 16, Node.Gid);
            WriteU32(Buf, 20, Mode);
            WriteU32(Buf, 24, Flags);
            WriteI64(Buf, 28, ToInodeTime(Node.Created));
            WriteI64(Buf, 36, ToInodeTime(Node.Modified));

            Node ParentNode = Node.Parent ?? Node;
            WriteRun(Buf, 44, ParentNode.InodeRun);
            WriteRun(Buf, 52, (Node.AttrDir != null) ? Node.AttrDir.InodeRun : default);
            WriteU32(Buf, 60, Node.AttrType);
            WriteU32(Buf, 64, BlockSize);
            WriteU32(Buf, 68, ((Node.Kind == NodeKind.Char) || (Node.Kind == NodeKind.Block))
                ? (((Node.Major & 0xFFFF) << 16) | (Node.Minor & 0xFFFF)) : 0u);

            if (Node.Kind == NodeKind.SymLink && Node.Stream == null)
            {
                byte[] Target = Node.ShortTarget ?? Array.Empty<byte>();
                if (Target.Length >= ShortSymlinkSize)
                    throw new InvalidOperationException("BFS: short symlink is too long");
                Buffer.BlockCopy(Target, 0, Buf, 72, Target.Length);
                // remaining bytes are already zero (NUL terminator)
            }
            else if (Node.Stream != null)
            {
                WriteStream(Buf, 72, Node.Stream);
            }

            WriteI64(Buf, 216, ToInodeTime(Node.Modified));

            // small_data entries
            int Pos = InodeFixedSize;
            foreach (var Datum in Node.SmallData)
            {
                int Size = 8 + Datum.Name.Length + 3 + Datum.Value.Length + 1;
                if (Pos + Size > Buf.Length)
                    throw new InvalidOperationException("BFS: small_data overflow");
                WriteU32(Buf, Pos, Datum.Type);
                WriteU16(Buf, Pos + 4, (ushort)Datum.Name.Length);
                WriteU16(Buf, Pos + 6, (ushort)Datum.Value.Length);
                Buffer.BlockCopy(Datum.Name, 0, Buf, Pos + 8, Datum.Name.Length);
                // next 3 bytes are zero padding
                Buffer.BlockCopy(Datum.Value, 0, Buf, Pos + 8 + Datum.Name.Length + 3, Datum.Value.Length);
                // trailing NUL byte is zero
                Pos += Size;
            }

            long Offset = Node.InodeRun.ToBlock(AgShift) * BlockSize;
            Buffer.BlockCopy(Buf, 0, Image, checked((int)Offset), (int)BlockSize);
        }

        private static uint MakeMode(Node Node)
        {
            switch (Node.Kind)
            {
                case NodeKind.Dir: return StrIndex | IfDir | Node.Perm;
                case NodeKind.File: return IfReg | Node.Perm;
                case NodeKind.SymLink: return IfLnk | Node.Perm;
                case NodeKind.Char: return IfChr | Node.Perm;
                case NodeKind.Block: return IfBlk | Node.Perm;
                case NodeKind.Fifo: return IfFifo | Node.Perm;
                case NodeKind.Socket: return IfSock | Node.Perm;
                case NodeKind.AttrDir: return ExtAttrDir | StrIndex | IfDir | Node.Perm;
                case NodeKind.AttrFile: return ExtAttr | IfReg | Node.Perm;
                default: return IfReg | Node.Perm;
            }
        }

        private static long ToInodeTime(DateTime Time)
        {
            if (Time == DateTime.MinValue)
                return 0;
            DateTime Utc = (Time.Kind == DateTimeKind.Utc) ? Time : Time.ToUniversalTime();
            var Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            long Seconds = (long)(Utc - Epoch).TotalSeconds;
            if (Seconds <= 0)
                return 0;
            return Seconds << 16;
        }

        private void WriteStream(byte[] Buf, int Offset, StreamInfo Stream)
        {
            for (int I = 0; I < MaxDirectRuns; I++)
                WriteRun(Buf, Offset + I * 8, Stream.Direct[I]);
            WriteI64(Buf, Offset + 96, Stream.MaxDirect);
            WriteRun(Buf, Offset + 104, Stream.Indirect);
            WriteI64(Buf, Offset + 112, Stream.MaxIndirect);
            WriteRun(Buf, Offset + 120, Stream.DoubleIndirect);
            WriteI64(Buf, Offset + 128, Stream.MaxDouble);
            WriteI64(Buf, Offset + 136, Stream.Size);
        }

        private StreamInfo BuildDataStream(byte[] Content)
        {
            var DS = new StreamInfo { Size = Content.Length };
            if (Content.Length == 0)
                return DS;

            long TotalBlocks = ((long)Content.Length + BlockSize - 1) / BlockSize;
            long Remaining = TotalBlocks;
            long ContentPos = 0;

            // Direct runs.
            for (int I = 0; (I < MaxDirectRuns) && (Remaining > 0); I++)
            {
                BlockRun Run = Alloc.AllocateRun(Remaining, MaxRunBlocks);
                DS.Direct[I] = Run;
                DS.MaxDirect += (long)Run.Length * BlockSize;
                WriteRunFromContent(Run, Content, ref ContentPos);
                Remaining -= Run.Length;
            }
            if (Remaining <= 0)
                return DS;

            // Indirect array: BFS allocates up to NUM_ARRAY_BLOCKS pointer blocks.
            int RunsPerBlock = (int)(BlockSize / 8);
            BlockRun Indirect = Alloc.AllocateContiguous(NumArrayBlocks);
            DS.Indirect = Indirect;
            DS.MaxIndirect = DS.MaxDirect;
            var IndirectPointers = new byte[NumArrayBlocks * BlockSize];
            int IndirectIndex = 0;
            int MaxIndirectRuns = NumArrayBlocks * RunsPerBlock;
            while ((Remaining > 0) && (IndirectIndex < MaxIndirectRuns))
            {
                BlockRun Run = Alloc.AllocateRun(Remaining, MaxRunBlocks);
                WriteRunAt(IndirectPointers, IndirectIndex * 8, Run);
                IndirectIndex++;
                DS.MaxIndirect += (long)Run.Length * BlockSize;
                WriteRunFromContent(Run, Content, ref ContentPos);
                Remaining -= Run.Length;
            }
            WriteBytesAtRun(Indirect, IndirectPointers, 0, IndirectPointers.Length);
            if (Remaining <= 0)
                return DS;

            // Double-indirect range.
            int BaseLength = (BlockSize > 4096) ? 1 : (int)(4096 / BlockSize);
            BlockRun DoubleIndirect = Alloc.AllocateContiguous(BaseLength);
            DS.DoubleIndirect = DoubleIndirect;
            DS.MaxDouble = DS.MaxIndirect;
            var TopPointers = new byte[BaseLength * BlockSize];
            int TopEntries = BaseLength * RunsPerBlock;
            int SubEntries = BaseLength * RunsPerBlock;
            bool Done = false;

            for (int TopIndex = 0; (TopIndex < TopEntries) && (Remaining > 0) && !Done; TopIndex++)
            {
                BlockRun SubArray = Alloc.AllocateContiguous(BaseLength);
                WriteRunAt(TopPointers, TopIndex * 8, SubArray);
                var SubPointers = new byte[BaseLength * BlockSize];

                for (int SubIndex = 0; (SubIndex < SubEntries) && (Remaining > 0); SubIndex++)
                {
                    BlockRun Run = Alloc.AllocateContiguous(BaseLength);
                    WriteRunAt(SubPointers, SubIndex * 8, Run);
                    WriteRunFromContent(Run, Content, ref ContentPos);
                    DS.MaxDouble += (long)BaseLength * BlockSize;
                    long UsedBlocks = Math.Min(Remaining, BaseLength);
                    Remaining -= UsedBlocks;
                    if (Remaining <= 0)
                    {
                        Done = true;
                        break;
                    }
                }

                WriteBytesAtRun(SubArray, SubPointers, 0, SubPointers.Length);
            }

            if (Remaining > 0)
                throw new BfsNoSpaceException("BFS file is too large for the double-indirect range");
            WriteBytesAtRun(DoubleIndirect, TopPointers, 0, TopPointers.Length);
            return DS;
        }

        private void WriteRunFromContent(BlockRun Run, byte[] Content, ref long ContentPos)
        {
            long Capacity = (long)Run.Length * BlockSize;
            long Left = Content.Length - ContentPos;
            int Count = (int)Math.Min(Capacity, Math.Max(0, Left));
            if (Count <= 0)
                return;
            long Offset = Run.ToBlock(AgShift) * BlockSize;
            Buffer.BlockCopy(Content, checked((int)ContentPos), Image, checked((int)Offset), Count);
            ContentPos += Count;
        }

        private void WriteBytesAtRun(BlockRun Run, byte[] Bytes, int SourceOffset, int Count)
        {
            if (Count > (long)Run.Length * BlockSize)
                throw new ArgumentOutOfRangeException(nameof(Count));
            long Offset = Run.ToBlock(AgShift) * BlockSize;
            Buffer.BlockCopy(Bytes, SourceOffset, Image, checked((int)Offset), Count);
        }

        private static void WriteRunAt(byte[] Buffer, int Offset, BlockRun Run)
        {
            WriteU32(Buffer, Offset, (uint)Run.Ag);
            WriteU16(Buffer, Offset + 4, Run.Start);
            WriteU16(Buffer, Offset + 6, Run.Length);
        }

        private byte[] BuildTree(List<(byte[] Key, long Value)> InputEntries)
        {
            var Entries = new List<(byte[] Key, long Value)>(InputEntries);
            Entries.Sort((A, B) => CompareKeys(A.Key, B.Key));
            for (int I = 1; I < Entries.Count; I++)
            {
                if (CompareKeys(Entries[I - 1].Key, Entries[I].Key) == 0)
                    throw new InvalidOperationException("BFS: duplicate tree key");
            }

            long NextNodeIndex = 0;
            long NewOffset()
            {
                long Offset = TreeNodeSize * (1 + NextNodeIndex);
                NextNodeIndex++;
                return Offset;
            }

            var AllNodes = new List<TreeNode>();
            var CurrentLevel = new List<TreeNode>();
            TreeNode Root;

            if (Entries.Count == 0)
            {
                var Leaf = new TreeNode { Offset = NewOffset(), MaxKey = Array.Empty<byte>() };
                AllNodes.Add(Leaf);
                CurrentLevel.Add(Leaf);
                Root = Leaf;
            }
            else
            {
                TreeNode LeafNode = null;
                int Count = 0;
                int AllKeyLength = 0;
                byte[] LastKey = Array.Empty<byte>();

                void FlushLeaf()
                {
                    if (LeafNode == null)
                        return;
                    LeafNode.MaxKey = LastKey;
                    AllNodes.Add(LeafNode);
                    CurrentLevel.Add(LeafNode);
                    LeafNode = null;
                    Count = 0;
                    AllKeyLength = 0;
                    LastKey = Array.Empty<byte>();
                }

                foreach (var Entry in Entries)
                {
                    if (Entry.Key == null || Entry.Key.Length == 0 || Entry.Key.Length > 256)
                        throw new InvalidOperationException("BFS: invalid tree key length");
                    if (LeafNode == null)
                    {
                        LeafNode = new TreeNode { Offset = NewOffset() };
                    }
                    else if (!NodeFits(Count, AllKeyLength, Entry.Key.Length))
                    {
                        FlushLeaf();
                        LeafNode = new TreeNode { Offset = NewOffset() };
                    }
                    LeafNode.Keys.Add(Entry.Key);
                    LeafNode.Values.Add(Entry.Value);
                    Count++;
                    AllKeyLength += Entry.Key.Length;
                    LastKey = Entry.Key;
                }
                FlushLeaf();

                while (CurrentLevel.Count > 1)
                {
                    var Parents = new List<TreeNode>();
                    int Index = 0;
                    while (Index < CurrentLevel.Count)
                    {
                        int Remaining = CurrentLevel.Count - Index;
                        int MaxCount = MaxChildrenFor(CurrentLevel, Index, Remaining);
                        int Take = MaxCount;
                        if ((Remaining - Take == 1) && (Take > 2))
                            Take--;
                        if (Take < 2)
                            throw new InvalidOperationException("BFS: cannot build B+tree level");

                        var Parent = new TreeNode { Offset = NewOffset() };
                        for (int J = 0; J < Take - 1; J++)
                        {
                            var Child = CurrentLevel[Index + J];
                            Parent.Keys.Add(Child.MaxKey);
                            Parent.Values.Add(Child.Offset);
                            Parent.Children.Add(Child);
                        }
                        Parent.Children.Add(CurrentLevel[Index + Take - 1]);
                        Parent.MaxKey = CurrentLevel[Index + Take - 1].MaxKey;
                        Parents.Add(Parent);
                        Index += Take;
                    }

                    foreach (var Parent in Parents)
                        AllNodes.Add(Parent);
                    CurrentLevel = Parents;
                }

                Root = CurrentLevel[0];
            }

            // Link nodes on every level in order. Leaves are the first nodes in
            // AllNodes? No: parents were appended after leaves, so rebuild level
            // membership by depth from the root.
            var LevelsList = new List<List<TreeNode>>();
            void Gather(TreeNode Node, int Depth)
            {
                while (LevelsList.Count <= Depth)
                    LevelsList.Add(new List<TreeNode>());
                LevelsList[Depth].Add(Node);
                foreach (var Child in Node.Children)
                    Gather(Child, Depth + 1);
            }
            Gather(Root, 0);
            for (int Depth = 0; Depth < LevelsList.Count; Depth++)
            {
                var Level = LevelsList[Depth];
                // The depth-first gather gives left-to-right order for our tree.
                for (int I = 0; I < Level.Count; I++)
                {
                    Level[I].LeftLink = (I > 0) ? Level[I - 1].Offset : TreeNull;
                    Level[I].RightLink = (I + 1 < Level.Count) ? Level[I + 1].Offset : TreeNull;
                }
            }

            int LevelsCount = LevelsList.Count;
            int TotalSize = checked(TreeNodeSize * (int)(1 + NextNodeIndex));
            var Tree = new byte[TotalSize];
            WriteU32(Tree, 0, TreeMagic);
            WriteU32(Tree, 4, TreeNodeSize);
            WriteU32(Tree, 8, (uint)LevelsCount);
            WriteU32(Tree, 12, 0); // BPLUSTREE_STRING_TYPE
            WriteI64(Tree, 16, Root.Offset);
            WriteI64(Tree, 24, TreeNull);
            WriteI64(Tree, 32, TotalSize);

            foreach (var Node in AllNodes)
            {
                int BaseOffset = checked((int)Node.Offset);
                WriteI64(Tree, BaseOffset + 0, Node.LeftLink);
                WriteI64(Tree, BaseOffset + 8, Node.RightLink);
                WriteI64(Tree, BaseOffset + 16, (Node.Children.Count > 0) ? Node.Children[Node.Children.Count - 1].Offset : TreeNull);
                int KeyCount = Node.Keys.Count;
                int AllKeyLength = 0;
                foreach (var K in Node.Keys)
                    AllKeyLength += K.Length;
                WriteU16(Tree, BaseOffset + 24, (ushort)KeyCount);
                WriteU16(Tree, BaseOffset + 26, (ushort)AllKeyLength);
                int Cursor = BaseOffset + TreeNodeHeader;
                foreach (var K in Node.Keys)
                {
                    Buffer.BlockCopy(K, 0, Tree, Cursor, K.Length);
                    Cursor += K.Length;
                }
                int LengthsOffset = BaseOffset + ((TreeNodeHeader + AllKeyLength + 7) & ~7);
                int Cum = 0;
                for (int I = 0; I < KeyCount; I++)
                {
                    Cum += Node.Keys[I].Length;
                    WriteU16(Tree, LengthsOffset + I * 2, (ushort)Cum);
                }
                int ValuesOffset = LengthsOffset + KeyCount * 2;
                for (int I = 0; I < KeyCount; I++)
                    WriteI64(Tree, ValuesOffset + I * 8, Node.Values[I]);
            }
            return Tree;
        }

        private static int CompareKeys(byte[] A, byte[] B)
        {
            int Len = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Len; I++)
            {
                int Diff = A[I] - B[I];
                if (Diff != 0)
                    return Diff;
            }
            return A.Length - B.Length;
        }

        private static int Align8(int Value) => (Value + 7) & ~7;

        private static bool NodeFits(int Count, int AllKeyLength, int AddKeyLength)
        {
            int NewAll = AllKeyLength + AddKeyLength;
            return Align8(TreeNodeHeader + NewAll) + (Count + 1) * 10 < TreeNodeSize;
        }

        private static int MaxChildrenFor(List<TreeNode> Children, int Start, int MaxCount)
        {
            int Best = 1;
            int Sum = 0;
            for (int Count = 2; Count <= MaxCount; Count++)
            {
                // Parent with Count children has Count-1 keys: child 0..Count-2.
                Sum += Children[Start + Count - 2].MaxKey.Length;
                int Keys = Count - 1;
                if (Align8(TreeNodeHeader + Sum) + Keys * 10 < TreeNodeSize)
                    Best = Count;
                else
                    break;
            }
            return Best;
        }

        private void WriteBitmaps()
        {
            int BitsPerBlock = (int)(BlockSize * 8);
            long BitmapBytes = (long)BitmapBlocks * BlockSize;
            for (long Block = 0; Block < NumBlocks; Block++)
            {
                if (!Alloc.IsUsed(Block))
                    continue;

                long Group = Block >> AgShift;
                long OffsetInGroup = Block & ((1L << AgShift) - 1);
                long BitmapBlockInGroup = OffsetInGroup / BitsPerBlock;
                long BitInBlock = OffsetInGroup % BitsPerBlock;
                long PhysicalBitmapBlock = 1 + Group * BlocksPerAg + BitmapBlockInGroup;
                if (PhysicalBitmapBlock < 1 || PhysicalBitmapBlock >= BitmapBlocks + 1)
                    throw new BfsNoSpaceException("BFS bitmap block index is out of range");

                long ByteOffset = PhysicalBitmapBlock * BlockSize + (BitInBlock >> 3);
                int Bit = (int)(BitInBlock & 7);
                if (ByteOffset >= Image.Length)
                    throw new BfsNoSpaceException("BFS bitmap write out of range");
                Image[ByteOffset] |= (byte)(1 << Bit);
            }
        }

        private void WriteSuperBlock(BlockRun RootRun)
        {
            int S = 512;
            byte[] Buf = Image;
            byte[] Name = Encoding.UTF8.GetBytes(VolumeLabel);
            int NameLen = Math.Min(Name.Length, 31);
            Buffer.BlockCopy(Name, 0, Buf, S, NameLen);
            WriteU32(Buf, S + 0x20, Magic1);
            WriteU32(Buf, S + 0x24, ByteOrderLittle);
            WriteU32(Buf, S + 0x28, BlockSize);
            WriteU32(Buf, S + 0x2C, BlockShift);
            WriteI64(Buf, S + 0x30, NumBlocks);
            WriteI64(Buf, S + 0x38, Alloc.UsedCount);
            WriteU32(Buf, S + 0x40, BlockSize);
            WriteU32(Buf, S + 0x44, Magic2);
            WriteU32(Buf, S + 0x48, (uint)BlocksPerAg);
            WriteU32(Buf, S + 0x4C, (uint)AgShift);
            WriteU32(Buf, S + 0x50, (uint)NumAgs);
            WriteU32(Buf, S + 0x54, DiskClean);

            long LogStartBlock = BitmapBlocks + 1;
            BlockRun LogRun = new BlockRun
            {
                Ag = (int)(LogStartBlock >> AgShift),
                Start = (ushort)(LogStartBlock & ((1L << AgShift) - 1)),
                Length = (ushort)LogSize
            };
            WriteRun(Buf, S + 0x58, LogRun);
            WriteI64(Buf, S + 0x60, LogStartBlock);
            WriteI64(Buf, S + 0x68, LogStartBlock);
            WriteU32(Buf, S + 0x70, Magic3);
            WriteRun(Buf, S + 0x74, RootRun);
            // indices run is left zero; Haiku treats absent indices as optional.
        }

        private static void WriteRun(byte[] Buffer, int Offset, BlockRun Run)
        {
            WriteU32(Buffer, Offset, (uint)Run.Ag);
            WriteU16(Buffer, Offset + 4, Run.Start);
            WriteU16(Buffer, Offset + 6, Run.Length);
        }

        private static void WriteU16(byte[] Buffer, int Offset, ushort Value) =>
            BinaryPrimitives.WriteUInt16LittleEndian(Buffer.AsSpan(Offset), Value);
        private static void WriteU32(byte[] Buffer, int Offset, uint Value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(Buffer.AsSpan(Offset), Value);
        private static void WriteI64(byte[] Buffer, int Offset, long Value) =>
            BinaryPrimitives.WriteInt64LittleEndian(Buffer.AsSpan(Offset), Value);
    }
}
