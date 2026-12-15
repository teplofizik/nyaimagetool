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
    /// Builds an rCore easy-fs volume (BLOCK_SZ = 512): block 0 superblock, inode
    /// bitmap, inode area (128-byte inodes, 4 per block), data bitmap and data
    /// area. Inode numbers start at 0 (root), directories are 32-byte entries
    /// (28-byte name + u32 inode) with no "." or "..", data block numbers are
    /// relative to the data area and both bitmaps are LSB-first.
    /// </summary>
    public sealed class EfsWriter : Writer
    {
        public const uint Magic = 0x3B800001;

        private const int BlockSize = 512;
        private const int InodeSize = 128;
        private const int InodesPerBlock = BlockSize / InodeSize;
        private const int DirEntrySize = 32;
        private const int NameLength = 28;
        private const int DirectCount = 28;
        private const int IndirectCount = BlockSize / 4;
        private const int DefaultBlocks = 4096;
        private const int DefaultInodeBitmapBlocks = 1;

        private const byte TypeFile = 0;
        private const byte TypeDir = 1;

        private sealed class Node
        {
            public string Path;
            public string Name;
            public bool IsDir;
            public byte[] Content;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public uint Ino;
            public uint Size;
            public uint Indirect1;
            public uint Indirect2;
            public readonly uint[] Direct = new uint[DirectCount];
        }

        private readonly long VolumeBytes;
        private readonly int RequestedInodeBitmapBlocks;

        private byte[] FsData;

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> ByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private Node Root;

        private int TotalBlocks;
        private int InodeBitmapBlocks;
        private int InodeAreaBlocks;
        private int DataBitmapBlocks;
        private int DataAreaBlocks;
        private int InodeAreaStart;
        private int DataBitmapStart;
        private int DataAreaStart;
        private uint InodeCount;
        private uint NextData;

        public EfsWriter(long VolumeBytes, int InodeBitmapBlocks = DefaultInodeBitmapBlocks)
        {
            if (VolumeBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(VolumeBytes));
            if (InodeBitmapBlocks < 1)
                throw new ArgumentOutOfRangeException(nameof(InodeBitmapBlocks));

            this.VolumeBytes = VolumeBytes;
            this.RequestedInodeBitmapBlocks = InodeBitmapBlocks;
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
            if (!Layout(Blocks))
                return false;

            if (Nodes.Count > InodeCount)
            {
                return false;
            }

            foreach (var Node in Nodes)
            {
                if (Encoding.UTF8.GetByteCount(Node.Name) > 27)
                {
                    return false;
                }
            }

            try
            {
                long Needed = 0;
                foreach (var Node in Nodes)
                    Needed += BlocksFor(Node);
                if (Needed > DataAreaBlocks)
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
                    "easy-fs supports files and directories with 27-byte names " +
                    "and 512-byte blocks");
        }

        private bool TryBuild(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null) || !Collect(Fs))
                return false;

            if ((VolumeBytes < 3 * BlockSize) || ((VolumeBytes % BlockSize) != 0))
                return false;

            TotalBlocks = (int)(VolumeBytes / BlockSize);
            if (!Layout(TotalBlocks))
                return false;

            if (Nodes.Count > InodeCount)
                return false;

            var Image = new byte[(long)TotalBlocks * BlockSize];
            NextData = 0;
            uint NextIno = 1;

            Root.Ino = 0;
            Root.IsDir = true;
            Assign(Root, ref NextIno);

            try
            {
                AllocateTree(Root, Image);
            }
            catch (InvalidOperationException E)
            {
                return false;
            }

            WriteInodes(Image);
            WriteBitmaps(Image);
            WriteSuperblock(Image);

            FsData = Image;
            return true;
        }

        private bool Layout(int Blocks)
        {
            InodeBitmapBlocks = RequestedInodeBitmapBlocks;
            InodeCount = (uint)InodeBitmapBlocks * (uint)(BlockSize * 8);
            InodeAreaBlocks = (int)((InodeCount * InodeSize + BlockSize - 1) / BlockSize);

            int InodeTotal = InodeBitmapBlocks + InodeAreaBlocks;
            int DataTotal = Blocks - 1 - InodeTotal;
            if (DataTotal < 2)
                return false;

            DataBitmapBlocks = (DataTotal + 4096) / 4097;
            DataAreaBlocks = DataTotal - DataBitmapBlocks;
            if (DataAreaBlocks < 1)
                return false;

            InodeAreaStart = 1 + InodeBitmapBlocks;
            DataBitmapStart = 1 + InodeBitmapBlocks + InodeAreaBlocks;
            DataAreaStart = DataBitmapStart + DataBitmapBlocks;

            TotalBlocks = Blocks;
            return DataAreaStart + DataAreaBlocks == Blocks;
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
            var Node = AddNode(Path, Parent, true);
            if (Node == null)
                return false;
            Node.IsDir = true;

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
                    var File = AddNode(ItemPath, Node, false);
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

        private Node AddNode(string Path, Node Parent, bool IsDir)
        {
            if (ByPath.ContainsKey(Path))
            {
                return null;
            }

            var Node = new Node
            {
                Path = Path,
                Name = NameOf(Path),
                IsDir = IsDir,
                Parent = Parent
            };

            if (Path.Length == 0)
            {
                if (!IsDir)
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

        private long BlocksFor(Node Node)
        {
            long Bytes = Node.IsDir ? DirectoryBytes(Node) : Node.Content.Length;
            long Blocks = (Bytes + BlockSize - 1) / BlockSize;
            if (Blocks <= DirectCount)
                return Blocks;
            if (Blocks <= DirectCount + IndirectCount)
                return Blocks + 1;
            if (Blocks <= DirectCount + IndirectCount + IndirectCount * IndirectCount)
                return Blocks + 2 + (Blocks - DirectCount - IndirectCount +
                    IndirectCount - 1) / IndirectCount;
            throw new InvalidOperationException("easy-fs file is too large: " + Node.Path);
        }

        private long DirectoryBytes(Node Dir) => (long)Dir.Children.Count * DirEntrySize;

        private void AllocateTree(Node Node, byte[] Image)
        {
            if (Node.IsDir)
                WriteData(Node, DirectoryData(Node), Image);
            else
                WriteData(Node, Node.Content, Image);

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
                    throw new InvalidOperationException("easy-fs name is too long: " + Child.Name);
                Array.Copy(Name, 0, Data, I * DirEntrySize, Name.Length);
                PutU32(Data, I * DirEntrySize + NameLength, Child.Ino);
            }
            return Data;
        }

        private void WriteData(Node Node, byte[] Data, byte[] Image)
        {
            long Blocks = (Data.Length + BlockSize - 1) / BlockSize;
            if (Blocks > DirectCount + IndirectCount + IndirectCount * IndirectCount)
                throw new InvalidOperationException("easy-fs file is too large: " + Node.Path);

            for (int I = 0; I < Blocks; I++)
            {
                if (I >= DirectCount && I < DirectCount + IndirectCount)
                {
                    if (Node.Indirect1 == 0)
                        Node.Indirect1 = AllocateData(Image);
                }
                else if (I >= DirectCount + IndirectCount)
                {
                    if (Node.Indirect2 == 0)
                        Node.Indirect2 = AllocateData(Image);

                    int InnerIndex = (I - DirectCount - IndirectCount) / IndirectCount;
                    int Slot = (I - DirectCount - IndirectCount) % IndirectCount;
                    uint Inner = ReadPointer(Image, Node.Indirect2, InnerIndex);
                    if (Inner == 0)
                    {
                        Inner = AllocateData(Image);
                        PutPointer(Image, Node.Indirect2, InnerIndex, Inner);
                    }

                    uint Zone = AllocateData(Image);
                    PutPointer(Image, Inner, Slot, Zone);
                    CopyBlock(Image, Zone, Data, I);
                    continue;
                }

                uint Id = AllocateData(Image);
                if (I < DirectCount)
                    Node.Direct[I] = Id;
                else
                    PutPointer(Image, Node.Indirect1, I - DirectCount, Id);

                CopyBlock(Image, Id, Data, I);
            }

            Node.Size = (uint)Data.Length;
        }

        private uint AllocateData(byte[] Image)
        {
            if (NextData >= DataAreaBlocks)
                throw new InvalidOperationException("easy-fs image has no room for the requested files");
            return NextData++;
        }

        private void CopyBlock(byte[] Image, uint Id, byte[] Data, int Index)
        {
            long Offset = ((long)DataAreaStart + Id) * BlockSize;
            int Length = Math.Min(BlockSize, Data.Length - Index * BlockSize);
            Array.Copy(Data, Index * BlockSize, Image, Offset, Length);
        }

        private uint ReadPointer(byte[] Image, uint BlockId, int Index)
        {
            long Offset = ((long)DataAreaStart + BlockId) * BlockSize + Index * 4;
            return (uint)(Image[Offset] | (Image[Offset + 1] << 8) |
                (Image[Offset + 2] << 16) | (Image[Offset + 3] << 24));
        }

        private void PutPointer(byte[] Image, uint Id, int Index, uint Value)
        {
            long Offset = ((long)DataAreaStart + Id) * BlockSize + Index * 4;
            PutU32(Image, Offset, Value);
        }

        private void WriteInodes(byte[] Image)
        {
            foreach (var Node in Nodes)
            {
                long Block = InodeAreaStart + Node.Ino / InodesPerBlock;
                long Offset = Block * BlockSize + (Node.Ino % InodesPerBlock) * InodeSize;

                PutU32(Image, Offset, Node.Size);
                for (int I = 0; I < DirectCount; I++)
                    PutU32(Image, Offset + 4 + I * 4, Node.Direct[I]);
                PutU32(Image, Offset + 116, Node.Indirect1);
                PutU32(Image, Offset + 120, Node.Indirect2);
                Image[Offset + 124] = Node.IsDir ? TypeDir : TypeFile;
            }
        }

        private void WriteBitmaps(byte[] Image)
        {
            // The inode bitmap starts at block 1; bits are numbered from inode 0.
            for (int I = 0; I < Nodes.Count; I++)
                Image[BlockSize + (I >> 3)] |= (byte)(1 << (I & 7));

            for (int I = 0; I < NextData; I++)
            {
                long Offset = (long)DataBitmapStart * BlockSize + (I >> 3);
                Image[Offset] |= (byte)(1 << (I & 7));
            }
        }

        private void WriteSuperblock(byte[] Image)
        {
            PutU32(Image, 0, Magic);
            PutU32(Image, 4, (uint)TotalBlocks);
            PutU32(Image, 8, (uint)InodeBitmapBlocks);
            PutU32(Image, 12, (uint)InodeAreaBlocks);
            PutU32(Image, 16, (uint)DataBitmapBlocks);
            PutU32(Image, 20, (uint)DataAreaBlocks);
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
