using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsEducational
{
    /// <summary>
    /// Builds a ucore SFS volume: 4096-byte blocks, superblock in block 0, the
    /// root inode in block 1, the block free map from block 2, inodes stored at
    /// their own block number (inode number = block number), directories with
    /// one whole block per entry (u32 inode + 256-byte name) and 12 direct plus
    /// one indirect block per inode. The free map marks used blocks with 0 and
    /// free blocks with 1, LSB-first.
    /// </summary>
    public sealed class SfsWriter : Writer
    {
        public const uint Magic = 0x2F8DBE2A;

        private const int BlockSize = 4096;
        private const int InodeSize = 64;
        private const int DirEntrySize = 260;
        private const int NameLength = 255;
        private const int DirectCount = 12;
        private const int IndirectCount = BlockSize / 4;
        private const int DefaultBlocks = 1024;
        private const uint RootIno = 1;

        private const ushort TypeFile = 1;
        private const ushort TypeDir = 2;
        private const ushort TypeLink = 3;

        private enum Kind
        {
            File,
            Dir,
            Link
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public Kind Kind;
            public byte[] Content;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public uint Ino;
            public uint Size;
            public uint Blocks;
            public uint Indirect;
            public readonly uint[] Direct = new uint[DirectCount];
        }

        private readonly long VolumeBytes;
        private readonly string Info;

        private byte[] FsData;

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> ByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private Node Root;

        private int TotalBlocks;
        private int FreeMapBlocks;
        private int NextBlock;

        public SfsWriter(long VolumeBytes, string Info = null)
        {
            if (VolumeBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(VolumeBytes));

            this.VolumeBytes = VolumeBytes;
            this.Info = String.IsNullOrEmpty(Info) ? "simple file system" : Info;
        }

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public static long ImageSize(LinuxFilesystem Fs)
        {
            if (Fs.FsSize > 0)
                return (Fs.FsSize / BlockSize) * BlockSize;

            return (long)DefaultBlocks * BlockSize;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            if (!Collect(Fs))
                return false;

            if ((VolumeBytes <= 0) || ((VolumeBytes % BlockSize) != 0))
                return false;

            int Blocks = (int)(VolumeBytes / BlockSize);
            if ((Blocks < 3) || ((long)Blocks * BlockSize != VolumeBytes))
                return false;

            int MapBlocks = (Blocks + BlockSize * 8 - 1) / (BlockSize * 8);
            if (2 + MapBlocks >= Blocks)
                return false;

            foreach (var Node in Nodes)
            {
                if (Encoding.UTF8.GetByteCount(Node.Name) > NameLength)
                {
                    return false;
                }
                if (Node.Kind != Kind.Dir)
                {
                    int Bytes = Node.Content.Length;
                    int FileBlocks = (Bytes + BlockSize - 1) / BlockSize;
                    if (FileBlocks > DirectCount + IndirectCount)
                    {
                        return false;
                    }
                }
            }

            long Needed = 2 + MapBlocks + (Nodes.Count - 1);
            foreach (var Node in Nodes)
                Needed += BlocksFor(Node);

            if (Needed > Blocks)
            {
                return false;
            }

            return true;
        }

        private static int BlocksFor(Node Node)
        {
            int DataBlocks = (Node.Kind == Kind.Dir)
                ? 2 + Node.Children.Count
                : (Node.Content.Length + BlockSize - 1) / BlockSize;
            return DataBlocks + ((DataBlocks > DirectCount) ? 1 : 0);
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryBuild(Fs))
                throw new InvalidOperationException(
                    "ucore SFS supports files, directories and symlinks with " +
                    "255-byte names and 4096-byte blocks");
        }

        private bool TryBuild(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null) || !Collect(Fs))
                return false;

            if ((VolumeBytes < 3 * BlockSize) || ((VolumeBytes % BlockSize) != 0))
                return false;

            TotalBlocks = (int)(VolumeBytes / BlockSize);
            FreeMapBlocks = (TotalBlocks + BlockSize * 8 - 1) / (BlockSize * 8);
            int MetaEnd = 2 + FreeMapBlocks;
            if (MetaEnd >= TotalBlocks)
                return false;

            if ((long)MetaEnd + Nodes.Count - 1 >= TotalBlocks)
                return false;

            var Image = new byte[(long)TotalBlocks * BlockSize];
            NextBlock = MetaEnd;
            uint NextIno = (uint)MetaEnd;

            Root.Ino = RootIno;
            Root.Kind = Kind.Dir;
            Assign(Root, ref NextIno);
            NextBlock = (int)NextIno;

            try
            {
                AllocateTree(Root, Image);
            }
            catch (InvalidOperationException E)
            {
                return false;
            }

            WriteInodes(Image);
            WriteFreemap(Image);
            WriteSuperblock(Image);

            FsData = Image;
            return true;
        }

        private bool Collect(LinuxFilesystem Fs)
        {
            Nodes.Clear();
            ByPath.Clear();
            Root = null;

            if (!CollectDirectory(Fs.Fs.Root, null))
                return false;

            return Root != null;
        }

        private bool CollectDirectory(Dir Dir, Node Parent)
        {
            string Path = Normalize(Dir.Filename);
            var Node = AddNode(Path, Parent, Kind.Dir);
            if (Node == null)
                return false;

            foreach (var Item in Dir.Items)
            {
                string ItemPath = Normalize(Item.Filename);

                if (Item.ItemType == FilesystemItemType.Directory)
                {
                    if (!CollectDirectory(Item as Dir, Node))
                        return false;
                }
                else if (Item.ItemType == FilesystemItemType.File)
                {
                    var File = AddNode(ItemPath, Node, Kind.File);
                    if (File == null)
                        return false;
                    File.Content = (Item as NyaFs.Filesystem.Universal.Items.File)?.Content
                        ?? Array.Empty<byte>();
                }
                else if (Item.ItemType == FilesystemItemType.SymLink)
                {
                    var Link = AddNode(ItemPath, Node, Kind.Link);
                    if (Link == null)
                        return false;
                    Link.Content = Encoding.UTF8.GetBytes(
                        (Item as NyaFs.Filesystem.Universal.Items.SymLink)?.Target ?? "");
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        private Node AddNode(string Path, Node Parent, Kind Kind)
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
            Nodes.Add(Node);
            return Node;
        }

        private void Assign(Node Node, ref uint NextIno)
        {
            if (Node != Root)
            {
                if (NextIno >= TotalBlocks)
                    throw new InvalidOperationException("ucore SFS image is too small for the inodes");
                Node.Ino = NextIno;
                NextIno++;
            }

            foreach (var Child in Node.Children)
                Assign(Child, ref NextIno);
        }

        private void AllocateTree(Node Node, byte[] Image)
        {
            if (Node.Kind == Kind.Dir)
            {
                int Count = 2 + Node.Children.Count;
                var Entries = new List<(uint Ino, string Name)>(Count)
                {
                    (Node.Ino, "."),
                    ((Node.Parent != null) ? Node.Parent.Ino : Node.Ino, "..")
                };
                foreach (var Child in Node.Children)
                    Entries.Add((Child.Ino, Child.Name));

                for (int I = 0; I < Entries.Count; I++)
                {
                    uint EntryBlock = AllocateBlock();
                    WriteEntry(Image, EntryBlock, Entries[I].Ino, Entries[I].Name);
                    SetDataBlock(Node, I, EntryBlock, Image);
                    Node.Blocks++;
                }
                Node.Size = (uint)(Entries.Count * 256);
            }
            else
            {
                int Blocks = (Node.Content.Length + BlockSize - 1) / BlockSize;
                if (Blocks > DirectCount + IndirectCount)
                    throw new InvalidOperationException("ucore SFS file is too large: " + Node.Path);

                for (int I = 0; I < Blocks; I++)
                {
                    uint Block = AllocateBlock();
                    int Length = Math.Min(BlockSize, Node.Content.Length - I * BlockSize);
                    Array.Copy(Node.Content, I * BlockSize, Image, (long)Block * BlockSize, Length);
                    SetDataBlock(Node, I, Block, Image);
                    Node.Blocks++;
                }
                Node.Size = (uint)Node.Content.Length;
            }

            foreach (var Child in Node.Children)
                AllocateTree(Child, Image);
        }

        private void SetDataBlock(Node Node, int Index, uint Block, byte[] Image)
        {
            if (Index < DirectCount)
            {
                Node.Direct[Index] = Block;
                return;
            }

            if (Node.Indirect == 0)
                Node.Indirect = AllocateBlock();

            int Slot = Index - DirectCount;
            PutU32(Image, (long)Node.Indirect * BlockSize + Slot * 4, Block);
        }

        private uint AllocateBlock()
        {
            if (NextBlock >= TotalBlocks)
                throw new InvalidOperationException("ucore SFS image has no room for the requested files");
            return (uint)NextBlock++;
        }

        private static void WriteEntry(byte[] Image, uint Block, uint Ino, string Name)
        {
            var Bytes = Encoding.UTF8.GetBytes(Name);
            if (Bytes.Length > NameLength)
                throw new InvalidOperationException("ucore SFS name is too long: " + Name);

            long Offset = (long)Block * BlockSize;
            PutU32(Image, Offset, Ino);
            Array.Copy(Bytes, 0, Image, Offset + 4, Bytes.Length);
        }

        private void WriteInodes(byte[] Image)
        {
            foreach (var Node in Nodes)
            {
                long Offset = (long)Node.Ino * BlockSize;

                PutU32(Image, Offset, Node.Size);
                PutU16(Image, Offset + 4, TypeOf(Node.Kind));
                PutU16(Image, Offset + 6, NlinksOf(Node));
                PutU32(Image, Offset + 8, Node.Blocks);
                for (int I = 0; I < DirectCount; I++)
                    PutU32(Image, Offset + 12 + I * 4, Node.Direct[I]);
                PutU32(Image, Offset + 60, Node.Indirect);
            }
        }

        private static ushort TypeOf(Kind Kind)
        {
            switch (Kind)
            {
                case Kind.Dir: return TypeDir;
                case Kind.Link: return TypeLink;
                default: return TypeFile;
            }
        }

        private static ushort NlinksOf(Node Node)
        {
            if (Node.Kind != Kind.Dir)
                return 1;

            int Subdirs = 0;
            foreach (var Child in Node.Children)
                if (Child.Kind == Kind.Dir)
                    Subdirs++;

            return (ushort)(2 + Subdirs);
        }

        private void WriteFreemap(byte[] Image)
        {
            long Offset = 2L * BlockSize;
            for (int Block = NextBlock; Block < TotalBlocks; Block++)
                Image[Offset + (Block >> 3)] |= (byte)(1 << (Block & 7));
        }

        private void WriteSuperblock(byte[] Image)
        {
            PutU32(Image, 0, Magic);
            PutU32(Image, 4, (uint)TotalBlocks);
            PutU32(Image, 8, (uint)(TotalBlocks - NextBlock));

            var Text = Encoding.UTF8.GetBytes(Info);
            int Length = Math.Min(Text.Length, 31);
            Array.Copy(Text, 0, Image, 12, Length);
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
            Data[O + 1] = (byte)(Value >> 8);
        }

        private static void PutU32(byte[] Data, long Offset, uint Value)
        {
            int O = (int)Offset;
            Data[O] = (byte)(Value & 0xFF);
            Data[O + 1] = (byte)((Value >> 8) & 0xFF);
            Data[O + 2] = (byte)((Value >> 16) & 0xFF);
            Data[O + 3] = (byte)((Value >> 24) & 0xFF);
        }
    }
}
