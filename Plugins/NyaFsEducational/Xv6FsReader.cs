using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsEducational
{
    /// <summary>
    /// Read-only xv6 (MIT) filesystem reader. Both the 1024-byte block layout of
    /// xv6-riscv and the 512-byte block layout of xv6-public are accepted; the
    /// block size is selected by validating the superblock at block 1.
    /// </summary>
    public sealed class Xv6FsReader : IFilesystemReader
    {
        public const uint Magic = 0x10203040;

        private const int InodeSize = 64;
        private const int DirEntrySize = 16;
        private const int NameLength = 14;
        private const int DirectCount = 12;

        private const short TypeDir = 1;
        private const short TypeFile = 2;
        private const short TypeDevice = 3;

        private sealed class Inode
        {
            public uint Number;
            public short Type;
            public short Major;
            public short Minor;
            public short Nlink;
            public uint Size;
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
        private readonly int BlockSize;
        private readonly int InodesPerBlock;
        private readonly int IndirectCount;
        private readonly uint InodeStart;
        private readonly uint BmapStart;
        private readonly uint NInodes;
        private readonly Dictionary<uint, Inode> Inodes = new Dictionary<uint, Inode>();
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly Node Root;

        public long VolumeBytes => Data.Length;
        public int BlockBytes => BlockSize;

        public Xv6FsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryReadSuperblock(this.Data, out BlockSize, out uint Size, out uint NBlocks,
                out NInodes, out uint NLog, out uint LogStart, out InodeStart, out BmapStart))
                throw new InvalidOperationException("Not an xv6 filesystem");

            InodesPerBlock = BlockSize / InodeSize;
            IndirectCount = BlockSize / 4;

            var RootInode = ReadInode(1);
            if (RootInode == null)
                throw new InvalidOperationException("xv6: cannot read the root inode");

            Root = new Node
            {
                Name = "",
                Path = "",
                Type = FilesystemItemType.Directory,
                Inode = RootInode
            };
            Nodes[""] = Root;
            Inodes[1] = RootInode;
            Build(Root, new HashSet<uint> { 1 });
        }

        public static bool IsXv6(byte[] Data) =>
            TryReadSuperblock(Data, out _, out _, out _, out _, out _, out _, out _, out _);

        private static bool TryReadSuperblock(byte[] Data, out int BlockSize,
            out uint Size, out uint NBlocks, out uint NInodes, out uint NLog,
            out uint LogStart, out uint InodeStart, out uint BmapStart)
        {
            BlockSize = 0;
            Size = 0;
            NBlocks = 0;
            NInodes = 0;
            NLog = 0;
            LogStart = 0;
            InodeStart = 0;
            BmapStart = 0;

            if (Data == null)
                return false;

            foreach (int Candidate in new[] { 1024, 512 })
            {
                if ((Data.Length < Candidate * 4) || ((Data.Length % Candidate) != 0))
                    continue;

                long Offset = Candidate;
                if (ReadU32(Data, Offset) != Magic)
                    continue;

                uint S = ReadU32(Data, Offset + 4);
                uint NB = ReadU32(Data, Offset + 8);
                uint NI = ReadU32(Data, Offset + 12);
                uint NL = ReadU32(Data, Offset + 16);
                uint LS = ReadU32(Data, Offset + 20);
                uint IS = ReadU32(Data, Offset + 24);
                uint BS = ReadU32(Data, Offset + 28);

                if ((S < 4) || ((long)S * Candidate != Data.Length))
                    continue;
                if ((NI < 2) || (NI > 65536) || (NL < 1) || (LS != 2))
                    continue;
                if ((IS != 2 + NL) || (BS <= IS) || (BS >= S))
                    continue;

                int IPB = Candidate / InodeSize;
                if (BS != IS + NI / (uint)IPB + 1)
                    continue;
                if ((NB == 0) || (NB >= S))
                    continue;

                BlockSize = Candidate;
                Size = S;
                NBlocks = NB;
                NInodes = NI;
                NLog = NL;
                LogStart = LS;
                InodeStart = IS;
                BmapStart = BS;
                return true;
            }

            return false;
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.File))
                return null;

            return ReadFile(Node.Inode);
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.Character))
                return null;

            return new DeviceInfo((uint)Node.Inode.Major, (uint)Node.Inode.Minor);
        }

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
                uint Number = (uint)(Raw[Offset] | (Raw[Offset + 1] << 8));
                if (Number == 0)
                    continue;

                string Name = DecodeName(Raw, Offset + 2, NameLength);
                if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                    continue;

                var Inode = ReadInode(Number);
                if (Inode == null)
                    continue;

                var Type = TypeOf(Inode.Type);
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
            if ((Number == 0) || (Number >= NInodes))
                return null;

            long Block = Number / (uint)InodesPerBlock + InodeStart;
            long Offset = Block * BlockSize + (Number % (uint)InodesPerBlock) * InodeSize;
            if ((Offset < 0) || (Offset + InodeSize > Data.Length))
                return null;

            var Result = new Inode
            {
                Number = Number,
                Type = (short)(Data[Offset] | (Data[Offset + 1] << 8)),
                Major = (short)(Data[Offset + 2] | (Data[Offset + 3] << 8)),
                Minor = (short)(Data[Offset + 4] | (Data[Offset + 5] << 8)),
                Nlink = (short)(Data[Offset + 6] | (Data[Offset + 7] << 8)),
                Size = ReadU32(Data, Offset + 8),
                Addresses = new uint[DirectCount + 1]
            };
            for (int I = 0; I <= DirectCount; I++)
                Result.Addresses[I] = ReadU32(Data, Offset + 12 + I * 4);

            if (Result.Type == 0)
                return null;
            return Result;
        }

        private byte[] ReadFile(Inode Inode)
        {
            var Result = new byte[Inode.Size];
            int Blocks = (int)((Inode.Size + BlockSize - 1) / BlockSize);
            for (int I = 0; I < Blocks; I++)
            {
                uint Zone = MapBlock(Inode, I);
                if (Zone == 0)
                    continue;

                long Source = (long)Zone * BlockSize;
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
            if (Index >= IndirectCount)
                return 0;

            uint Indirect = Inode.Addresses[DirectCount];
            if (Indirect == 0)
                return 0;

            long Offset = (long)Indirect * BlockSize + Index * 4;
            if ((Offset < 0) || (Offset + 4 > Data.Length))
                return 0;
            return ReadU32(Data, Offset);
        }

        private static FilesystemItemType TypeOf(short Type)
        {
            switch (Type)
            {
                case TypeDir: return FilesystemItemType.Directory;
                case TypeDevice: return FilesystemItemType.Character;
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
