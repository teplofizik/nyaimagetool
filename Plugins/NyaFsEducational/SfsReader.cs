using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsEducational
{
    /// <summary>
    /// Read-only ucore SFS reader. Blocks are 4096 bytes; block 0 is the
    /// superblock, block 1 the root inode and block 2 the start of the block
    /// free map. Inode numbers are block numbers (root = 1), inodes are 64-byte
    /// structures at the start of their block, directories are one block per
    /// entry (u32 inode + 256-byte name), and the free map has 0 = used,
    /// 1 = free, LSB-first.
    /// </summary>
    public sealed class SfsReader : IFilesystemReader
    {
        public const uint Magic = 0x2F8DBE2A;

        private const int BlockSize = 4096;
        private const int InodeSize = 64;
        private const int DirEntrySize = 260;
        private const int NameLength = 255;
        private const int DirectCount = 12;
        private const int IndirectCount = BlockSize / 4;

        private const ushort TypeFile = 1;
        private const ushort TypeDir = 2;
        private const ushort TypeLink = 3;

        private sealed class Inode
        {
            public uint Number;
            public uint Size;
            public ushort Type;
            public ushort Nlinks;
            public uint Blocks;
            public uint[] Direct;
            public uint Indirect;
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
        private readonly uint FreeMapBlocks;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly Node Root;

        public long VolumeBytes => Data.Length;
        public int BlockBytes => BlockSize;

        public SfsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryReadSuperblock(this.Data, out TotalBlocks, out FreeMapBlocks))
                throw new InvalidOperationException("Not a ucore SFS filesystem");

            var RootInode = ReadInode(1);
            if ((RootInode == null) || (RootInode.Type != TypeDir) || (RootInode.Nlinks == 0))
                throw new InvalidOperationException("ucore SFS: cannot read the root inode");

            Root = new Node
            {
                Name = "",
                Path = "",
                Type = FilesystemItemType.Directory,
                Inode = RootInode
            };
            Nodes[""] = Root;
            Build(Root, new HashSet<uint> { 1 });
        }

        public static bool IsSfs(byte[] Data) =>
            TryReadSuperblock(Data, out _, out _);

        private static bool TryReadSuperblock(byte[] Data, out uint TotalBlocks,
            out uint FreeMapBlocks)
        {
            TotalBlocks = 0;
            FreeMapBlocks = 0;

            if (Data == null)
                return false;
            if ((Data.Length < 2 * BlockSize) || ((Data.Length % BlockSize) != 0))
                return false;
            if (ReadU32(Data, 0) != Magic)
                return false;

            uint Blocks = ReadU32(Data, 4);
            uint Unused = ReadU32(Data, 8);
            if ((Blocks < 3) || ((long)Blocks * BlockSize != Data.Length))
                return false;
            if (Unused > Blocks)
                return false;

            uint MapBlocks = (Blocks + (uint)(BlockSize * 8) - 1) / (uint)(BlockSize * 8);
            if (MapBlocks < 1)
                return false;
            if (2 + (long)MapBlocks >= Blocks)
                return false;

            TotalBlocks = Blocks;
            FreeMapBlocks = MapBlocks;
            return true;
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.File))
                return null;

            return ReadFile(Node.Inode);
        }

        public string ReadLink(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.SymLink))
                return null;

            return Encoding.UTF8.GetString(ReadFile(Node.Inode));
        }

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
                    (uint)((Child.Type == FilesystemItemType.Directory) ? 0x1ED :
                        ((Child.Type == FilesystemItemType.SymLink) ? 0x1FF : 0x1A4)),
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
            var Inode = Parent.Inode;
            for (uint Slot = 0; Slot < Inode.Blocks; Slot++)
            {
                uint Block = MapBlock(Inode, (int)Slot);
                long Offset = (long)Block * BlockSize;
                if ((Block == 0) || (Offset < 0) || (Offset + DirEntrySize > Data.Length))
                    continue;

                uint Number = ReadU32(Data, Offset);
                if (Number == 0)
                    continue;

                string Name = DecodeName(Data, (int)(Offset + 4), NameLength);
                if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                    continue;

                var ChildInode = ReadInode(Number);
                if (ChildInode == null)
                    continue;

                var Type = TypeOf(ChildInode.Type);
                var Child = new Node
                {
                    Name = Name,
                    Path = Combine(Parent.Path, Name),
                    Type = Type,
                    Inode = ChildInode
                };
                Parent.Children.Add(Child);
                Nodes[Child.Path] = Child;

                if ((Type == FilesystemItemType.Directory) && Visiting.Add(Number))
                    Build(Child, Visiting);
            }
        }

        private Inode ReadInode(uint Number)
        {
            if ((Number == 0) || (Number >= TotalBlocks))
                return null;

            long Offset = (long)Number * BlockSize;
            if ((Offset < 0) || (Offset + InodeSize > Data.Length))
                return null;

            var Result = new Inode
            {
                Number = Number,
                Size = ReadU32(Data, Offset),
                Type = (ushort)(Data[Offset + 4] | (Data[Offset + 5] << 8)),
                Nlinks = (ushort)(Data[Offset + 6] | (Data[Offset + 7] << 8)),
                Blocks = ReadU32(Data, Offset + 8),
                Direct = new uint[DirectCount]
            };
            for (int I = 0; I < DirectCount; I++)
                Result.Direct[I] = ReadU32(Data, Offset + 12 + I * 4);
            Result.Indirect = ReadU32(Data, Offset + 60);

            if (Result.Nlinks == 0)
                return null;
            if ((Result.Type != TypeFile) && (Result.Type != TypeDir) && (Result.Type != TypeLink))
                return null;

            return Result;
        }

        private byte[] ReadFile(Inode Inode)
        {
            var Result = new byte[(int)Inode.Size];
            int Blocks = (int)((Inode.Size + BlockSize - 1) / BlockSize);
            for (int I = 0; I < Blocks; I++)
            {
                uint Block = MapBlock(Inode, I);
                if (Block == 0)
                    continue;

                long Source = (long)Block * BlockSize;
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
                return Inode.Direct[Block];

            int Index = Block - DirectCount;
            if ((Index < 0) || (Index >= IndirectCount) || (Inode.Indirect == 0))
                return 0;

            long Offset = (long)Inode.Indirect * BlockSize + Index * 4;
            if ((Offset < 0) || (Offset + 4 > Data.Length))
                return 0;
            return ReadU32(Data, Offset);
        }

        private static FilesystemItemType TypeOf(ushort Type)
        {
            switch (Type)
            {
                case TypeDir: return FilesystemItemType.Directory;
                case TypeLink: return FilesystemItemType.SymLink;
                default: return FilesystemItemType.File;
            }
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
