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
    /// Builds a fresh AtheOS / Syllable AFS volume: 1024-byte blocks, superblock
    /// at byte 1024, boot-loader reserved area, allocation bitmap, 2048-block
    /// journal area, root/index/deleted-files inodes, directory B+trees,
    /// direct data runs, SmallData/attribute-directory xattrs, symlinks and
    /// FIFOs. Writer output uses a clean journal (valid log blocks = 0).
    /// </summary>
    public sealed class AfsWriter : Writer
    {
        private const int BlockSize = 1024;
        private const int BlockShift = 10;
        private const int BlockPerGroup = BlockSize * 8; // 8192
        private const int AllocGrpShift = 23; // 8192 * 1024
        private const int BitmapStartConst = 34; // 32 boot blocks + boot + superblock
        private const int LogBlockCount = 2048;
        private const int BootLoaderBlocks = 32;
        private const int MinBlocks = 3000;
        private const int MaxBlocks = 12 * BlockPerGroup; // direct runs cover at most 12 groups
        private const int LargeVolumeThreshold = 8 * BlockPerGroup + 4; // 65540
        private const long NullValue = AfsFormat.NullValue;

        private static readonly DateTime UnixEpoch =
            new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly UTF8Encoding StrictUtf8 =
            new UTF8Encoding(false, true);

        private sealed class WAttr
        {
            public string Name;
            public byte[] NameBytes;
            public byte[] Value;
            public int Type;
        }

        private sealed class WNode
        {
            public string Name;
            public byte[] NameBytes;
            public FilesystemItemType Type;
            public int Mode;
            public int Uid;
            public int Gid;
            public long CreateTime;
            public long ModifyTime;
            public int Flags;
            public int IndexType;
            public byte[] Content;
            public bool IsDirectory => Type == FilesystemItemType.Directory;
            public readonly List<WNode> Children = new List<WNode>();
            public readonly List<WAttr> Attrs = new List<WAttr>();
            public WNode AttrDir;
            public WNode InodeParent;
            public int InodeBlock = -1;
            public AfsBlockRun ParentRun = new AfsBlockRun();
            public AfsBlockRun AttribDirRun = new AfsBlockRun();
            public AfsDataStream Stream = new AfsDataStream();
            public long DataSize;
        }

        private sealed class Plan
        {
            public WNode Root;
            public readonly List<WNode> AllNodes = new List<WNode>();
            public long InodeBlocksAdditional;
            public long DataBlocks;
            public long TotalAdditional => InodeBlocksAdditional + DataBlocks;
        }

        private sealed class Layout
        {
            public int NumBlocks;
            public int BitmapBlocks;
            public int BitmapStart;
            public int LogStart;
            public int LogEnd;
            public int RootBlock;
            public int IndexBlock;
            public int DeletedBlock;
            public bool LargeSpecial;
            public long FixedBlocks;
        }

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            try
            {
                return TryPlan(Fs, out var Plan) &&
                    TryResolveLayout(Fs, Plan, out _, out _);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryPlan(LinuxFilesystem Fs, out Plan Plan)
        {
            Plan = null;
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            var P = new Plan();
            var Root = new WNode
            {
                Name = "",
                NameBytes = Array.Empty<byte>(),
                Type = FilesystemItemType.Directory,
                Mode = AfsFormat.IDir | ((int)Fs.Fs.Root.Mode & 0xFFF),
                Flags = AfsFormat.InfUsed | AfsFormat.InfAttributes | AfsFormat.InfLogged,
                IndexType = AfsFormat.KeyTypeString,
                Content = Array.Empty<byte>()
            };
            if (!TrySetOwner(Root, Fs.Fs.Root.User, Fs.Fs.Root.Group))
                return false;
            Root.CreateTime = ToMicroseconds(Fs.Fs.Root.Created);
            Root.ModifyTime = ToMicroseconds(Fs.Fs.Root.Modified);
            if (!TryBuildAttrs(Fs.Fs.Root.Xattrs, Root.Attrs))
                return false;
            long RootAttrSize = 0;
            foreach (var Attr in Root.Attrs)
                RootAttrSize += 8L + Attr.NameBytes.Length + Attr.Value.Length;
            if ((Root.Attrs.Count > 0) &&
                (RootAttrSize > BlockSize - AfsInode.StructSize) &&
                !BuildAttributeDirectory(Root))
                return false;
            if (!TryBuildChildren(Fs.Fs.Root, Root, 0))
                return false;

            P.Root = Root;
            var Seen = new HashSet<WNode>();
            CollectNodes(Root, P, Seen);
            if ((P.AllNodes.Count == 0) || (P.AllNodes[0] != Root))
                return false;
            P.InodeBlocksAdditional = P.AllNodes.Count - 1;

            long DataBlocks = 0;
            foreach (var Node in P.AllNodes)
            {
                if (Node.IsDirectory)
                {
                    if (Node.Children.Count == 0)
                        continue;
                    var Entries = new List<AfsBTreeEntry>(Node.Children.Count);
                    foreach (var Child in Node.Children)
                        Entries.Add(new AfsBTreeEntry(Child.NameBytes, 0));
                    AfsBTreePlan Tree = AfsBTree.BuildPlan(Entries);
                    if (Tree == null)
                        return false;
                    DataBlocks += (Tree.Size + BlockSize - 1) / BlockSize;
                }
                else
                {
                    long Len = (Node.Content == null) ? 0 : Node.Content.LongLength;
                    DataBlocks += (Len + BlockSize - 1) / BlockSize;
                }
            }
            P.DataBlocks = DataBlocks;
            Plan = P;
            return true;
        }

        private static bool TryBuildChildren(Dir Dir, WNode Parent, int Depth)
        {
            if (Depth > 64)
                return false;
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Dir.Items)
            {
                string Name = Item.ShortFilename ?? "";
                if ((Name.Length == 0) || (Name == ".") || (Name == "..") ||
                    (Name.IndexOf('/') >= 0) || (Name.IndexOf('\0') >= 0))
                    return false;
                if (!AfsFormat.TryEncodeName(Name, out byte[] NameBytes) ||
                    (NameBytes.Length == 0) || (NameBytes.Length > 255))
                    return false;
                if (!Names.Add(Name))
                    return false;

                var Node = new WNode
                {
                    Name = Name,
                    NameBytes = NameBytes,
                    InodeParent = Parent
                };
                int Perm = (int)Item.Mode & 0xFFF;
                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Node.Type = FilesystemItemType.Directory;
                        Node.Mode = AfsFormat.IDir | Perm;
                        Node.Flags = AfsFormat.InfUsed | AfsFormat.InfLogged;
                        Node.IndexType = AfsFormat.KeyTypeString;
                        Node.Content = Array.Empty<byte>();
                        break;
                    case FilesystemItemType.File:
                        Node.Type = FilesystemItemType.File;
                        Node.Mode = AfsFormat.IReg | Perm;
                        Node.Flags = AfsFormat.InfUsed;
                        Node.IndexType = 0;
                        Node.Content = ((NyaFs.Filesystem.Universal.Items.File)Item).Content
                            ?? Array.Empty<byte>();
                        break;
                    case FilesystemItemType.SymLink:
                        Node.Type = FilesystemItemType.SymLink;
                        Node.Mode = AfsFormat.ILnk | Perm;
                        Node.Flags = AfsFormat.InfUsed;
                        Node.IndexType = 0;
                        try
                        {
                            Node.Content = StrictUtf8.GetBytes(
                                ((NyaFs.Filesystem.Universal.Items.SymLink)Item).Target ?? "");
                        }
                        catch
                        {
                            return false;
                        }
                        break;
                    case FilesystemItemType.Fifo:
                        Node.Type = FilesystemItemType.Fifo;
                        Node.Mode = AfsFormat.IFifo | Perm;
                        Node.Flags = AfsFormat.InfUsed;
                        Node.IndexType = 0;
                        Node.Content = Array.Empty<byte>();
                        break;
                    default:
                        return false;
                }
                if (!TrySetOwner(Node, Item.User, Item.Group))
                    return false;
                Node.CreateTime = ToMicroseconds(Item.Created);
                Node.ModifyTime = ToMicroseconds(Item.Modified);
                if (!TryBuildAttrs(Item.Xattrs, Node.Attrs))
                    return false;
                Parent.Children.Add(Node);
                if (Node.Type == FilesystemItemType.Directory)
                {
                    var ChildDir = (Dir)Item;
                    if (!TryBuildChildren(ChildDir, Node, Depth + 1))
                        return false;
                }
            }

            Parent.Children.Sort((A, B) => AfsBTree.CompareKeys(A.NameBytes, B.NameBytes));
            foreach (var Child in Parent.Children)
            {
                if (Child.Attrs.Count == 0)
                    continue;
                long SmallSize = 0;
                foreach (var Attr in Child.Attrs)
                    SmallSize += 8L + Attr.NameBytes.Length + Attr.Value.Length;
                if (SmallSize <= BlockSize - AfsInode.StructSize)
                    continue;
                if (!BuildAttributeDirectory(Child))
                    return false;
            }
            return true;
        }

        private static bool BuildAttributeDirectory(WNode Owner)
        {
            var Dir = new WNode
            {
                Name = "",
                NameBytes = Array.Empty<byte>(),
                Type = FilesystemItemType.Directory,
                Mode = AfsFormat.IDir | 0x1FF,
                Uid = Owner.Uid,
                Gid = Owner.Gid,
                CreateTime = Owner.CreateTime,
                ModifyTime = Owner.ModifyTime,
                Flags = AfsFormat.InfUsed | AfsFormat.InfAttributes | AfsFormat.InfLogged,
                IndexType = AfsFormat.KeyTypeString,
                InodeParent = null,
                Content = Array.Empty<byte>()
            };
            foreach (var Attr in Owner.Attrs)
            {
                var AttrNode = new WNode
                {
                    Name = Attr.Name,
                    NameBytes = Attr.NameBytes,
                    Type = FilesystemItemType.File,
                    Mode = AfsFormat.IReg | 0x1FF,
                    Uid = Owner.Uid,
                    Gid = Owner.Gid,
                    CreateTime = Owner.CreateTime,
                    ModifyTime = Owner.ModifyTime,
                    Flags = AfsFormat.InfUsed | AfsFormat.InfLogged,
                    IndexType = Attr.Type,
                    Content = Attr.Value,
                    InodeParent = Dir
                };
                Dir.Children.Add(AttrNode);
            }
            Dir.Children.Sort((A, B) => AfsBTree.CompareKeys(A.NameBytes, B.NameBytes));
            Owner.AttrDir = Dir;
            return true;
        }

        private static void CollectNodes(WNode Node, Plan Plan, HashSet<WNode> Seen)
        {
            if (!Seen.Add(Node))
                return;
            Plan.AllNodes.Add(Node);
            if (Node.AttrDir != null)
            {
                // AttrDir is a directory whose children are the attribute files;
                // it is not in Node.Children.
                if (Seen.Add(Node.AttrDir))
                {
                    Plan.AllNodes.Add(Node.AttrDir);
                    foreach (var AttrNode in Node.AttrDir.Children)
                    {
                        if (Seen.Add(AttrNode))
                            Plan.AllNodes.Add(AttrNode);
                    }
                }
            }
            foreach (var Child in Node.Children)
                CollectNodes(Child, Plan, Seen);
        }

        private static bool TrySetOwner(WNode Node, uint User, uint Group)
        {
            if ((User > Int32.MaxValue) || (Group > Int32.MaxValue))
                return false;
            Node.Uid = (int)User;
            Node.Gid = (int)Group;
            return true;
        }

        private static bool TryBuildAttrs(Dictionary<string, byte[]> Xattrs,
            List<WAttr> Result)
        {
            if (Xattrs == null)
                return true;
            foreach (var Pair in Xattrs)
            {
                string Name = Pair.Key ?? "";
                if ((Name.Length == 0) || (Name.IndexOf('\0') >= 0))
                    return false;
                if (!AfsFormat.TryEncodeName(Name, out byte[] NameBytes) ||
                    (NameBytes.Length == 0) || (NameBytes.Length > 255))
                    return false;
                byte[] Value = Pair.Value ?? Array.Empty<byte>();
                Result.Add(new WAttr
                {
                    Name = Name,
                    NameBytes = NameBytes,
                    Value = Value,
                    Type = ChooseAttributeType(Value)
                });
            }
            Result.Sort((A, B) => AfsBTree.CompareKeys(A.NameBytes, B.NameBytes));
            return true;
        }

        private static int ChooseAttributeType(byte[] Value)
        {
            if ((Value == null) || (Value.Length == 0))
                return AfsFormat.KeyTypeNone;
            try
            {
                string Text = StrictUtf8.GetString(Value);
                if (Text.IndexOf('\0') < 0)
                    return AfsFormat.KeyTypeString;
            }
            catch
            {
            }
            if (Value.Length == 4)
                return AfsFormat.KeyTypeInt32;
            if (Value.Length == 8)
                return AfsFormat.KeyTypeInt64;
            return AfsFormat.KeyTypeNone;
        }

        private static long ToMicroseconds(DateTime Time)
        {
            try
            {
                long Ticks = Time.Ticks - UnixEpoch.Ticks;
                if (Ticks <= 0)
                    return 0;
                long Value = Ticks / 10;
                return Math.Min(Value, Int64.MaxValue / 2);
            }
            catch
            {
                return 0;
            }
        }

        private static bool TryResolveLayout(LinuxFilesystem Fs, Plan Plan,
            out Layout Layout, out string VolumeName)
        {
            Layout = null;
            VolumeName = Fs.GetFilesystemOption("afs", "name", "NYAAFS") ?? "NYAAFS";
            if (VolumeName.IndexOf('\0') >= 0)
                return false;
            if (!AfsFormat.TryEncodeName(VolumeName, out byte[] NameBytes) ||
                (NameBytes.Length > 31))
                return false;

            if (Fs.FsSize > 0)
            {
                if ((Fs.FsSize % BlockSize) != 0)
                    return false;
                long Count = Fs.FsSize / BlockSize;
                if ((Count < MinBlocks) || (Count > MaxBlocks))
                    return false;
                if (!TryLayoutForCount((int)Count, Plan, out Layout))
                    return false;
                return true;
            }

            string BlocksText = Fs.GetFilesystemOption("afs", "blocks", "4096") ?? "4096";
            if (!Int32.TryParse(BlocksText.Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int StartBlocks))
                return false;
            if ((StartBlocks < MinBlocks) || (StartBlocks > MaxBlocks))
                return false;
            int Candidate = StartBlocks;
            while (true)
            {
                if (TryLayoutForCount(Candidate, Plan, out Layout))
                    return true;
                if (Candidate >= MaxBlocks)
                    return false;
                long Next = (long)Candidate * 2L;
                if (Next > MaxBlocks)
                    Next = MaxBlocks;
                if (Next <= Candidate)
                    return false;
                Candidate = (int)Next;
            }
        }

        private static bool TryLayoutForCount(int NumBlocks, Plan Plan,
            out Layout Result)
        {
            Result = null;
            if ((NumBlocks < MinBlocks) || (NumBlocks > MaxBlocks))
                return false;
            int BitmapBlocks = (NumBlocks + BlockPerGroup - 1) / BlockPerGroup;
            int BitmapStart = BitmapStartConst;
            int LogStart = BitmapStart + BitmapBlocks;
            int LogEnd = LogStart + LogBlockCount;
            if (LogEnd > NumBlocks)
                return false;
            bool Large = NumBlocks >= LargeVolumeThreshold;
            int RootBlock;
            int IndexBlock;
            int DeletedBlock;
            if (!Large)
            {
                RootBlock = LogEnd;
                IndexBlock = LogEnd + 1;
                DeletedBlock = LogEnd + 2;
                if (DeletedBlock >= NumBlocks)
                    return false;
            }
            else
            {
                long BaseBlock = 8L * BlockPerGroup;
                if (BaseBlock + 2 >= NumBlocks)
                    return false;
                RootBlock = (int)BaseBlock;
                IndexBlock = RootBlock + 1;
                DeletedBlock = RootBlock + 2;
            }
            long Fixed = LogEnd + 3L;
            long Total = Fixed + Plan.TotalAdditional;
            if (Total > NumBlocks)
                return false;
            Result = new Layout
            {
                NumBlocks = NumBlocks,
                BitmapBlocks = BitmapBlocks,
                BitmapStart = BitmapStart,
                LogStart = LogStart,
                LogEnd = LogEnd,
                RootBlock = RootBlock,
                IndexBlock = IndexBlock,
                DeletedBlock = DeletedBlock,
                LargeSpecial = Large,
                FixedBlocks = Fixed
            };
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryPlan(Fs, out var Plan) ||
                !TryResolveLayout(Fs, Plan, out var Layout, out string VolumeName))
                throw new InvalidOperationException(
                    "AFS volume cannot hold this tree or has invalid options (minimum 3000 blocks, 1024-byte blocks, no devices/sockets)");

            int NumBlocks = Layout.NumBlocks;
            var Image = new byte[(long)NumBlocks * BlockSize];
            var Used = new bool[NumBlocks];
            for (int I = 0; I < Layout.LogEnd; I++)
                Used[I] = true;
            Used[Layout.RootBlock] = true;
            Used[Layout.IndexBlock] = true;
            Used[Layout.DeletedBlock] = true;

            int Cursor = Layout.LogEnd;
            Func<int, List<int>> Allocate = Count =>
            {
                var Blocks = new List<int>(Count);
                while (Blocks.Count < Count)
                {
                    while ((Cursor < NumBlocks) && Used[Cursor])
                        Cursor++;
                    if (Cursor >= NumBlocks)
                        return null;
                    Used[Cursor] = true;
                    Blocks.Add(Cursor);
                    Cursor++;
                }
                return Blocks;
            };

            Plan.Root.InodeBlock = Layout.RootBlock;
            foreach (var Node in Plan.AllNodes)
            {
                if (ReferenceEquals(Node, Plan.Root))
                    continue;
                var One = Allocate(1);
                if (One == null)
                    throw new InvalidOperationException("AFS volume is full");
                Node.InodeBlock = One[0];
            }

            foreach (var Node in Plan.AllNodes)
            {
                if (Node.InodeParent != null)
                    Node.ParentRun = MakeRun(Node.InodeParent.InodeBlock);
                else
                    Node.ParentRun = new AfsBlockRun();
                if (Node.AttrDir != null)
                    Node.AttribDirRun = MakeRun(Node.AttrDir.InodeBlock);
                else
                    Node.AttribDirRun = new AfsBlockRun();
            }

            foreach (var Node in Plan.AllNodes)
            {
                if (Node.IsDirectory)
                {
                    if (Node.Children.Count == 0)
                    {
                        Node.Stream = new AfsDataStream();
                        Node.DataSize = 0;
                        continue;
                    }
                    var Entries = new List<AfsBTreeEntry>(Node.Children.Count);
                    foreach (var Child in Node.Children)
                        Entries.Add(new AfsBTreeEntry(Child.NameBytes, Child.InodeBlock));
                    AfsBTreePlan Tree = AfsBTree.BuildPlan(Entries);
                    if (Tree == null)
                        throw new InvalidOperationException("AFS directory B-tree build failed");
                    byte[] Bytes = AfsBTree.Serialize(Tree);
                    int BlockCount = (Bytes.Length + BlockSize - 1) / BlockSize;
                    var Blocks = Allocate(BlockCount);
                    if (Blocks == null)
                        throw new InvalidOperationException("AFS volume is full");
                    WriteBlocks(Image, Blocks, Bytes);
                    Node.Stream = MakeDirectStream(Blocks, Bytes.Length);
                    if (Node.Stream == null)
                        throw new InvalidOperationException("AFS data stream needs more than 12 direct runs");
                    Node.DataSize = Bytes.Length;
                }
                else
                {
                    byte[] Content = Node.Content ?? Array.Empty<byte>();
                    if (Content.Length == 0)
                    {
                        Node.Stream = new AfsDataStream();
                        Node.DataSize = 0;
                        continue;
                    }
                    int BlockCount = (Content.Length + BlockSize - 1) / BlockSize;
                    var Blocks = Allocate(BlockCount);
                    if (Blocks == null)
                        throw new InvalidOperationException("AFS volume is full");
                    WriteBlocks(Image, Blocks, Content);
                    Node.Stream = MakeDirectStream(Blocks, Content.Length);
                    if (Node.Stream == null)
                        throw new InvalidOperationException("AFS data stream needs more than 12 direct runs");
                    Node.DataSize = Content.Length;
                }
            }

            foreach (var Node in Plan.AllNodes)
                WriteInode(Image, Node);

            WriteEmptyDirectoryInode(Image, Layout.IndexBlock);
            WriteEmptyDirectoryInode(Image, Layout.DeletedBlock);

            var Bitmap = new byte[Layout.BitmapBlocks * BlockSize];
            int TotalBits = Layout.BitmapBlocks * BlockSize * 8;
            for (int I = 0; I < TotalBits; I++)
            {
                bool Set = (I >= NumBlocks) || Used[I];
                if (!Set)
                    continue;
                int BlockIndex = I / (BlockSize * 8);
                int Bit = I % (BlockSize * 8);
                Bitmap[BlockIndex * BlockSize + Bit / 8] |= (byte)(1 << (Bit % 8));
            }
            for (int I = 0; I < Layout.BitmapBlocks; I++)
                Array.Copy(Bitmap, I * BlockSize,
                    Image, (Layout.BitmapStart + I) * BlockSize, BlockSize);

            long UsedCount = 0;
            for (int I = 0; I < NumBlocks; I++)
                if (Used[I])
                    UsedCount++;

            var Sb = new AfsSuperBlock
            {
                VolumeName = VolumeName,
                ByteOrder = 0,
                BlockSize = BlockSize,
                BlockShift = BlockShift,
                NumBlocks = NumBlocks,
                UsedBlocks = UsedCount,
                InodeSize = BlockSize,
                BlockPerGroup = BlockPerGroup,
                AllocGrpShift = AllocGrpShift,
                AllocGroupCount = Layout.BitmapBlocks,
                Flags = 0,
                LogBlock = new AfsBlockRun(Layout.LogStart / BlockPerGroup,
                    Layout.LogStart % BlockPerGroup, LogBlockCount),
                LogStart = Layout.LogStart,
                ValidLogBlocks = 0,
                LogSize = LogBlockCount,
                RootDir = MakeRun(Layout.RootBlock),
                DeletedFiles = MakeRun(Layout.DeletedBlock),
                IndexDir = MakeRun(Layout.IndexBlock),
                BootLoaderSize = BootLoaderBlocks
            };
            byte[] SuperBlock = new byte[1024];
            Sb.Write(SuperBlock);
            Array.Copy(SuperBlock, 0, Image, 1024, 1024);
            // Byte 0..1023 is the boot block and stays zero.
            FsData = Image;
        }

        private static AfsBlockRun MakeRun(int Block)
        {
            return new AfsBlockRun(Block / BlockPerGroup,
                Block % BlockPerGroup, 1);
        }

        private static void WriteBlocks(byte[] Image, List<int> Blocks,
            byte[] Bytes)
        {
            int Done = 0;
            foreach (int Block in Blocks)
            {
                int Count = Math.Min(BlockSize, Bytes.Length - Done);
                if (Count > 0)
                    Array.Copy(Bytes, Done, Image, Block * BlockSize, Count);
                Done += BlockSize;
            }
        }

        private static AfsDataStream MakeDirectStream(List<int> Blocks, long Size)
        {
            var Stream = new AfsDataStream { Size = Size };
            if ((Blocks == null) || (Blocks.Count == 0))
                return Stream;
            int RunIndex = 0;
            int Start = Blocks[0];
            int Len = 1;
            for (int I = 1; I <= Blocks.Count; I++)
            {
                bool Continue = false;
                if (I < Blocks.Count)
                {
                    int Prev = Blocks[I - 1];
                    int Cur = Blocks[I];
                    Continue = (Cur == Prev + 1) &&
                        ((Cur / BlockPerGroup) == (Start / BlockPerGroup)) &&
                        (Len < 0xFFFF);
                }
                if (Continue)
                {
                    Len++;
                    continue;
                }
                if (RunIndex >= AfsDataStream.DirectCount)
                    return null;
                Stream.Direct[RunIndex++] = new AfsBlockRun(
                    Start / BlockPerGroup, Start % BlockPerGroup, Len);
                if (I < Blocks.Count)
                {
                    Start = Blocks[I];
                    Len = 1;
                }
            }
            Stream.MaxDirectRange = Blocks.Count;
            Stream.MaxIndirectRange = 0;
            Stream.MaxDoubleIndirectRange = 0;
            return Stream;
        }

        private static void WriteInode(byte[] Image, WNode Node)
        {
            var Inode = new AfsInode
            {
                InodeNumber = MakeRun(Node.InodeBlock),
                Uid = Node.Uid,
                Gid = Node.Gid,
                Mode = Node.Mode,
                Flags = Node.Flags,
                LinkCount = 1,
                CreateTime = Node.CreateTime,
                ModifiedTime = Node.ModifyTime,
                Parent = Node.ParentRun ?? new AfsBlockRun(),
                AttribDir = Node.AttribDirRun ?? new AfsBlockRun(),
                IndexType = (uint)Node.IndexType,
                InodeSize = BlockSize,
                Data = Node.Stream ?? new AfsDataStream()
            };
            byte[] Block = new byte[BlockSize];
            Inode.Write(Block, BlockSize, false);

            if ((Node.AttrDir == null) && (Node.Attrs.Count > 0))
            {
                int Pos = AfsInode.SmallDataOffset;
                foreach (var Attr in Node.Attrs)
                {
                    int Need = 8 + Attr.NameBytes.Length + Attr.Value.Length;
                    if (Pos + Need > BlockSize)
                        throw new InvalidOperationException("AFS SmallData area overflow");
                    AfsFormat.WriteU32(Block, Pos, (uint)Attr.Type);
                    AfsFormat.WriteU16(Block, Pos + 4, Attr.NameBytes.Length);
                    AfsFormat.WriteU16(Block, Pos + 6, Attr.Value.Length);
                    Array.Copy(Attr.NameBytes, 0, Block, Pos + 8, Attr.NameBytes.Length);
                    Array.Copy(Attr.Value, 0, Block, Pos + 8 + Attr.NameBytes.Length,
                        Attr.Value.Length);
                    Pos += Need;
                }
            }
            Array.Copy(Block, 0, Image, Node.InodeBlock * BlockSize, BlockSize);
        }

        private static void WriteEmptyDirectoryInode(byte[] Image, int Block)
        {
            var Inode = new AfsInode
            {
                InodeNumber = MakeRun(Block),
                Uid = 0,
                Gid = 0,
                Mode = AfsFormat.IDir | 0x1FF,
                Flags = AfsFormat.InfUsed | AfsFormat.InfAttributes | AfsFormat.InfLogged,
                LinkCount = 1,
                CreateTime = 0,
                ModifiedTime = 0,
                Parent = new AfsBlockRun(),
                AttribDir = new AfsBlockRun(),
                IndexType = AfsFormat.KeyTypeString,
                InodeSize = BlockSize,
                Data = new AfsDataStream()
            };
            byte[] Buf = new byte[BlockSize];
            Inode.Write(Buf, BlockSize, false);
            Array.Copy(Buf, 0, Image, Block * BlockSize, BlockSize);
        }
    }
}
