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
    /// Builds an OS/161 SFS volume: 512-byte blocks, the superblock in block 0,
    /// the root inode in block 1, the free map from block 2, one inode per
    /// block (inode number = block number), 15 direct plus one indirect block
    /// per inode, 64-byte directory entries (u32 inode + 60-byte name) and a
    /// free map that marks used blocks with 1 (LSB-first).
    /// </summary>
    public sealed class Sfs161Writer : Writer
    {
        public const uint Magic = 0xABADF001;

        private const int BlockSize = 512;
        private const int DirEntrySize = 64;
        private const int NameLength = 60;
        private const int DirectCount = 15;
        private const int IndirectCount = BlockSize / 4;
        private const int DefaultBlocks = 2048;

        private const ushort TypeFile = 1;
        private const ushort TypeDir = 2;

        private enum Kind
        {
            File,
            Dir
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
            public uint Indirect;
            public readonly uint[] Direct = new uint[DirectCount];
        }

        private readonly long VolumeBytes;
        private readonly string VolumeName;

        private byte[] FsData;

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> ByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private Node Root;

        private int TotalBlocks;
        private int FreeMapBlocks;
        private int NextBlock;

        public Sfs161Writer(long VolumeBytes, string VolumeName = null)
        {
            if (VolumeBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(VolumeBytes));

            this.VolumeBytes = VolumeBytes;
            this.VolumeName = String.IsNullOrEmpty(VolumeName) ? "os161" : VolumeName;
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
                if (Encoding.UTF8.GetByteCount(Node.Name) > NameLength - 1)
                {
                    return false;
                }
                if (Node.Kind != Kind.Dir)
                {
                    int Needed = (Node.Content.Length + BlockSize - 1) / BlockSize;
                    if (Needed > DirectCount + IndirectCount)
                    {
                        return false;
                    }
                }
            }

            long Total = 2 + MapBlocks + (Nodes.Count - 1);
            foreach (var Node in Nodes)
                Total += BlocksFor(Node);

            if (Total > Blocks)
            {
                return false;
            }

            return true;
        }

        private static int BlocksFor(Node Node)
        {
            int DataBlocks = (Node.Kind == Kind.Dir)
                ? (int)((Node.Children.Count * DirEntrySize + BlockSize - 1) / BlockSize)
                : (Node.Content.Length + BlockSize - 1) / BlockSize;
            return DataBlocks + ((DataBlocks > DirectCount) ? 1 : 0);
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryBuild(Fs))
                throw new InvalidOperationException(
                    "OS/161 SFS supports files and directories with 59-byte names " +
                    "and 512-byte blocks");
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
            if ((MetaEnd >= TotalBlocks) ||
                ((long)MetaEnd + Nodes.Count - 1 >= TotalBlocks))
                return false;

            var Image = new byte[(long)TotalBlocks * BlockSize];
            NextBlock = MetaEnd;
            uint NextIno = (uint)MetaEnd;

            Root.Ino = 1;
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
                    throw new InvalidOperationException("OS/161 SFS image is too small");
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
                var Data = DirectoryData(Node);
                Node.Size = (uint)Data.Length;
                WriteData(Node, Data, Image);
            }
            else
            {
                Node.Size = (uint)Node.Content.Length;
                WriteData(Node, Node.Content, Image);
            }

            foreach (var Child in Node.Children)
                AllocateTree(Child, Image);
        }

        private byte[] DirectoryData(Node Dir)
        {
            var Data = new byte[Dir.Children.Count * DirEntrySize];
            for (int I = 0; I < Dir.Children.Count; I++)
            {
                var Child = Dir.Children[I];
                var Name = Encoding.UTF8.GetBytes(Child.Name);
                if (Name.Length > NameLength - 1)
                    throw new InvalidOperationException("OS/161 SFS name is too long: " + Child.Name);
                PutU32(Data, I * DirEntrySize, Child.Ino);
                Array.Copy(Name, 0, Data, I * DirEntrySize + 4, Name.Length);
            }
            return Data;
        }

        private void WriteData(Node Node, byte[] Data, byte[] Image)
        {
            int Blocks = (Data.Length + BlockSize - 1) / BlockSize;
            if (Blocks > DirectCount + IndirectCount)
                throw new InvalidOperationException("OS/161 SFS file is too large: " + Node.Path);

            for (int I = 0; I < Blocks; I++)
            {
                uint Block = AllocateBlock();
                int Length = Math.Min(BlockSize, Data.Length - I * BlockSize);
                Array.Copy(Data, I * BlockSize, Image, (long)Block * BlockSize, Length);
                SetDataBlock(Node, I, Block, Image);
            }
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
                throw new InvalidOperationException(
                    "OS/161 SFS image has no room for the requested files");
            return (uint)NextBlock++;
        }

        private void WriteInodes(byte[] Image)
        {
            foreach (var Node in Nodes)
            {
                long Offset = (long)Node.Ino * BlockSize;

                PutU32(Image, Offset, Node.Size);
                PutU16(Image, Offset + 4, (Node.Kind == Kind.Dir) ? TypeDir : TypeFile);
                PutU16(Image, Offset + 6, 1);
                for (int I = 0; I < DirectCount; I++)
                    PutU32(Image, Offset + 8 + I * 4, Node.Direct[I]);
                PutU32(Image, Offset + 8 + DirectCount * 4, Node.Indirect);
            }
        }

        private void WriteFreemap(byte[] Image)
        {
            long Offset = 2L * BlockSize;
            for (int Block = 0; Block < NextBlock; Block++)
                Image[Offset + (Block >> 3)] |= (byte)(1 << (Block & 7));

            // Like mksfs, blocks past the volume are marked "in use".
            for (int Block = TotalBlocks; Block < FreeMapBlocks * BlockSize * 8; Block++)
                Image[Offset + (Block >> 3)] |= (byte)(1 << (Block & 7));
        }

        private void WriteSuperblock(byte[] Image)
        {
            PutU32(Image, 0, Magic);
            PutU32(Image, 4, (uint)TotalBlocks);

            var Name = Encoding.ASCII.GetBytes(VolumeName);
            int Length = Math.Min(Name.Length, 31);
            Array.Copy(Name, 0, Image, 8, Length);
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
