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
    /// Builds a fresh QNX6 (Power-Safe / qnx6fs) filesystem image.
    /// Standard layout: 8 KiB bootblock, 4 KiB superblock area, data blocks,
    /// and the trailing 4 KiB alternate superblock area. Supports 512..4096
    /// byte blocks, little/big endian output, direct and indirect block
    /// trees, long filenames, hard links, symlinks and hidden metadata files
    /// (inode table, bitmap and longfilename store) referenced from the
    /// superblock.
    /// </summary>
    public sealed class Qnx6Writer : Writer
    {
        private const int BootblockSize = Qnx6Reader.BootblockSize;
        private const int SuperblockArea = Qnx6Reader.SuperblockArea;
        private const int SuperblockSize = Qnx6Reader.SuperblockSize;
        private const int InodeSize = Qnx6Reader.InodeSize;
        private const int DirEntrySize = Qnx6Reader.DirEntrySize;
        private const int ShortNameMax = Qnx6Reader.ShortNameMax;
        private const int LongNameMax = Qnx6Reader.LongNameMax;
        private const int MaxLevels = Qnx6Reader.MaxLevels;
        private const int DirectPointers = Qnx6Reader.DirectPointers;
        private const uint NoBlock = Qnx6Reader.NoBlock;
        private const uint SuperMagic = Qnx6Reader.SuperMagic;

        private const int DataStart = BootblockSize + SuperblockArea; // 0x3000
        private const int HeaderSize = BootblockSize + 2 * SuperblockArea; // 0x4000

        private const ushort TypeDir = 0x4000;
        private const ushort TypeReg = 0x8000;
        private const ushort TypeLink = 0xA000;

        private enum NodeKind
        {
            File,
            Directory,
            SymLink
        }

        private sealed class TreeRoot
        {
            public ulong Size;
            public uint[] Ptrs = new uint[DirectPointers];
            public byte Levels;
            public byte Mode;
        }

        private sealed class Inode
        {
            public NodeKind Kind;
            public uint Number;
            public uint Perm;
            public uint Uid;
            public uint Gid;
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content;
            public ulong Size;
            public int LinkCount = 1;
            public List<uint> DataBlocks = new List<uint>();
            public TreeRoot Tree;
            public readonly List<Node> Names = new List<Node>();

            public ushort FullMode
            {
                get
                {
                    ushort Type = (Kind == NodeKind.Directory) ? TypeDir :
                                  (Kind == NodeKind.SymLink) ? TypeLink : TypeReg;
                    return (ushort)(Type | (Perm & 0xFFF));
                }
            }
        }

        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public Inode Inode;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public int LfnIndex = -1;
            public int DirBlocks;
            public List<uint> DirDataBlocks;
            public TreeRoot DirTree;
        }

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private int BlockSize;
        private bool BigEndian;
        private int NumBlocks;
        private int NextBlock;
        private int ConfiguredInodes;
        private int UsedInodes;
        private byte[] Image;
        private long SecondSuperOffset;
        private TreeRoot InodeTree;
        private TreeRoot BitmapTree;
        private TreeRoot LongFileTree;

        private Node RootNode;
        private Inode RootInode;
        private readonly List<Inode> Inodes = new List<Inode>();
        private readonly List<Node> AllNodes = new List<Node>();
        private readonly List<Node> DirectoryNodes = new List<Node>();
        private readonly List<Node> LongNameNodes = new List<Node>();
        private readonly Dictionary<ulong, Inode> HardlinkInodes = new Dictionary<ulong, Inode>();
        private byte[] VolumeId;
        private uint RootFsTime;

        private static string ShortName(string Filename)
        {
            if (String.IsNullOrEmpty(Filename))
                return "";
            int Pos = Filename.LastIndexOf('/');
            return (Pos >= 0) ? Filename.Substring(Pos + 1) : Filename;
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

        private static void WriteU16(byte[] B, int O, uint V, bool Be)
        {
            if (Be)
            {
                B[O] = (byte)(V >> 8);
                B[O + 1] = (byte)V;
            }
            else
            {
                B[O] = (byte)V;
                B[O + 1] = (byte)(V >> 8);
            }
        }

        private static void WriteU32(byte[] B, int O, uint V, bool Be)
        {
            if (Be)
            {
                B[O] = (byte)(V >> 24);
                B[O + 1] = (byte)(V >> 16);
                B[O + 2] = (byte)(V >> 8);
                B[O + 3] = (byte)V;
            }
            else
            {
                B[O] = (byte)V;
                B[O + 1] = (byte)(V >> 8);
                B[O + 2] = (byte)(V >> 16);
                B[O + 3] = (byte)(V >> 24);
            }
        }

        private static void WriteU64(byte[] B, int O, ulong V, bool Be)
        {
            if (Be)
            {
                WriteU32(B, O, (uint)(V >> 32), true);
                WriteU32(B, O + 4, (uint)V, true);
            }
            else
            {
                WriteU32(B, O, (uint)V, false);
                WriteU32(B, O + 4, (uint)(V >> 32), false);
            }
        }

        private static uint Crc32Be(byte[] Data, int Offset, int Length)
        {
            uint Crc = 0;
            for (int I = 0; I < Length; I++)
            {
                Crc ^= (uint)Data[Offset + I] << 24;
                for (int B = 0; B < 8; B++)
                    Crc = (Crc & 0x80000000u) != 0 ? (Crc << 1) ^ 0x04C11DB7u : Crc << 1;
            }
            return Crc;
        }

        private uint LongNameChecksum(byte[] Name)
        {
            uint Crc = 0;
            foreach (byte B in Name)
            {
                uint Low = Crc & 1;
                Crc = (uint)(((Crc >> 1) + B) & 0xFFFFFFFFu);
                if (Low != 0)
                    Crc ^= 0x80000000u;
            }
            return Crc;
        }

        private static void ValidateName(string Name, byte[] Bytes)
        {
            if (String.IsNullOrEmpty(Name) || (Bytes.Length == 0) || (Bytes.Length > LongNameMax))
                throw new InvalidOperationException("QNX6: invalid file name length: '" + Name + "'");
            if ((Name == ".") || (Name == ".."))
                throw new InvalidOperationException("QNX6: invalid file name '" + Name + "'");
            foreach (byte B in Bytes)
                if ((B == 0) || (B == (byte)'/') || (B == (byte)'\\'))
                    throw new InvalidOperationException("QNX6: invalid character in file name '" + Name + "'");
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

        private void CollectChildren(Dir Dir, Node Parent)
        {
            var Seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (FilesystemItem Item in Dir.Items)
            {
                string Name = ShortName(Item.Filename);
                byte[] NameBytes = Encoding.UTF8.GetBytes(Name ?? "");
                ValidateName(Name, NameBytes);
                if (!Seen.Add(Name))
                    throw new InvalidOperationException("QNX6: duplicate name '" + Name + "' in directory");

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
                        throw new InvalidOperationException("QNX6: unsupported item type " + Item.ItemType);
                }

                Inode Inode = null;
                if ((Kind != NodeKind.Directory) && Item.HardlinkId.HasValue)
                    HardlinkInodes.TryGetValue(Item.HardlinkId.Value, out Inode);
                if (Inode == null)
                {
                    Inode = CreateUserInode(Kind, Item, Content);
                    if ((Kind != NodeKind.Directory) && Item.HardlinkId.HasValue)
                        HardlinkInodes[Item.HardlinkId.Value] = Inode;
                    Inodes.Add(Inode);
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
                    CollectChildren((Dir)Item, Node);
            }
        }

        private static void SortTree(Node Dir)
        {
            Dir.Children.Sort((A, B) => String.CompareOrdinal(A.Name, B.Name));
            foreach (Node Child in Dir.Children)
                if (Child.Inode.Kind == NodeKind.Directory)
                    SortTree(Child);
        }

        private void CollectAllNodes(Node Dir)
        {
            foreach (Node Child in Dir.Children)
            {
                AllNodes.Add(Child);
                if (Child.Inode.Kind == NodeKind.Directory)
                    CollectAllNodes(Child);
            }
        }

        private static int ComputeDirectoryLinks(Node Dir)
        {
            int Subdirs = 0;
            foreach (Node Child in Dir.Children)
            {
                if (Child.Inode.Kind == NodeKind.Directory)
                {
                    Subdirs++;
                    ComputeDirectoryLinks(Child);
                }
            }
            Dir.Inode.LinkCount = 2 + Subdirs;
            return Subdirs;
        }

        private void ParseOptions(LinuxFilesystem Fs)
        {
            string BsOpt = (Fs.GetFilesystemOption("qnx6", "blocksize", "1024") ?? "1024").Trim();
            int Bs;
            if (!Int32.TryParse(BsOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out Bs) ||
                ((Bs != 512) && (Bs != 1024) && (Bs != 2048) && (Bs != 4096)))
                throw new InvalidOperationException("QNX6: invalid qnx6.blocksize option");
            BlockSize = Bs;

            string EndianOpt = (Fs.GetFilesystemOption("qnx6", "endian", "little") ?? "little").Trim().ToLowerInvariant();
            if ((EndianOpt == "little") || (EndianOpt == "le") || (EndianOpt == "l"))
                BigEndian = false;
            else if ((EndianOpt == "big") || (EndianOpt == "be") || (EndianOpt == "b"))
                BigEndian = true;
            else
                throw new InvalidOperationException("QNX6: invalid qnx6.endian option");

            string InodesOpt = (Fs.GetFilesystemOption("qnx6", "inodes", "64") ?? "64").Trim();
            if (!Int32.TryParse(InodesOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out ConfiguredInodes) ||
                (ConfiguredInodes < 1))
                throw new InvalidOperationException("QNX6: invalid qnx6.inodes option");

            if (Fs.FsSize > 0)
            {
                long DataBytes = Fs.FsSize - HeaderSize;
                if ((DataBytes <= 0) || ((DataBytes % BlockSize) != 0))
                    throw new InvalidOperationException("QNX6: unsupported filesystem size for the selected blocksize");
                long Blocks = DataBytes / BlockSize;
                if ((Blocks < 8) || (Blocks > UInt32.MaxValue))
                    throw new InvalidOperationException("QNX6: unsupported filesystem size");
                NumBlocks = checked((int)Blocks);
            }
            else
            {
                string BlocksOpt = (Fs.GetFilesystemOption("qnx6", "blocks", "1024") ?? "1024").Trim();
                int Blocks;
                if (!Int32.TryParse(BlocksOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out Blocks) ||
                    (Blocks < 8))
                    throw new InvalidOperationException("QNX6: invalid qnx6.blocks option");
                NumBlocks = Blocks;
            }
            if ((long)NumBlocks * BlockSize + HeaderSize > Int32.MaxValue)
                throw new InvalidOperationException("QNX6: image is too large");
        }

        private List<uint> AllocBlocks(int Count)
        {
            if (Count < 0)
                throw new InvalidOperationException("QNX6: invalid block count");
            if ((long)NextBlock + Count > NumBlocks)
                throw new InvalidOperationException("QNX6: filesystem is full");
            var Result = new List<uint>(Count);
            for (int I = 0; I < Count; I++)
                Result.Add((uint)NextBlock++);
            return Result;
        }

        private uint AllocBlock()
        {
            if (NextBlock >= NumBlocks)
                throw new InvalidOperationException("QNX6: filesystem is full");
            return (uint)NextBlock++;
        }

        private TreeRoot BuildTree(List<uint> DataBlocks, ulong Size)
        {
            var Tree = new TreeRoot { Size = Size, Levels = 0, Mode = 1 };
            for (int I = 0; I < DirectPointers; I++)
                Tree.Ptrs[I] = NoBlock;
            int Count = DataBlocks.Count;
            if (Count == 0)
                return Tree;
            int Fan = BlockSize / 4;
            int Levels = 0;
            long Capacity = DirectPointers;
            while (Capacity < Count)
            {
                Capacity *= Fan;
                Levels++;
                if (Levels > MaxLevels)
                    throw new InvalidOperationException("QNX6: file is too large for the block tree");
            }
            Tree.Levels = (byte)Levels;
            if (Levels == 0)
            {
                for (int I = 0; I < Count; I++)
                    Tree.Ptrs[I] = DataBlocks[I];
                return Tree;
            }
            long PerTop = 1;
            for (int I = 0; I < Levels; I++)
                PerTop *= Fan;
            for (int Top = 0; Top < DirectPointers; Top++)
            {
                long Start = Top * PerTop;
                if (Start >= Count)
                {
                    Tree.Ptrs[Top] = NoBlock;
                    continue;
                }
                int Take = (int)Math.Min(PerTop, Count - Start);
                var Slice = DataBlocks.GetRange((int)Start, Take);
                Tree.Ptrs[Top] = BuildIndirect(Slice, Levels);
            }
            return Tree;
        }

        private uint BuildIndirect(List<uint> Blocks, int Level)
        {
            int Fan = BlockSize / 4;
            uint BlockNumber = AllocBlock();
            var Buf = new byte[BlockSize];
            for (int I = 0; I < Buf.Length; I++)
                Buf[I] = 0xFF;
            if (Level == 1)
            {
                for (int I = 0; I < Blocks.Count; I++)
                    WriteU32(Buf, I * 4, Blocks[I], BigEndian);
            }
            else
            {
                long ChildCapacity = 1;
                for (int I = 0; I < Level - 1; I++)
                    ChildCapacity *= Fan;
                int ChildIndex = 0;
                for (long Start = 0; Start < Blocks.Count; Start += ChildCapacity, ChildIndex++)
                {
                    int Take = (int)Math.Min(ChildCapacity, Blocks.Count - Start);
                    var Slice = Blocks.GetRange((int)Start, Take);
                    uint Child = BuildIndirect(Slice, Level - 1);
                    WriteU32(Buf, ChildIndex * 4, Child, BigEndian);
                }
            }
            long Off = DataStart + (long)BlockNumber * BlockSize;
            Buffer.BlockCopy(Buf, 0, Image, checked((int)Off), BlockSize);
            return BlockNumber;
        }

        private byte[] BuildImage(LinuxFilesystem Fs)
        {
            Reset();
            if ((Fs == null) || (Fs.Fs?.Root == null))
                throw new InvalidOperationException("QNX6: empty filesystem tree");
            ParseOptions(Fs);
            long TotalSize = (long)NumBlocks * BlockSize + HeaderSize;
            Image = new byte[checked((int)TotalSize)];
            SecondSuperOffset = DataStart + (long)NumBlocks * BlockSize;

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
                    LinkCount = 2
                }
            };
            RootInode = RootNode.Inode;
            RootInode.Names.Add(RootNode);
            Inodes.Add(RootInode);
            RootInode.Number = 1;
            UsedInodes = 1;

            CollectChildren(RootDir, RootNode);
            SortTree(RootNode);
            ComputeDirectoryLinks(RootNode);
            CollectAllNodes(RootNode);

            // Assign inode numbers in preorder; hard-linked names share an inode.
            foreach (Node N in AllNodes)
            {
                if (N.Inode.Number == 0)
                {
                    N.Inode.Number = (uint)(++UsedInodes);
                }
            }
            foreach (Inode I in Inodes)
            {
                if (I.Kind == NodeKind.Directory)
                    DirectoryNodes.Add(I.Names[0]);
                else
                {
                    I.LinkCount = Math.Max(1, I.Names.Count);
                    I.Size = (ulong)(I.Content?.Length ?? 0);
                }
            }
            // Long file name blocks are numbered in traversal order.
            foreach (Node N in AllNodes)
            {
                if (N.NameBytes.Length > ShortNameMax)
                {
                    N.LfnIndex = LongNameNodes.Count;
                    LongNameNodes.Add(N);
                }
            }

            // Compute directory block counts.
            int DirBlockTotal = 0;
            var AllDirs = new List<Node> { RootNode };
            foreach (Node N in AllNodes)
                if (N.Inode.Kind == NodeKind.Directory)
                    AllDirs.Add(N);
            foreach (Node D in AllDirs)
            {
                int Entries = 2 + D.Children.Count;
                int Bytes = Entries * DirEntrySize;
                D.DirBlocks = Math.Max(1, (Bytes + BlockSize - 1) / BlockSize);
                DirBlockTotal += D.DirBlocks;
            }

            int LfnCount = LongNameNodes.Count;
            int BitmapBytes = (NumBlocks + 7) / 8;
            int BitmapBlockCount = Math.Max(1, (BitmapBytes + BlockSize - 1) / BlockSize);

            // Allocate data blocks for directories, long names, bitmap, content and inode table.
            foreach (Node D in AllDirs)
                D.DirDataBlocks = AllocBlocks(D.DirBlocks);
            List<uint> LfnBlocks = (LfnCount > 0) ? AllocBlocks(LfnCount) : new List<uint>();
            List<uint> BitmapBlocks = AllocBlocks(BitmapBlockCount);
            foreach (Inode I in Inodes)
            {
                if (I.Kind == NodeKind.Directory)
                    continue;
                int Needed = ((I.Content?.Length ?? 0) + BlockSize - 1) / BlockSize;
                I.DataBlocks = (Needed > 0) ? AllocBlocks(Needed) : new List<uint>();
            }
            // The actual inode count is max(configured, used) and is finalized below.
            int InodesPerBlock = BlockSize / InodeSize;
            int RawInodes = Math.Max(ConfiguredInodes, UsedInodes);
            int NumInodes = checked(((RawInodes + InodesPerBlock - 1) / InodesPerBlock) * InodesPerBlock);
            int InodeTableSize = checked(NumInodes * InodeSize);
            int InodeBlockCount = (InodeTableSize + BlockSize - 1) / BlockSize;
            List<uint> InodeBlocks = AllocBlocks(InodeBlockCount);

            // Build block-pointer trees (indirect blocks are allocated here).
            foreach (Node D in AllDirs)
                D.DirTree = BuildTree(D.DirDataBlocks, (ulong)(D.DirBlocks * BlockSize));
            foreach (Inode I in Inodes)
                if (I.Kind != NodeKind.Directory)
                    I.Tree = BuildTree(I.DataBlocks, (ulong)(I.Content?.Length ?? 0));
            LongFileTree = (LfnCount > 0)
                ? BuildTree(LfnBlocks, (ulong)LfnCount * (ulong)BlockSize)
                : BuildTree(new List<uint>(), 0);
            BitmapTree = BuildTree(BitmapBlocks, (ulong)BitmapBytes);
            InodeTree = BuildTree(InodeBlocks, (ulong)InodeTableSize);

            // Write longfilename records.
            for (int I = 0; I < LfnCount; I++)
            {
                Node N = LongNameNodes[I];
                var Buf = new byte[BlockSize];
                WriteU16(Buf, 0, (uint)N.NameBytes.Length, BigEndian);
                Buffer.BlockCopy(N.NameBytes, 0, Buf, 2, N.NameBytes.Length);
                long Off = DataStart + (long)LfnBlocks[I] * BlockSize;
                Buffer.BlockCopy(Buf, 0, Image, checked((int)Off), BlockSize);
            }

            // Write directories.
            foreach (Node D in AllDirs)
            {
                var Buf = new byte[D.DirBlocks * BlockSize];
                int Index = 0;
                WriteDirEntry(Buf, Index++, D.Inode.Number, new byte[] { (byte)'.' }, null);
                WriteDirEntry(Buf, Index++, D.Parent == null ? D.Inode.Number : D.Parent.Inode.Number,
                    new byte[] { (byte)'.', (byte)'.' }, null);
                foreach (Node Child in D.Children)
                {
                    byte[] Short = (Child.NameBytes.Length <= ShortNameMax) ? Child.NameBytes : null;
                    WriteDirEntry(Buf, Index++, Child.Inode.Number, Short, Child);
                }
                WriteBlocks(D.DirDataBlocks, Buf);
            }

            // Write file and symlink content.
            foreach (Inode I in Inodes)
            {
                if (I.Kind == NodeKind.Directory)
                    continue;
                byte[] Content = I.Content ?? Array.Empty<byte>();
                if (Content.Length == 0)
                    continue;
                WriteBlocks(I.DataBlocks, Content);
            }

            // Write inode table.
            var InodeData = new byte[InodeTableSize];
            foreach (Inode I in Inodes)
                WriteInodeEntry(InodeData, I);
            WriteBlocks(InodeBlocks, InodeData);

            // Write bitmap: all bits set, then free blocks [NextBlock, NumBlocks) cleared.
            var Bitmap = new byte[BitmapBlockCount * BlockSize];
            for (int I = 0; I < Bitmap.Length; I++)
                Bitmap[I] = 0xFF;
            for (int B = NextBlock; B < NumBlocks; B++)
                Bitmap[B >> 3] &= (byte)~(1 << (B & 7));
            WriteBlocks(BitmapBlocks, Bitmap);

            RootFsTime = ToUnix(RootDir.Modified > DateTime.UnixEpoch ? RootDir.Modified : RootDir.Created);
            VolumeId = Guid.NewGuid().ToByteArray();

            // Two superblocks with identical trees and geometry, serials 2 and 1.
            byte[] Primary = BuildSuperblock(2, NumInodes, BitmapBytes);
            byte[] Secondary = BuildSuperblock(1, NumInodes, BitmapBytes);
            Buffer.BlockCopy(Primary, 0, Image, BootblockSize, SuperblockSize);
            Buffer.BlockCopy(Secondary, 0, Image, checked((int)SecondSuperOffset), SuperblockSize);
            return Image;
        }

        private void WriteBlocks(List<uint> Blocks, byte[] Content)
        {
            int Pos = 0;
            foreach (uint B in Blocks)
            {
                int Take = Math.Min(BlockSize, Content.Length - Pos);
                if (Take > 0)
                {
                    long Off = DataStart + (long)B * BlockSize;
                    Buffer.BlockCopy(Content, Pos, Image, checked((int)Off), Take);
                    Pos += Take;
                }
                if (Pos >= Content.Length)
                    break;
            }
        }

        private void WriteDirEntry(byte[] Buf, int EntryIndex, uint Ino, byte[] ShortName, Node LongNode)
        {
            int Off = EntryIndex * DirEntrySize;
            WriteU32(Buf, Off, Ino, BigEndian);
            if (ShortName != null)
            {
                Buf[Off + 4] = (byte)ShortName.Length;
                Buffer.BlockCopy(ShortName, 0, Buf, Off + 5, ShortName.Length);
            }
            else
            {
                Buf[Off + 4] = 0xFF;
                // bytes 5..7 unknown (zero)
                WriteU32(Buf, Off + 8, (uint)LongNode.LfnIndex, BigEndian);
                WriteU32(Buf, Off + 12, LongNameChecksum(LongNode.NameBytes), BigEndian);
            }
        }

        private void WriteInodeEntry(byte[] Table, Inode I)
        {
            int Off = checked((int)((I.Number - 1) * (uint)InodeSize));
            var Buf = new byte[InodeSize];
            ulong Size = (I.Kind == NodeKind.Directory)
                ? (ulong)(I.Names[0].DirBlocks * BlockSize)
                : (ulong)(I.Content?.Length ?? 0);
            TreeRoot Tree = (I.Kind == NodeKind.Directory) ? I.Names[0].DirTree : I.Tree;
            WriteU64(Buf, 0, Size, BigEndian);
            WriteU32(Buf, 8, I.Uid, BigEndian);
            WriteU32(Buf, 12, I.Gid, BigEndian);
            uint FTime = ToUnix(I.Created > DateTime.UnixEpoch ? I.Created : I.Modified);
            uint MTime = ToUnix(I.Modified);
            WriteU32(Buf, 16, FTime, BigEndian);
            WriteU32(Buf, 20, MTime, BigEndian);
            WriteU32(Buf, 24, MTime, BigEndian);
            WriteU32(Buf, 28, MTime, BigEndian);
            WriteU16(Buf, 32, I.FullMode, BigEndian);
            WriteU16(Buf, 34, (uint)Math.Min(Math.Max(I.LinkCount, 1), 65535), BigEndian);
            for (int P = 0; P < DirectPointers; P++)
                WriteU32(Buf, 36 + P * 4, Tree != null ? Tree.Ptrs[P] : NoBlock, BigEndian);
            Buf[100] = Tree != null ? Tree.Levels : (byte)0;
            Buf[101] = (byte)((I.Kind == NodeKind.Directory) ? 1 : 3);
            Buffer.BlockCopy(Buf, 0, Table, Off, InodeSize);
        }

        private void WriteRootNode(byte[] Sb, int Off, TreeRoot Tree)
        {
            WriteU64(Sb, Off, Tree != null ? Tree.Size : 0, BigEndian);
            for (int I = 0; I < DirectPointers; I++)
                WriteU32(Sb, Off + 8 + I * 4, Tree != null ? Tree.Ptrs[I] : NoBlock, BigEndian);
            Sb[Off + 72] = Tree != null ? Tree.Levels : (byte)0;
            Sb[Off + 73] = 1;
        }

        private byte[] BuildSuperblock(ulong Serial, int NumInodes, int BitmapBytes)
        {
            var Sb = new byte[SuperblockSize];
            WriteU32(Sb, 0, SuperMagic, BigEndian);
            WriteU64(Sb, 8, Serial, BigEndian);
            WriteU32(Sb, 16, RootFsTime, BigEndian);
            WriteU32(Sb, 20, RootFsTime, BigEndian);
            WriteU32(Sb, 24, 0x100, BigEndian);
            WriteU16(Sb, 28, 4, BigEndian);
            WriteU16(Sb, 30, 3, BigEndian);
            if (VolumeId != null)
                Buffer.BlockCopy(VolumeId, 0, Sb, 32, Math.Min(16, VolumeId.Length));
            WriteU32(Sb, 48, (uint)BlockSize, BigEndian);
            WriteU32(Sb, 52, (uint)NumInodes, BigEndian);
            WriteU32(Sb, 56, (uint)Math.Max(0, NumInodes - UsedInodes), BigEndian);
            WriteU32(Sb, 60, (uint)NumBlocks, BigEndian);
            WriteU32(Sb, 64, (uint)Math.Max(0, NumBlocks - NextBlock), BigEndian);
            WriteU32(Sb, 68, 1, BigEndian);
            WriteRootNode(Sb, 72, InodeTree);
            WriteRootNode(Sb, 152, BitmapTree);
            WriteRootNode(Sb, 232, LongFileTree);
            WriteRootNode(Sb, 312, null);
            WriteU32(Sb, 4, Crc32Be(Sb, 8, SuperblockSize - 8), BigEndian);
            return Sb;
        }

        private void Reset()
        {
            FsData = null;
            Image = null;
            NextBlock = 0;
            UsedInodes = 0;
            Inodes.Clear();
            AllNodes.Clear();
            DirectoryNodes.Clear();
            LongNameNodes.Clear();
            HardlinkInodes.Clear();
            RootNode = null;
            RootInode = null;
            InodeTree = null;
            BitmapTree = null;
            LongFileTree = null;
            VolumeId = null;
            RootFsTime = 0;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            try
            {
                Reset();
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
                    "QNX6 writer cannot build the filesystem (check names, types, size or free space): " + E.Message, E);
            }
        }
    }
}
