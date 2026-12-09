using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsEducational
{
    /// <summary>
    /// Read-only rCore easy-fs reader (BLOCK_SZ = 512). Layout: block 0 is the
    /// superblock, then the inode bitmap, the inode area, the data bitmap and
    /// the data area. Inode numbers start at 0 (root), inodes are 128 bytes
    /// (4 per block), directories are 32-byte entries (28-byte name + u32
    /// inode), data block numbers are relative to the data area and the
    /// bitmaps are LSB-first.
    /// </summary>
    public sealed class EfsReader : IFilesystemReader
    {
        public const uint Magic = 0x3B800001;

        private const int BlockSize = 512;
        private const int InodeSize = 128;
        private const int InodesPerBlock = BlockSize / InodeSize;
        private const int DirEntrySize = 32;
        private const int NameLength = 28;
        private const int DirectCount = 28;
        private const int IndirectCount = BlockSize / 4;

        private const byte TypeFile = 0;
        private const byte TypeDir = 1;

        private sealed class Inode
        {
            public uint Number;
            public uint Size;
            public byte Type;
            public uint[] Addresses;
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public FilesystemItemType Type;
            public Inode Inode;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly uint TotalBlocks;
        private readonly uint InodeBitmapBlocks;
        private readonly uint InodeAreaBlocks;
        private readonly uint DataBitmapBlocks;
        private readonly uint DataAreaBlocks;
        private readonly uint InodeAreaStart;
        private readonly uint DataBitmapStart;
        private readonly uint DataAreaStart;
        private readonly uint InodeCount;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly Node Root;

        public long VolumeBytes => Data.Length;

        public EfsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryReadSuperblock(this.Data, out TotalBlocks, out InodeBitmapBlocks,
                out InodeAreaBlocks, out DataBitmapBlocks, out DataAreaBlocks))
                throw new InvalidOperationException("Not an easy-fs filesystem");

            InodeAreaStart = 1 + InodeBitmapBlocks;
            DataBitmapStart = 1 + InodeBitmapBlocks + InodeAreaBlocks;
            DataAreaStart = DataBitmapStart + DataBitmapBlocks;
            InodeCount = InodeBitmapBlocks * (uint)(BlockSize * 8);

            var RootInode = ReadInode(0);
            if (RootInode == null)
                throw new InvalidOperationException("easy-fs: cannot read the root inode");

            Root = new Node
            {
                Name = "",
                Path = "",
                Type = FilesystemItemType.Directory,
                Inode = RootInode
            };
            Nodes[""] = Root;
            Build(Root, new HashSet<uint> { 0 });
        }

        public static bool IsEfs(byte[] Data) =>
            TryReadSuperblock(Data, out _, out _, out _, out _, out _);

        private static bool TryReadSuperblock(byte[] Data, out uint TotalBlocks,
            out uint InodeBitmapBlocks, out uint InodeAreaBlocks, out uint DataBitmapBlocks,
            out uint DataAreaBlocks)
        {
            TotalBlocks = 0;
            InodeBitmapBlocks = 0;
            InodeAreaBlocks = 0;
            DataBitmapBlocks = 0;
            DataAreaBlocks = 0;

            if (Data == null)
                return false;
            if ((Data.Length < 2 * BlockSize) || ((Data.Length % BlockSize) != 0))
                return false;
            if (ReadU32(Data, 0) != Magic)
                return false;

            uint Total = ReadU32(Data, 4);
            uint InodeMap = ReadU32(Data, 8);
            uint InodeArea = ReadU32(Data, 12);
            uint DataMap = ReadU32(Data, 16);
            uint DataArea = ReadU32(Data, 20);

            if ((Total < 2) || ((long)Total * BlockSize != Data.Length))
                return false;
            if ((InodeMap < 1) || (InodeArea < 1) || (DataMap < 1))
                return false;
            if (1 + InodeMap + InodeArea + DataMap + DataArea != Total)
                return false;
            if (InodeArea != InodeMap * (uint)(BlockSize * 8) * InodeSize / BlockSize)
                return false;

            TotalBlocks = Total;
            InodeBitmapBlocks = InodeMap;
            InodeAreaBlocks = InodeArea;
            DataBitmapBlocks = DataMap;
            DataAreaBlocks = DataArea;
            return true;
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.File))
                return null;

            return ReadFile(Node.Inode);
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.Directory))
                return Array.Empty<FilesystemEntry>();

            var Parent = Normalize(Path);
            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                Result.Add(new FilesystemEntry(
                    Child.Type,
                    Combine(Parent, Child.Name),
                    0,
                    0,
                    (uint)((Child.Type == FilesystemItemType.Directory) ? 0x1ED : 0x1A4),
                    (Child.Type == FilesystemItemType.Directory) ? 0u : Child.Inode.Size));
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = 0x1ED;
            return Root != null;
        }

        private void Build(Node Parent, HashSet<uint> Visiting)
        {
            var Raw = ReadFile(Parent.Inode);
            for (int Offset = 0; Offset + DirEntrySize <= Raw.Length; Offset += DirEntrySize)
            {
                uint Number = ReadU32(Raw, Offset + NameLength);
                string Name = DecodeName(Raw, Offset, NameLength);
                if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                    continue;

                var Inode = ReadInode(Number);
                if (Inode == null)
                    continue;

                var Type = (Inode.Type == TypeDir)
                    ? FilesystemItemType.Directory
                    : FilesystemItemType.File;
                var Child = new Node
                {
                    Name = Name,
                    Path = Combine(Parent.Path, Name),
                    Type = Type,
                    Inode = Inode
                };
                Parent.Children.Add(Child);
                Nodes[Child.Path] = Child;

                if ((Type == FilesystemItemType.Directory) && Visiting.Add(Number))
                    Build(Child, Visiting);
            }
        }

        private Inode ReadInode(uint Number)
        {
            if (Number >= InodeCount)
                return null;

            long Block = InodeAreaStart + Number / InodesPerBlock;
            long Offset = Block * BlockSize + (Number % InodesPerBlock) * InodeSize;
            if ((Offset < 0) || (Offset + InodeSize > Data.Length))
                return null;

            var Type = Data[Offset + 124];
            if ((Type != TypeFile) && (Type != TypeDir))
                return null;

            var Result = new Inode
            {
                Number = Number,
                Size = ReadU32(Data, Offset),
                Type = Type,
                Addresses = new uint[DirectCount + 2]
            };
            for (int I = 0; I < DirectCount; I++)
                Result.Addresses[I] = ReadU32(Data, Offset + 4 + I * 4);
            Result.Addresses[DirectCount] = ReadU32(Data, Offset + 116);
            Result.Addresses[DirectCount + 1] = ReadU32(Data, Offset + 120);

            return Result;
        }

        private byte[] ReadFile(Inode Inode)
        {
            var Result = new byte[Inode.Size];
            int Blocks = (int)((Inode.Size + BlockSize - 1) / BlockSize);
            for (int I = 0; I < Blocks; I++)
            {
                uint Id = MapBlock(Inode, I);
                long Source = ((long)DataAreaStart + Id) * BlockSize;
                if ((Source < 0) || (Source >= Data.Length))
                    continue;

                int Offset = I * BlockSize;
                int Count = Math.Min(BlockSize, Result.Length - Offset);
                Count = (int)Math.Min(Count, Data.Length - Source);
                if (Count > 0)
                    Array.Copy(Data, Source, Result, Offset, Count);
            }
            return Result;
        }

        private uint MapBlock(Inode Inode, int Block)
        {
            if (Block < DirectCount)
                return Inode.Addresses[Block];

            int Index = Block - DirectCount;
            if (Index < IndirectCount)
                return ReadPointer(Inode.Addresses[DirectCount], Index);

            Index -= IndirectCount;
            if (Index >= IndirectCount * IndirectCount)
                return 0;

            uint Inner = ReadPointer(Inode.Addresses[DirectCount + 1],
                Index / IndirectCount);
            return ReadPointer(Inner, Index % IndirectCount);
        }

        private uint ReadPointer(uint BlockId, int Index)
        {
            long Offset = ((long)DataAreaStart + BlockId) * BlockSize + Index * 4;
            if ((Offset < 0) || (Offset + 4 > Data.Length))
                return 0;
            return ReadU32(Data, Offset);
        }

        private Node Find(string Path)
        {
            var Key = Normalize(Path);
            return Nodes.TryGetValue(Key, out var Node) ? Node : null;
        }

        private static string DecodeName(byte[] Data, int Offset, int Length)
        {
            int End = Offset;
            while ((End < Offset + Length) && (Data[End] != 0))
                End++;

            var Chars = new char[End - Offset];
            for (int I = 0; I < Chars.Length; I++)
                Chars[I] = (char)Data[Offset + I];
            return new string(Chars);
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        private static string Combine(string Parent, string Name) =>
            String.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;

        private static uint ReadU32(byte[] Data, long Offset)
        {
            int O = (int)Offset;
            return (uint)(Data[O] | (Data[O + 1] << 8) | (Data[O + 2] << 16) |
                (Data[O + 3] << 24));
        }
    }
}
