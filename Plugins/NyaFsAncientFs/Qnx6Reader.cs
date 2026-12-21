using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only QNX6 (Power-Safe / qnx6fs) filesystem reader.
    /// Supports standard and Audi MMI 3G superblocks, little- and big-endian
    /// images, 512..4096-byte blocks, indirect block trees up to 5 levels,
    /// 128-byte inodes, short and long filenames and symlinks.
    /// </summary>
    public sealed class Qnx6Reader : IFilesystemReader, IRootFsInfo,
        IDirectoryIdentity, IReadCompleteness
    {
        public const int SuperblockSize = 512;
        public const int SuperblockArea = 0x1000;
        public const int BootblockSize = 0x2000;
        public const int InodeSize = 128;
        public const int DirEntrySize = 32;
        public const int ShortNameMax = 27;
        public const int LongNameMax = 510;
        public const int MaxLevels = 5;
        public const int DirectPointers = 16;
        public const uint NoBlock = 0xFFFFFFFF;
        public const uint SuperMagic = 0x68191122;

        private const ushort TypeMask = 0xF000;
        private const ushort TypeDir = 0x4000;
        private const ushort TypeReg = 0x8000;
        private const ushort TypeLink = 0xA000;

        private enum NodeKind
        {
            File,
            Directory,
            SymLink
        }

        private struct TreeRoot
        {
            public ulong Size;
            public uint[] Ptrs;
            public byte Levels;
            public byte Mode;
        }

        private struct InodeEntry
        {
            public ulong Size;
            public uint Uid;
            public uint Gid;
            public uint FTime;
            public uint MTime;
            public uint ATime;
            public uint CTime;
            public ushort Mode;
            public ushort ExtMode;
            public uint[] Ptrs;
            public byte Levels;
            public byte Status;
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public NodeKind Kind;
            public uint User;
            public uint Group;
            public uint Perm;
            public ulong Size;
            public uint InodeNo;
            public int LinkCount;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public TreeRoot Tree;
            public byte[] SymlinkBytes;
            public string SymlinkTarget;
            public readonly List<Node> Children = new List<Node>();
        }

        private sealed class SuperInfo
        {
            public bool BigEndian;
            public bool Mmi;
            public uint BlockSize;
            public uint NumInodes;
            public uint FreeInodes;
            public uint NumBlocks;
            public uint FreeBlocks;
            public uint AllocGroup;
            public uint Flags;
            public ushort Version1;
            public ushort Version2;
            public uint CTime;
            public uint ATime;
            public ulong Serial;
            public byte[] VolumeId;
            public long SuperOffset;
            public long DataStart;
            public TreeRoot InodeTree;
            public TreeRoot BitmapTree;
            public TreeRoot LongTree;
            public TreeRoot UnknownTree;
        }

        private readonly byte[] Data;
        private readonly SuperInfo Super;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly HashSet<uint> VisitedDirectories = new HashSet<uint>();
        private readonly Dictionary<uint, InodeEntry> InodeCache = new Dictionary<uint, InodeEntry>();

        public long VolumeBytes => Data.Length;
        public int BlockSize => (int)Super.BlockSize;
        public int TotalBlocksCount => (int)Super.NumBlocks;
        public int FreeBlocks => (int)Super.FreeBlocks;
        public int TotalInodesCount => (int)Super.NumInodes;
        public int FreeInodes => (int)Super.FreeInodes;
        public bool BigEndian => Super.BigEndian;
        public bool IsMmi => Super.Mmi;
        public bool IsComplete { get; private set; } = true;

        private uint RootUser;
        private uint RootGroup;
        private uint RootPerm;

        public Qnx6Reader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryFindSuperblock(this.Data, out Super))
                throw new InvalidOperationException("Not a QNX6 filesystem image");

            if (Super.InodeTree.Size < (ulong)Super.NumInodes * InodeSize)
                throw new InvalidOperationException("QNX6 inode table is too small");
            if (Super.BitmapTree.Size < ((ulong)Super.NumBlocks + 7) / 8)
                throw new InvalidOperationException("QNX6 bitmap is too small");
            if (!TreeValid(Super.InodeTree) || !TreeValid(Super.BitmapTree) || !TreeValid(Super.LongTree))
                throw new InvalidOperationException("QNX6 metadata tree is invalid");

            InodeEntry RootInode;
            if (!TryReadInode(1, out RootInode) || ((RootInode.Mode & TypeMask) != TypeDir))
                throw new InvalidOperationException("QNX6 root inode is invalid");
            if ((RootInode.Status == 2) || (RootInode.Size < 2 * DirEntrySize) || ((RootInode.Size % DirEntrySize) != 0))
                throw new InvalidOperationException("QNX6 root directory is invalid");

            RootUser = RootInode.Uid;
            RootGroup = RootInode.Gid;
            RootPerm = (uint)(RootInode.Mode & 0xFFF);

            Root = new Node
            {
                Name = "/",
                Path = "",
                Kind = NodeKind.Directory,
                User = RootUser,
                Group = RootGroup,
                Perm = RootPerm,
                Size = RootInode.Size,
                InodeNo = 1,
                LinkCount = RootInode.ExtMode == 0 ? 1 : RootInode.ExtMode,
                Created = ToDateTime(RootInode.FTime),
                Modified = ToDateTime(RootInode.MTime),
                Tree = MakeTree(RootInode)
            };
            if (!TreeValid(Root.Tree))
                throw new InvalidOperationException("QNX6 root directory tree is invalid");
            Nodes[""] = Root;
            VisitedDirectories.Add(1);

            ValidateRootDots();
            ReadDirectoryTree(Root, 0);
        }

        public static bool IsQnx6(byte[] Data, string SourceName = null)
        {
            if ((Data == null) || (Data.Length < SuperblockSize))
                return false;
            bool Possible = HasMagic(Data, 0) || ((Data.Length >= BootblockSize + SuperblockSize) && HasMagic(Data, BootblockSize));
            if (!Possible)
                return false;
            try
            {
                new Qnx6Reader(Data, SourceName);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool HasMagic(byte[] Data, long Offset)
        {
            if ((Offset < 0) || (Offset + 4 > Data.Length))
                return false;
            uint Le = (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
            uint Be = (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
            return (Le == SuperMagic) || (Be == SuperMagic);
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

        private static uint ReadU16(byte[] B, int O, bool Be) =>
            Be ? (uint)((B[O] << 8) | B[O + 1]) : (uint)(B[O] | (B[O + 1] << 8));

        private static uint ReadU32(byte[] B, int O, bool Be) =>
            Be ? (uint)((B[O] << 24) | (B[O + 1] << 16) | (B[O + 2] << 8) | B[O + 3])
               : (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        private static ulong ReadU64(byte[] B, int O, bool Be)
        {
            if (Be)
                return ((ulong)ReadU32(B, O, true) << 32) | ReadU32(B, O + 4, true);
            return ((ulong)ReadU32(B, O + 4, false) << 32) | ReadU32(B, O, false);
        }

        private static void WriteU16(byte[] B, int O, uint V, bool Be)
        {
            if (Be) { B[O] = (byte)(V >> 8); B[O + 1] = (byte)V; }
            else { B[O] = (byte)V; B[O + 1] = (byte)(V >> 8); }
        }

        private static void WriteU32(byte[] B, int O, uint V, bool Be)
        {
            if (Be)
            {
                B[O] = (byte)(V >> 24); B[O + 1] = (byte)(V >> 16);
                B[O + 2] = (byte)(V >> 8); B[O + 3] = (byte)V;
            }
            else
            {
                B[O] = (byte)V; B[O + 1] = (byte)(V >> 8);
                B[O + 2] = (byte)(V >> 16); B[O + 3] = (byte)(V >> 24);
            }
        }

        private static TreeRoot ReadRootNode(byte[] Sb, int Offset, bool Be)
        {
            var T = new TreeRoot
            {
                Size = ReadU64(Sb, Offset, Be),
                Ptrs = new uint[DirectPointers],
                Levels = Sb[Offset + 72],
                Mode = Sb[Offset + 73]
            };
            for (int I = 0; I < DirectPointers; I++)
                T.Ptrs[I] = ReadU32(Sb, Offset + 8 + I * 4, Be);
            return T;
        }

        private static bool TryParseSuper(byte[] Data, long Offset, bool Mmi, long KnownDataStart, out SuperInfo Info)
        {
            Info = null;
            if ((Offset < 0) || (Offset + SuperblockSize > Data.Length))
                return false;
            bool Be;
            uint MagicLe = (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
            uint MagicBe = (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
            if (MagicLe == SuperMagic) Be = false;
            else if (MagicBe == SuperMagic) Be = true;
            else return false;

            var Sb = new byte[SuperblockSize];
            Buffer.BlockCopy(Data, (int)Offset, Sb, 0, SuperblockSize);
            uint StoredCrc = ReadU32(Sb, 4, Be);
            if (StoredCrc != Crc32Be(Sb, 8, SuperblockSize - 8))
                return false;

            int BlockOff = Mmi ? 40 : 48;
            int RootBase = Mmi ? 64 : 72;
            uint BlockSize = ReadU32(Sb, BlockOff, Be);
            if ((BlockSize != 512) && (BlockSize != 1024) && (BlockSize != 2048) && (BlockSize != 4096))
                return false;
            uint NumInodes = ReadU32(Sb, BlockOff + 4, Be);
            uint FreeInodes = ReadU32(Sb, BlockOff + 8, Be);
            uint NumBlocks = ReadU32(Sb, BlockOff + 12, Be);
            uint FreeBlocks = ReadU32(Sb, BlockOff + 16, Be);
            if ((NumInodes == 0) || (NumBlocks == 0) || (FreeInodes > NumInodes) || (FreeBlocks > NumBlocks))
                return false;

            long DataStart = (KnownDataStart >= 0) ? KnownDataStart : (Offset + SuperblockArea);
            if ((DataStart % BlockSize) != 0)
                return false;
            long DataBytes = (long)NumBlocks * BlockSize;
            if ((DataBytes <= 0) || (DataStart + DataBytes + SuperblockSize > Data.Length))
                return false;

            Info = new SuperInfo
            {
                BigEndian = Be,
                Mmi = Mmi,
                BlockSize = BlockSize,
                NumInodes = NumInodes,
                FreeInodes = FreeInodes,
                NumBlocks = NumBlocks,
                FreeBlocks = FreeBlocks,
                AllocGroup = Mmi ? 0u : ReadU32(Sb, 68, Be),
                Flags = Mmi ? 0u : ReadU32(Sb, 24, Be),
                Version1 = Mmi ? (ushort)0 : (ushort)ReadU16(Sb, 28, Be),
                Version2 = Mmi ? (ushort)0 : (ushort)ReadU16(Sb, 30, Be),
                CTime = Mmi ? 0u : ReadU32(Sb, 16, Be),
                ATime = Mmi ? 0u : ReadU32(Sb, 20, Be),
                Serial = ReadU64(Sb, 8, Be),
                SuperOffset = Offset,
                DataStart = DataStart,
                InodeTree = ReadRootNode(Sb, RootBase, Be),
                BitmapTree = ReadRootNode(Sb, RootBase + 80, Be),
                LongTree = ReadRootNode(Sb, RootBase + 160, Be),
                UnknownTree = ReadRootNode(Sb, RootBase + 240, Be)
            };
            if (Mmi)
            {
                Info.VolumeId = new byte[12];
                Buffer.BlockCopy(Sb, 28, Info.VolumeId, 0, 12);
                Info.Flags = 0x100;
            }
            else
            {
                Info.VolumeId = new byte[16];
                Buffer.BlockCopy(Sb, 32, Info.VolumeId, 0, 16);
            }
            return true;
        }

        private static bool TryFindSuperblock(byte[] Data, out SuperInfo Best)
        {
            Best = null;
            // Profile order: standard with 8 KiB bootblock, standard without bootblock, Audi MMI 3G.
            var CandidateOffsets = new List<KeyValuePair<long, bool>>
            {
                new KeyValuePair<long, bool>(BootblockSize, false),
                new KeyValuePair<long, bool>(0, false),
                new KeyValuePair<long, bool>(0, true)
            };
            foreach (var C in CandidateOffsets)
            {
                SuperInfo First;
                if (!TryParseSuper(Data, C.Key, C.Value, -1, out First))
                    continue;
                long SecondOffset = First.DataStart + (long)First.NumBlocks * First.BlockSize;
                SuperInfo Second;
                if (!TryParseSuper(Data, SecondOffset, First.Mmi, First.DataStart, out Second))
                    continue;
                if ((Second.BigEndian != First.BigEndian) ||
                    (Second.BlockSize != First.BlockSize) ||
                    (Second.NumInodes != First.NumInodes) ||
                    (Second.NumBlocks != First.NumBlocks))
                    continue;
                bool SameVol = First.VolumeId.Length == Second.VolumeId.Length;
                if (SameVol)
                    for (int I = 0; I < First.VolumeId.Length; I++)
                        if (First.VolumeId[I] != Second.VolumeId[I]) { SameVol = false; break; }
                if (!SameVol)
                    continue;
                if (First.Serial == Second.Serial)
                {
                    bool SameTree = (First.FreeBlocks == Second.FreeBlocks) && (First.FreeInodes == Second.FreeInodes) &&
                        TreesEqual(First.InodeTree, Second.InodeTree) &&
                        TreesEqual(First.BitmapTree, Second.BitmapTree) &&
                        TreesEqual(First.LongTree, Second.LongTree);
                    if (!SameTree)
                        continue;
                }
                Best = (Second.Serial > First.Serial) ? Second : First;
                return true;
            }
            return false;
        }

        private static bool TreesEqual(TreeRoot A, TreeRoot B)
        {
            if ((A.Size != B.Size) || (A.Levels != B.Levels) || (A.Mode != B.Mode))
                return false;
            for (int I = 0; I < DirectPointers; I++)
                if (A.Ptrs[I] != B.Ptrs[I])
                    return false;
            return true;
        }

        private static TreeRoot MakeTree(InodeEntry Inode)
        {
            return new TreeRoot
            {
                Size = Inode.Size,
                Ptrs = Inode.Ptrs,
                Levels = Inode.Levels,
                Mode = 0
            };
        }

        private long BlockOffset(uint DataBlock) => Super.DataStart + (long)DataBlock * Super.BlockSize;

        private bool TreeValid(TreeRoot Tree)
        {
            if (Tree.Levels > MaxLevels)
                return false;
            if (Tree.Size > (ulong)Super.NumBlocks * Super.BlockSize)
                return false;
            int Fan = (int)(Super.BlockSize / 4);
            ulong Capacity = DirectPointers;
            for (int I = 0; I < Tree.Levels; I++)
            {
                Capacity *= (ulong)Fan;
                if (Capacity > (1UL << 60))
                    break;
            }
            ulong Needed = (Tree.Size + Super.BlockSize - 1) / Super.BlockSize;
            return Needed <= Capacity;
        }

        private bool MapLogicalBlock(TreeRoot Tree, ulong LogicalBlock, out uint PhysicalBlock, out bool Hole)
        {
            PhysicalBlock = 0;
            Hole = false;
            if (Tree.Levels > MaxLevels)
                return false;
            int Fan = (int)(Super.BlockSize / 4);
            int PtrBits = 0;
            while ((1 << PtrBits) < Fan)
                PtrBits++;
            ulong TopIndex = LogicalBlock >> (PtrBits * Tree.Levels);
            if (TopIndex >= DirectPointers)
                return false;
            uint Current = Tree.Ptrs[TopIndex];
            if (Current == NoBlock)
            {
                Hole = true;
                return false;
            }
            var Seen = new HashSet<uint>();
            for (int Depth = Tree.Levels - 1; Depth >= 0; Depth--)
            {
                if (Current == NoBlock)
                {
                    Hole = true;
                    return false;
                }
                if ((Current >= Super.NumBlocks) || !Seen.Add(Current))
                    return false;
                long Off = BlockOffset(Current);
                if ((Off < 0) || (Off + Super.BlockSize > Data.Length))
                    return false;
                int BitShift = PtrBits * Depth;
                uint Index = (uint)((LogicalBlock >> BitShift) & (ulong)(Fan - 1));
                Current = ReadU32(Data, (int)Off + (int)Index * 4, Super.BigEndian);
            }
            if (Current == NoBlock)
            {
                Hole = true;
                return false;
            }
            if ((Current >= Super.NumBlocks) || !Seen.Add(Current))
                return false;
            PhysicalBlock = Current;
            return true;
        }

        private byte[] ReadTreeBlock(TreeRoot Tree, ulong LogicalBlock)
        {
            uint Phys;
            bool Hole;
            if (!MapLogicalBlock(Tree, LogicalBlock, out Phys, out Hole))
                return Hole ? new byte[Super.BlockSize] : null;
            long Off = BlockOffset(Phys);
            if ((Off < 0) || (Off + Super.BlockSize > Data.Length))
                return null;
            var Result = new byte[Super.BlockSize];
            Buffer.BlockCopy(Data, (int)Off, Result, 0, (int)Super.BlockSize);
            return Result;
        }

        private byte[] ReadTreeBytes(TreeRoot Tree, ulong Offset, int Length)
        {
            if ((Offset > Tree.Size) || ((ulong)Length > Tree.Size - Offset))
                return null;
            var Result = new byte[Length];
            int Done = 0;
            while (Done < Length)
            {
                ulong Pos = Offset + (ulong)Done;
                ulong Logical = Pos / Super.BlockSize;
                int InBlock = (int)(Pos % Super.BlockSize);
                int Take = Math.Min(Length - Done, (int)Super.BlockSize - InBlock);
                byte[] Block = ReadTreeBlock(Tree, Logical);
                if (Block == null)
                    return null;
                Buffer.BlockCopy(Block, InBlock, Result, Done, Take);
                Done += Take;
            }
            return Result;
        }

        private byte[] ReadTreeAll(TreeRoot Tree)
        {
            if (Tree.Size > Int32.MaxValue)
                return null;
            return ReadTreeBytes(Tree, 0, (int)Tree.Size);
        }

        private bool TryReadInode(uint Ino, out InodeEntry Inode)
        {
            if (InodeCache.TryGetValue(Ino, out Inode))
                return true;
            Inode = new InodeEntry();
            if ((Ino < 1) || (Ino > Super.NumInodes))
                return false;
            ulong Offset = (ulong)(Ino - 1) * InodeSize;
            if (Offset + InodeSize > Super.InodeTree.Size)
                return false;
            byte[] Raw = ReadTreeBytes(Super.InodeTree, Offset, InodeSize);
            if (Raw == null)
                return false;
            bool Be = Super.BigEndian;
            Inode.Size = ReadU64(Raw, 0, Be);
            Inode.Uid = ReadU32(Raw, 8, Be);
            Inode.Gid = ReadU32(Raw, 12, Be);
            Inode.FTime = ReadU32(Raw, 16, Be);
            Inode.MTime = ReadU32(Raw, 20, Be);
            Inode.ATime = ReadU32(Raw, 24, Be);
            Inode.CTime = ReadU32(Raw, 28, Be);
            Inode.Mode = (ushort)ReadU16(Raw, 32, Be);
            Inode.ExtMode = (ushort)ReadU16(Raw, 34, Be);
            Inode.Ptrs = new uint[DirectPointers];
            for (int I = 0; I < DirectPointers; I++)
                Inode.Ptrs[I] = ReadU32(Raw, 36 + I * 4, Be);
            Inode.Levels = Raw[100];
            Inode.Status = Raw[101];
            InodeCache[Ino] = Inode;
            return true;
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

        private void ValidateRootDots()
        {
            byte[] Head = ReadTreeBytes(Root.Tree, 0, 2 * DirEntrySize);
            if (Head == null)
                throw new InvalidOperationException("QNX6 root directory cannot be read");
            bool Be = Super.BigEndian;
            if ((ReadU32(Head, 0, Be) != 1) || (Head[4] != 1) || (Head[5] != (byte)'.') ||
                (ReadU32(Head, DirEntrySize, Be) != 1) || (Head[DirEntrySize + 4] != 2) ||
                (Head[DirEntrySize + 5] != (byte)'.') || (Head[DirEntrySize + 6] != (byte)'.'))
                throw new InvalidOperationException("QNX6 root directory does not start with . and ..");
        }

        private void ReadDirectoryTree(Node Dir, int Depth)
        {
            if (Depth > 64)
            {
                IsComplete = false;
                return;
            }
            byte[] Content = ReadTreeAll(Dir.Tree);
            if (Content == null)
            {
                IsComplete = false;
                return;
            }
            bool Be = Super.BigEndian;
            var SeenNames = new HashSet<string>(StringComparer.Ordinal);
            for (int Off = 0; Off + DirEntrySize <= Content.Length; Off += DirEntrySize)
            {
                uint Ino = ReadU32(Content, Off, Be);
                byte DeSize = Content[Off + 4];
                if ((Ino == 0) || (DeSize == 0))
                    continue;
                if (Ino > Super.NumInodes)
                {
                    IsComplete = false;
                    continue;
                }

                byte[] NameBytes;
                if (DeSize <= ShortNameMax)
                {
                    NameBytes = new byte[DeSize];
                    Buffer.BlockCopy(Content, Off + 5, NameBytes, 0, DeSize);
                }
                else if (DeSize == 0xFF)
                {
                    uint LongInode = ReadU32(Content, Off + 8, Be);
                    uint Check = ReadU32(Content, Off + 12, Be);
                    ulong ByteOffset = (ulong)LongInode * Super.BlockSize;
                    if (ByteOffset + 2 > Super.LongTree.Size)
                    {
                        IsComplete = false;
                        continue;
                    }
                    byte[] LongBlock = ReadTreeBlock(Super.LongTree, LongInode);
                    if (LongBlock == null)
                    {
                        IsComplete = false;
                        continue;
                    }
                    int LfSize = (int)ReadU16(LongBlock, 0, Be);
                    if ((LfSize <= 0) || (LfSize > LongNameMax) || (2 + LfSize > LongBlock.Length))
                    {
                        IsComplete = false;
                        continue;
                    }
                    NameBytes = new byte[LfSize];
                    Buffer.BlockCopy(LongBlock, 2, NameBytes, 0, LfSize);
                    if (!Super.Mmi && (LongNameChecksum(NameBytes) != Check))
                        IsComplete = false;
                }
                else
                {
                    IsComplete = false;
                    continue;
                }

                bool BadName = false;
                foreach (byte B in NameBytes)
                    if ((B == 0) || (B == (byte)'/') || (B == (byte)'\\'))
                        BadName = true;
                if (BadName || (NameBytes.Length == 0))
                {
                    IsComplete = false;
                    continue;
                }
                string Name = Encoding.UTF8.GetString(NameBytes);
                if ((Name == ".") || (Name == ".."))
                    continue;
                if (!SeenNames.Add(Name))
                {
                    IsComplete = false;
                    continue;
                }

                InodeEntry Inode;
                if (!TryReadInode(Ino, out Inode) || (Inode.Status == 2))
                {
                    IsComplete = false;
                    continue;
                }
                ushort Type = (ushort)(Inode.Mode & TypeMask);
                NodeKind Kind;
                if (Type == TypeDir) Kind = NodeKind.Directory;
                else if (Type == TypeReg) Kind = NodeKind.File;
                else if (Type == TypeLink) Kind = NodeKind.SymLink;
                else
                {
                    IsComplete = false;
                    continue;
                }
                TreeRoot Tree = MakeTree(Inode);
                if (!TreeValid(Tree) || ((Kind == NodeKind.Directory) && ((Inode.Size % DirEntrySize) != 0)))
                {
                    IsComplete = false;
                    continue;
                }

                string Path = (Dir.Path.Length == 0) ? Name : Dir.Path + "/" + Name;
                var Child = new Node
                {
                    Name = Name,
                    Path = Path,
                    Kind = Kind,
                    User = Inode.Uid,
                    Group = Inode.Gid,
                    Perm = (uint)(Inode.Mode & 0xFFF),
                    Size = Inode.Size,
                    InodeNo = Ino,
                    LinkCount = Inode.ExtMode == 0 ? 1 : Inode.ExtMode,
                    Created = ToDateTime(Inode.FTime),
                    Modified = ToDateTime(Inode.MTime),
                    Tree = Tree
                };
                if (Kind == NodeKind.SymLink)
                {
                    Child.SymlinkBytes = ReadTreeAll(Tree);
                    if (Child.SymlinkBytes == null)
                    {
                        IsComplete = false;
                        Child.SymlinkBytes = Array.Empty<byte>();
                    }
                    Child.SymlinkTarget = Encoding.UTF8.GetString(Child.SymlinkBytes);
                }

                Dir.Children.Add(Child);
                Nodes[Path] = Child;

                if (Kind == NodeKind.Directory)
                {
                    if (!VisitedDirectories.Add(Ino))
                    {
                        IsComplete = false;
                        continue;
                    }
                    ReadDirectoryTree(Child, Depth + 1);
                }
            }
        }

        private static DateTime ToDateTime(uint UnixSeconds)
        {
            if (UnixSeconds == 0)
                return DateTime.MinValue;
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(UnixSeconds).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private static string NormalizePath(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/"))
                return "";
            var Parts = new List<string>();
            foreach (string Part in Path.Split('/'))
            {
                if ((Part.Length == 0) || (Part == "."))
                    continue;
                if (Part == "..")
                    return null;
                Parts.Add(Part);
            }
            return String.Join("/", Parts);
        }

        private Node Resolve(string Path)
        {
            string Normalized = NormalizePath(Path);
            if (Normalized == null)
                return null;
            Nodes.TryGetValue(Normalized, out Node Result);
            return Result;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || (Dir.Kind != NodeKind.Directory))
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(Dir.Children.Count);
            foreach (Node Child in Dir.Children)
            {
                FilesystemItemType Type;
                switch (Child.Kind)
                {
                    case NodeKind.Directory: Type = FilesystemItemType.Directory; break;
                    case NodeKind.SymLink: Type = FilesystemItemType.SymLink; break;
                    default: Type = FilesystemItemType.File; break;
                }
                uint Size = (Child.Kind == NodeKind.Directory) ? 0u : (uint)Math.Min(Child.Size, UInt32.MaxValue);
                var Entry = new FilesystemEntry(Type, Child.Path, Child.User, Child.Group, Child.Perm, Size)
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    InodeId = Child.InodeNo,
                    LinkCount = (uint)Math.Max(1, Child.LinkCount)
                };
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind == NodeKind.Directory))
                return null;
            if (Node.Kind == NodeKind.SymLink)
                return Node.SymlinkBytes;
            byte[] Result = ReadTreeAll(Node.Tree);
            if (Result == null)
                IsComplete = false;
            return Result;
        }

        public string ReadLink(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.SymLink))
                return null;
            return Node.SymlinkTarget;
        }

        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = RootUser;
            Group = RootGroup;
            Mode = RootPerm;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.Directory))
                return null;
            return "qnx6:" + Node.InodeNo.ToString();
        }
    }
}
