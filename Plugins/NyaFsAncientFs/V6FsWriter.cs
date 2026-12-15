using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a UNIX V6 (PDP-11) filesystem: 512-byte blocks, the superblock in
    /// block 1, a 16-inode-per-block I-list starting at block 2, 16-byte
    /// directory entries and the classic V6 free list (100 entries in the
    /// superblock, chained through free list blocks). Files up to 8 blocks use
    /// the eight direct addresses; larger files use the ILARG single indirect
    /// blocks (7 of them) and the double indirect block, exactly as V6 bmap.
    /// </summary>
    public sealed class V6FsWriter : Writer
    {
        private const int BlockSize = 512;
        private const int InodeSize = 32;
        private const int InodesPerBlock = BlockSize / InodeSize;
        private const int EntrySize = 16;
        private const int NameLength = 14;
        private const int MaxBlocks = 65535;
        private const int MaxFileBlocks = 32767;
        private const int MaxIndirect = 7;
        private const int PtrPerBlock = BlockSize / 2;
        private const int NicFree = 100;
        private const int NicInode = 100;

        private const ushort IAlloc = 0x8000;
        private const ushort ILarg = 0x1000;
        private const ushort IfDir = 0x4000;
        private const ushort IfChr = 0x2000;
        private const ushort IfBlk = 0x6000;

        private enum Kind
        {
            Dir,
            File,
            Char,
            Block
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public Kind Kind;
            public uint Perm;
            public uint Uid;
            public uint Gid;
            public byte[] Content;
            public uint Major;
            public uint Minor;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public uint Ino;
            public byte Nlink;
            public ushort Mode;
            public uint Size;
            public ushort[] Addresses = new ushort[8];
        }

        private readonly long VolumeBytes;
        private readonly long RequestedInodes;

        private byte[] FsData;

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> ByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private Node Root;

        private int VolumeBlocks;
        private int InodeBlocks;
        private int FirstDataBlock;
        private int NextBlock;

        public V6FsWriter(long VolumeBytes, long Inodes = 0)
        {
            if (VolumeBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(VolumeBytes));
            if (Inodes < 0)
                throw new ArgumentOutOfRangeException(nameof(Inodes));

            this.VolumeBytes = VolumeBytes;
            this.RequestedInodes = Inodes;
        }

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            if (Collect(Fs) == null)
                return false;

            long Blocks = ImageSize(Fs) / BlockSize;
            if (Blocks < 4)
                return false;
            if (Blocks > MaxBlocks)
            {
                return false;
            }

            foreach (var Node in Nodes)
            {
                if (Encoding.UTF8.GetByteCount(Node.Name) > NameLength)
                {
                    return false;
                }
                if ((Node.Uid > 0xFF) || (Node.Gid > 0xFF))
                {
                    return false;
                }
                if (Node.Kind == Kind.File)
                {
                    if ((Node.Content.Length > 0xFFFFFF) ||
                        (Node.Content.Length > MaxFileBlocks * BlockSize))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryBuild(Fs))
                throw new InvalidOperationException(
                    "V6 supports files and directories with 14-byte names, " +
                    "8-bit uid/gid and volumes up to 32 MiB");
        }

        private bool TryBuild(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            if (Collect(Fs) == null)
                return false;

            VolumeBlocks = (int)(VolumeBytes / BlockSize);
            if (VolumeBlocks < 4)
                return false;
            if (VolumeBlocks > MaxBlocks)
                return false;

            long Wanted = (RequestedInodes > 0)
                ? RequestedInodes
                : Nodes.Count;
            if (Wanted < InodesPerBlock)
                Wanted = InodesPerBlock;
            InodeBlocks = (int)((Wanted + InodesPerBlock - 1) / InodesPerBlock);
            if (InodeBlocks < 1)
                InodeBlocks = 1;

            if (Nodes.Count > InodeBlocks * InodesPerBlock)
            {
                return false;
            }

            FirstDataBlock = InodeBlocks + 2;
            if (FirstDataBlock >= VolumeBlocks)
                return false;

            var Image = new byte[(long)VolumeBlocks * BlockSize];
            var Used = new HashSet<int>();
            NextBlock = FirstDataBlock;
            uint NextIno = 2;

            Root.Ino = 1;
            Root.Mode = (ushort)(IAlloc | IfDir | Root.Perm);
            Assign(Root, ref NextIno);

            try
            {
                Allocate(Root, Image, Used);
            }
            catch (InvalidOperationException E)
            {
                return false;
            }

            WriteInodes(Image);
            WriteSuperblock(Image, Used);
            FsData = Image;
            return true;
        }

        private List<Node> Collect(LinuxFilesystem Fs)
        {
            Nodes.Clear();
            ByPath.Clear();
            Root = null;

            var Result = new List<Node>();
            if (!CollectDirectory(Fs.Fs.Root, null, Result))
                return null;
            if (Root == null)
                return null;

            Nodes.AddRange(Result);
            return Result;
        }

        private bool CollectDirectory(Dir Dir, Node Parent, List<Node> Result)
        {
            string Path = Normalize(Dir.Filename);
            var Node = AddNode(Path, Parent, Kind.Dir, Result);
            if (Node == null)
                return false;
            Node.Perm = Dir.Mode & 0x1FF;
            Node.Uid = Dir.User;
            Node.Gid = Dir.Group;

            foreach (var Item in Dir.Items)
            {
                string ItemPath = Normalize(Item.Filename);

                if (Item.ItemType == FilesystemItemType.Directory)
                {
                    if (!CollectDirectory(Item as Dir, Node, Result))
                        return false;
                }
                else if (Item.ItemType == FilesystemItemType.File)
                {
                    var File = AddNode(ItemPath, Node, Kind.File, Result);
                    if (File == null)
                        return false;
                    File.Perm = Item.Mode & 0x1FF;
                    File.Uid = Item.User;
                    File.Gid = Item.Group;
                    File.Content = (Item as NyaFs.Filesystem.Universal.Items.File)?.Content
                        ?? Array.Empty<byte>();
                }
                else if (Item.ItemType == FilesystemItemType.Character)
                {
                    var Char = AddNode(ItemPath, Node, Kind.Char, Result);
                    if (Char == null)
                        return false;
                    Char.Perm = Item.Mode & 0x1FF;
                    Char.Uid = Item.User;
                    Char.Gid = Item.Group;
                    Char.Major = (Item as NyaFs.Filesystem.Universal.Items.Char)?.Major ?? 0;
                    Char.Minor = (Item as NyaFs.Filesystem.Universal.Items.Char)?.Minor ?? 0;
                }
                else if (Item.ItemType == FilesystemItemType.Block)
                {
                    var Block = AddNode(ItemPath, Node, Kind.Block, Result);
                    if (Block == null)
                        return false;
                    Block.Perm = Item.Mode & 0x1FF;
                    Block.Uid = Item.User;
                    Block.Gid = Item.Group;
                    Block.Major = (Item as NyaFs.Filesystem.Universal.Items.Block)?.Major ?? 0;
                    Block.Minor = (Item as NyaFs.Filesystem.Universal.Items.Block)?.Minor ?? 0;
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        private Node AddNode(string Path, Node Parent, Kind Kind, List<Node> Result)
        {
            if (ByPath.ContainsKey(Path))
            {
                return null;
            }

            var Node = new Node
            {
                Path = Path,
                Name = NameOf(Path),
                Kind = Kind,
                Parent = Parent
            };

            if (Path.Length == 0)
            {
                if (Kind != Kind.Dir)
                {
                    return null;
                }
                Root = Node;
            }
            else
            {
                string ParentPath = ParentOf(Path);
                if ((Parent == null) || (Parent.Path != ParentPath))
                {
                    return null;
                }
                Parent.Children.Add(Node);
            }

            ByPath[Path] = Node;
            Result.Add(Node);
            return Node;
        }

        private void Assign(Node Node, ref uint NextIno)
        {
            if (Node != Root)
            {
                Node.Ino = NextIno;
                NextIno++;
            }

            uint Subdirs = 0;
            foreach (var Child in Node.Children)
                if (Child.Kind == Kind.Dir)
                    Subdirs++;
            Node.Nlink = (byte)((Node.Kind == Kind.Dir) ? 2 + Subdirs : 1);

            foreach (var Child in Node.Children)
                Assign(Child, ref NextIno);
        }

        private void Allocate(Node Node, byte[] Image, HashSet<int> Used)
        {
            if (Node.Kind == Kind.Dir)
            {
                var Data = DirectoryData(Node);
                Node.Size = (uint)Data.Length;
                WriteData(Node, Data, Image, Used);
            }
            else if (Node.Kind == Kind.File)
            {
                Node.Size = (uint)Node.Content.Length;
                WriteData(Node, Node.Content, Image, Used);
            }
            else
            {
                Node.Size = 0;
                Node.Addresses[0] = (ushort)(((Node.Major & 0xFF) << 8) | (Node.Minor & 0xFF));
            }

            foreach (var Child in Node.Children)
                Allocate(Child, Image, Used);
        }

        private byte[] DirectoryData(Node Dir)
        {
            int Count = 2 + Dir.Children.Count;
            var Data = new byte[Count * EntrySize];

            WriteEntry(Data, 0, (ushort)Dir.Ino, ".");
            WriteEntry(Data, EntrySize, (ushort)((Dir.Parent != null) ? Dir.Parent.Ino : Dir.Ino), "..");
            for (int I = 0; I < Dir.Children.Count; I++)
                WriteEntry(Data, (2 + I) * EntrySize, (ushort)Dir.Children[I].Ino,
                    Dir.Children[I].Name);

            return Data;
        }

        private static void WriteEntry(byte[] Data, int Offset, ushort Ino, string Name)
        {
            PutU16(Data, Offset, Ino);
            var Bytes = Encoding.UTF8.GetBytes(Name);
            if (Bytes.Length > NameLength)
                throw new InvalidOperationException("V6 name is too long: " + Name);
            Array.Copy(Bytes, 0, Data, Offset + 2, Bytes.Length);
        }

        private void WriteData(Node Node, byte[] Data, byte[] Image, HashSet<int> Used)
        {
            int Blocks = (Data.Length + BlockSize - 1) / BlockSize;
            if (Blocks == 0)
                return;
            if (Blocks > MaxFileBlocks)
                throw new InvalidOperationException("V6 file is too large: " + Node.Path);
            if (Node.Ino == 0)
                throw new InvalidOperationException("V6: inode was not assigned");

            var DataBlocks = new int[Blocks];
            for (int I = 0; I < Blocks; I++)
                DataBlocks[I] = AllocateBlock(Used);

            for (int I = 0; I < Blocks; I++)
            {
                int Length = Math.Min(BlockSize, Data.Length - I * BlockSize);
                Array.Copy(Data, I * BlockSize, Image, (long)DataBlocks[I] * BlockSize, Length);
            }

            if (Blocks <= 8)
            {
                for (int I = 0; I < Blocks; I++)
                    Node.Addresses[I] = (ushort)DataBlocks[I];
                return;
            }

            Node.Mode |= ILarg;
            for (int I = 0; I < 8; I++)
                Node.Addresses[I] = 0;

            int Done = 0;
            // The first seven indirect blocks cover logical blocks 0..1791.
            for (int Group = 0; (Group < MaxIndirect) && (Done < Blocks); Group++)
            {
                int Ind = AllocateBlock(Used);
                Node.Addresses[Group] = (ushort)Ind;
                int Count = Math.Min(PtrPerBlock, Blocks - Done);
                for (int Slot = 0; Slot < Count; Slot++)
                    PutU16(Image, (long)Ind * BlockSize + Slot * 2,
                        (ushort)DataBlocks[Done + Slot]);
                Done += Count;
            }

            if (Done >= Blocks)
                return;

            // Double indirect: one block of 256 pointers to indirect blocks.
            int Dind = AllocateBlock(Used);
            Node.Addresses[7] = (ushort)Dind;
            int Groups = (Blocks - Done + PtrPerBlock - 1) / PtrPerBlock;
            if (Groups > PtrPerBlock)
                throw new InvalidOperationException("V6 file is too large: " + Node.Path);

            for (int I = 0; I < Groups; I++)
            {
                int Ind = AllocateBlock(Used);
                PutU16(Image, (long)Dind * BlockSize + I * 2, (ushort)Ind);
                int Count = Math.Min(PtrPerBlock, Blocks - Done);
                for (int Slot = 0; Slot < Count; Slot++)
                    PutU16(Image, (long)Ind * BlockSize + Slot * 2,
                        (ushort)DataBlocks[Done + Slot]);
                Done += Count;
            }
        }

        private int AllocateBlock(HashSet<int> Used)
        {
            if (NextBlock >= VolumeBlocks)
                throw new InvalidOperationException(
                    "V6 volume is too small for the requested files");
            int Block = NextBlock;
            NextBlock++;
            Used.Add(Block);
            return Block;
        }

        private void WriteInodes(byte[] Image)
        {
            foreach (var Node in Nodes)
            {
                long Offset = BlockSize * 2L + (Node.Ino - 1) * InodeSize;
                PutU16(Image, Offset + 0,
                    (ushort)(IAlloc | Node.Mode | TypeBits(Node.Kind) | Node.Perm));
                Image[Offset + 2] = Node.Nlink;
                Image[Offset + 3] = (byte)Node.Uid;
                Image[Offset + 4] = (byte)Node.Gid;
                PutU16(Image, Offset + 6, (ushort)(Node.Size & 0xFFFF));
                Image[Offset + 5] = (byte)((Node.Size >> 16) & 0xFF);
                for (int I = 0; I < 8; I++)
                    PutU16(Image, Offset + 8 + I * 2, Node.Addresses[I]);
                uint Now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                PutU16(Image, Offset + 24, (ushort)(Now >> 16));
                PutU16(Image, Offset + 26, (ushort)(Now & 0xFFFF));
                PutU16(Image, Offset + 28, (ushort)(Now >> 16));
                PutU16(Image, Offset + 30, (ushort)(Now & 0xFFFF));
            }
        }

        private void WriteSuperblock(byte[] Image, HashSet<int> Used)
        {
            PutU16(Image, BlockSize + 0, (ushort)InodeBlocks);
            PutU16(Image, BlockSize + 2, (ushort)VolumeBlocks);

            // Build the free list exactly like V6 free(): up to 100 entries in
            // the superblock; a full list is stored in the block being freed,
            // which then becomes the new head entry.
            var Free = new List<int>();
            for (int Block = FirstDataBlock; Block < VolumeBlocks; Block++)
                if (!Used.Contains(Block))
                    Free.Add(Block);

            var Array = new ushort[NicFree];
            int NFree = 0;
            foreach (var Block in Free)
            {
                if (NFree <= 0)
                {
                    NFree = 1;
                    Array[0] = 0;
                }

                if (NFree >= NicFree)
                {
                    PutU16(Image, (long)Block * BlockSize, (ushort)NFree);
                    for (int I = 0; I < NFree; I++)
                        PutU16(Image, (long)Block * BlockSize + 2 + I * 2, Array[I]);
                    NFree = 0;
                }

                Array[NFree] = (ushort)Block;
                NFree++;
            }

            PutU16(Image, BlockSize + 4, (ushort)NFree);
            for (int I = 0; I < NFree; I++)
                PutU16(Image, BlockSize + 6 + I * 2, Array[I]);

            // Free inode list: the first 100 unused inode numbers.
            int TotalInodes = InodeBlocks * InodesPerBlock;
            var UsedInodes = new HashSet<uint>();
            foreach (var Node in Nodes)
                UsedInodes.Add(Node.Ino);

            int NInode = 0;
            for (int Ino = 1; (Ino <= TotalInodes) && (NInode < NicInode); Ino++)
            {
                if (UsedInodes.Contains((uint)Ino))
                    continue;
                PutU16(Image, BlockSize + 208 + NInode * 2, (ushort)Ino);
                NInode++;
            }

            PutU16(Image, BlockSize + 206, (ushort)NInode);
            Image[BlockSize + 408] = 0;
            Image[BlockSize + 409] = 0;
            Image[BlockSize + 410] = 0;
            Image[BlockSize + 411] = 0;

            uint Now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            PutU16(Image, BlockSize + 412, (ushort)(Now >> 16));
            PutU16(Image, BlockSize + 414, (ushort)(Now & 0xFFFF));
        }

        private static ushort TypeBits(Kind Kind)
        {
            switch (Kind)
            {
                case Kind.Dir: return IfDir;
                case Kind.Char: return IfChr;
                case Kind.Block: return IfBlk;
                default: return 0;
            }
        }

        public static long ImageSize(LinuxFilesystem Fs)
        {
            if (Fs.FsSize > 0)
                return Fs.FsSize;

            long Content = Fs.GetContentSize();
            long Size = Content + Content / 2 + 1024L * 1024;
            if (Size < 1024L * 1024)
                Size = 1024L * 1024;
            return (Size / BlockSize) * BlockSize;
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/") || (Path == "."))
                return "";
            string Result = Path.Replace('\\', '/').Trim();
            if (Result.StartsWith("/", StringComparison.Ordinal))
                Result = Result.Substring(1);
            return Result.TrimEnd('/');
        }

        private static string ParentOf(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return (Pos < 0) ? "" : Path.Substring(0, Pos);
        }

        private static string NameOf(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return (Pos < 0) ? Path : Path.Substring(Pos + 1);
        }

        private static void PutU16(byte[] Data, long Offset, ushort Value)
        {
            int O = (int)Offset;
            Data[O] = (byte)(Value & 0xFF);
            Data[O + 1] = (byte)((Value >> 8) & 0xFF);
        }
    }
}
