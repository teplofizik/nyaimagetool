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
    /// Builds an xv6 filesystem exactly like the MIT mkfs: boot block, superblock,
    /// log blocks, inode blocks, allocation bitmap and data. Supports the
    /// 1024-byte block layout of xv6-riscv and the 512-byte one of xv6-public.
    /// Inode slots follow xv6 (`inum % IPB`, slot 0 of the first inode block is
    /// unused), directories are 16-byte entries and large files use the single
    /// indirect block. The root directory size is rounded up to a whole block
    /// like mkfs does, so building the same file set is byte-identical.
    /// </summary>
    public sealed class Xv6FsWriter : Writer
    {
        public const uint Magic = 0x10203040;

        private const int InodeSize = 64;
        private const int DirEntrySize = 16;
        private const int NameLength = 14;
        private const int DirectCount = 12;
        private const int DefaultInodes = 200;
        private const int DefaultLog = 31;
        private const int DefaultBlocks = 2000;

        private const short TypeDir = 1;
        private const short TypeFile = 2;
        private const short TypeDevice = 3;

        private enum Kind
        {
            Dir,
            File,
            Device
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public Kind Kind;
            public byte[] Content;
            public short Major;
            public short Minor;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public uint Ino;
            public uint Size;
            public readonly uint[] Addresses = new uint[DirectCount + 1];
        }

        private readonly long VolumeBytes;
        private readonly int BlockSize;
        private readonly int NInodes;
        private readonly int NLog;

        private byte[] FsData;

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> ByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private Node Root;

        private int IPB;
        private int IndirectCount;
        private int BPB;
        private int InodeBlocks;
        private int BitmapBlocks;
        private int MetaBlocks;
        private int VolumeBlocks;
        private int NextBlock;

        public Xv6FsWriter(long VolumeBytes, int BlockSize = 1024, int Inodes = DefaultInodes,
            int LogBlocks = DefaultLog)
        {
            if (VolumeBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(VolumeBytes));
            if ((BlockSize != 512) && (BlockSize != 1024))
                throw new ArgumentOutOfRangeException(nameof(BlockSize), "xv6 block size must be 512 or 1024");
            if ((Inodes < 2) || (Inodes > 65536))
                throw new ArgumentOutOfRangeException(nameof(Inodes));
            if ((LogBlocks < 1) || (LogBlocks > 4096))
                throw new ArgumentOutOfRangeException(nameof(LogBlocks));

            this.VolumeBytes = VolumeBytes;
            this.BlockSize = BlockSize;
            this.NInodes = Inodes;
            this.NLog = LogBlocks;
        }

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public static long ImageSize(LinuxFilesystem Fs, int BlockSize = 1024)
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

            long Blocks = VolumeBytes / BlockSize;
            if ((Blocks < 4) || (Blocks > 0x7FFFFFFF))
                return false;

            if (!Layout((int)Blocks))
                return false;

            if (Nodes.Count >= NInodes)
            {
                return false;
            }

            foreach (var Node in Nodes)
            {
                if (Encoding.UTF8.GetByteCount(Node.Name) > NameLength)
                {
                    return false;
                }
            }

            try
            {
                int Needed = 0;
                foreach (var Node in Nodes)
                    Needed += BlocksFor(Node);
                if (NextBlock + Needed > VolumeBlocks)
                {
                    return false;
                }
            }
            catch (InvalidOperationException)
            {
                return false;
            }

            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryBuild(Fs))
                throw new InvalidOperationException(
                    "xv6 supports files, directories and devices with 14-byte names " +
                    "and 512/1024-byte blocks");
        }

        private bool TryBuild(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null) || !Collect(Fs))
                return false;

            if ((VolumeBytes < 4 * BlockSize) || ((VolumeBytes % BlockSize) != 0))
                return false;

            VolumeBlocks = (int)(VolumeBytes / BlockSize);
            if (!Layout(VolumeBlocks))
                return false;

            if (Nodes.Count >= NInodes)
                return false;

            var Image = new byte[(long)VolumeBlocks * BlockSize];
            var Bitmap = new byte[(long)BitmapBlocks * BlockSize];
            NextBlock = MetaBlocks;
            uint NextIno = 2;

            Root.Ino = 1;
            Assign(Root, ref NextIno);

            try
            {
                AllocateTree(Root, Image, Bitmap);
            }
            catch (InvalidOperationException E)
            {
                return false;
            }

            WriteInodes(Image);
            WriteBitmap(Image, Bitmap);
            WriteSuperblock(Image);

            FsData = Image;
            return true;
        }

        private bool Layout(int Blocks)
        {
            IPB = BlockSize / InodeSize;
            IndirectCount = BlockSize / 4;
            BPB = BlockSize * 8;

            InodeBlocks = NInodes / IPB + 1;
            BitmapBlocks = Blocks / BPB + 1;
            MetaBlocks = 2 + NLog + InodeBlocks + BitmapBlocks;

            if ((MetaBlocks + 1 >= Blocks) || (NLog < 1))
                return false;

            VolumeBlocks = Blocks;
            NextBlock = MetaBlocks;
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
                else if ((Item.ItemType == FilesystemItemType.Character) ||
                         (Item.ItemType == FilesystemItemType.Block))
                {
                    var Device = AddNode(ItemPath, Node, Kind.Device);
                    if (Device == null)
                        return false;
                    if (Item.ItemType == FilesystemItemType.Character)
                    {
                        var C = Item as NyaFs.Filesystem.Universal.Items.Char;
                        Device.Major = (short)(C?.Major ?? 0);
                        Device.Minor = (short)(C?.Minor ?? 0);
                    }
                    else
                    {
                        var B = Item as NyaFs.Filesystem.Universal.Items.Block;
                        Device.Major = (short)(B?.Major ?? 0);
                        Device.Minor = (short)(B?.Minor ?? 0);
                    }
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
                Node.Ino = NextIno;
                NextIno++;
            }

            foreach (var Child in Node.Children)
                Assign(Child, ref NextIno);
        }

        private int BlocksFor(Node Node)
        {
            if (Node.Kind == Kind.Device)
                return 0;

            int Bytes = (Node.Kind == Kind.Dir) ? DirectoryBytes(Node) : Node.Content.Length;
            int Blocks = (Bytes + BlockSize - 1) / BlockSize;
            if (Blocks > DirectCount + IndirectCount)
                throw new InvalidOperationException("xv6 file is too large: " + Node.Path);
            if (Blocks <= DirectCount)
                return Blocks;
            return Blocks + 1;
        }

        private int DirectoryBytes(Node Dir)
        {
            int Bytes = (2 + Dir.Children.Count) * DirEntrySize;
            if (Dir == Root)
                Bytes = ((Bytes / BlockSize) + 1) * BlockSize;
            return Bytes;
        }

        private void AllocateTree(Node Node, byte[] Image, byte[] Bitmap)
        {
            if (Node.Kind == Kind.Dir)
                WriteData(Node, DirectoryData(Node), Image, Bitmap);
            else if (Node.Kind == Kind.File)
                WriteData(Node, Node.Content, Image, Bitmap);

            foreach (var Child in Node.Children)
                AllocateTree(Child, Image, Bitmap);
        }

        private byte[] DirectoryData(Node Dir)
        {
            int Count = 2 + Dir.Children.Count;
            int Bytes = DirectoryBytes(Dir);
            var Data = new byte[Bytes];

            WriteEntry(Data, 0, (ushort)Dir.Ino, ".");
            WriteEntry(Data, DirEntrySize,
                (ushort)((Dir.Parent != null) ? Dir.Parent.Ino : Dir.Ino), "..");
            for (int I = 0; I < Dir.Children.Count; I++)
                WriteEntry(Data, (2 + I) * DirEntrySize, (ushort)Dir.Children[I].Ino,
                    Dir.Children[I].Name);

            return Data;
        }

        private static void WriteEntry(byte[] Data, int Offset, ushort Ino, string Name)
        {
            Data[Offset] = (byte)(Ino & 0xFF);
            Data[Offset + 1] = (byte)(Ino >> 8);

            var Bytes = Encoding.UTF8.GetBytes(Name);
            if (Bytes.Length > NameLength)
                throw new InvalidOperationException("xv6 name is too long: " + Name);
            Array.Copy(Bytes, 0, Data, Offset + 2, Bytes.Length);
        }

        private void WriteData(Node Node, byte[] Data, byte[] Image, byte[] Bitmap)
        {
            int Blocks = (Data.Length + BlockSize - 1) / BlockSize;
            if ((Blocks == 0) && (Data.Length == 0))
                return;
            if (Blocks > DirectCount + IndirectCount)
                throw new InvalidOperationException("xv6 file is too large: " + Node.Path);

            for (int I = 0; I < Blocks; I++)
            {
                uint Zone;
                if (I < DirectCount)
                {
                    Zone = (uint)NextBlock++;
                    Node.Addresses[I] = Zone;
                }
                else
                {
                    if (Node.Addresses[DirectCount] == 0)
                        Node.Addresses[DirectCount] = (uint)NextBlock++;
                    Zone = (uint)NextBlock++;
                    long Pointer = (long)Node.Addresses[DirectCount] * BlockSize +
                        (I - DirectCount) * 4;
                    PutU32(Image, Pointer, Zone);
                }

                int Length = Math.Min(BlockSize, Data.Length - I * BlockSize);
                Array.Copy(Data, I * BlockSize, Image, (long)Zone * BlockSize, Length);
            }

            Node.Size = (uint)Data.Length;
        }

        private void WriteInodes(byte[] Image)
        {
            foreach (var Node in Nodes)
            {
                long Block = Node.Ino / (uint)IPB + (uint)(2 + NLog);
                long Offset = Block * BlockSize + (Node.Ino % (uint)IPB) * InodeSize;

                PutU16(Image, Offset + 0, (ushort)TypeOf(Node));
                PutU16(Image, Offset + 2, (ushort)Node.Major);
                PutU16(Image, Offset + 4, (ushort)Node.Minor);
                PutU16(Image, Offset + 6, 1);
                PutU32(Image, Offset + 8, Node.Size);
                for (int I = 0; I <= DirectCount; I++)
                    PutU32(Image, Offset + 12 + I * 4, Node.Addresses[I]);
            }
        }

        private static ushort TypeOf(Node Node)
        {
            switch (Node.Kind)
            {
                case Kind.Dir: return (ushort)TypeDir;
                case Kind.Device: return (ushort)TypeDevice;
                default: return (ushort)TypeFile;
            }
        }

        private void WriteBitmap(byte[] Image, byte[] Bitmap)
        {
            for (int I = 0; I < NextBlock; I++)
                Bitmap[I >> 3] |= (byte)(1 << (I & 7));

            long Offset = (long)(2 + NLog + InodeBlocks) * BlockSize;
            Array.Copy(Bitmap, 0, Image, Offset, Bitmap.Length);
        }

        private void WriteSuperblock(byte[] Image)
        {
            long Offset = BlockSize;
            PutU32(Image, Offset + 0, Magic);
            PutU32(Image, Offset + 4, (uint)VolumeBlocks);
            PutU32(Image, Offset + 8, (uint)(VolumeBlocks - MetaBlocks));
            PutU32(Image, Offset + 12, (uint)NInodes);
            PutU32(Image, Offset + 16, (uint)NLog);
            PutU32(Image, Offset + 20, 2);
            PutU32(Image, Offset + 24, (uint)(2 + NLog));
            PutU32(Image, Offset + 28, (uint)(2 + NLog + InodeBlocks));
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
