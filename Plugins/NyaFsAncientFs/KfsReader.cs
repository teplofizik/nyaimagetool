using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Reader for the Plan 9 kfs (old local) disk file system. Blocks are
    /// RBUFSIZE bytes (512..16384, multiple of 512); block 0 carries the
    /// "kfs wren device" buffer-size note, block 1 the superblock and its
    /// embedded free list, block 2 the root Dentry. Every other block ends
    /// with an 8-byte Tag (pad, tag, qid path); directory entries are packed
    /// Dentry records (88 bytes) inside Tdir data blocks. Files and
    /// directories use six direct blocks, single indirect and double
    /// indirect pointer blocks.
    /// </summary>
    public sealed class KfsReader : IFilesystemReader, IReadCompleteness,
        IRootFsInfo, IDirectoryIdentity
    {
        private const int MaxDepth = 64;

        private sealed class DentryInfo
        {
            public string Name = "";
            public ushort UidRaw;
            public ushort GidRaw;
            public ushort Mode;
            public uint Qid;
            public bool QidIsDirectory;
            public uint QidVersion;
            public int Size;
            public readonly uint[] Dblock = new uint[KfsFormat.DirectBlocks];
            public uint Iblock;
            public uint Diblock;
            public uint Atime;
            public uint Mtime;
        }

        private sealed class Node
        {
            public string Name = "";
            public string Path = "";
            public bool IsDir;
            public uint Qid;
            public ushort UidRaw;
            public ushort GidRaw;
            public ushort Mode;
            public int Size;
            public readonly uint[] Dblock = new uint[KfsFormat.DirectBlocks];
            public uint Iblock;
            public uint Diblock;
            public uint Atime;
            public uint Mtime;
            public readonly List<Node> Children = new List<Node>();

            public FilesystemItemType Type =>
                IsDir ? FilesystemItemType.Directory : FilesystemItemType.File;
        }

        private readonly byte[] Data;
        private readonly int BlockSize;
        private readonly int BufSize;
        private readonly int DirPerBuf;
        private readonly int IndPerBuf;
        private readonly long MaxStreamBlocks;
        private readonly uint Fstart;
        private readonly uint Fsize;
        private readonly uint Tfree;
        private readonly uint Qidgen;
        private readonly uint Fsok;
        private readonly Dictionary<string, Node> Nodes =
            new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly HashSet<uint> VisitedDirs = new HashSet<uint>();
        private readonly Node Root;

        private bool Complete = true;

        public KfsReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsKfs(this.Data))
                throw new InvalidOperationException("Not a Plan 9 kfs file system");

            KfsFormat.TryReadGeometry(this.Data, out BlockSize, out _);
            BufSize = KfsFormat.BufferSize(BlockSize);
            DirPerBuf = KfsFormat.DirPerBuf(BlockSize);
            IndPerBuf = KfsFormat.IndPerBuf(BlockSize);
            MaxStreamBlocks = KfsFormat.DirectBlocks + IndPerBuf +
                (long)IndPerBuf * IndPerBuf;

            int SuperOffset = BlockSize;
            Fstart = KfsFormat.ReadU32(this.Data, SuperOffset + 0);
            Fsize = KfsFormat.ReadU32(this.Data, SuperOffset + 4);
            Tfree = KfsFormat.ReadU32(this.Data, SuperOffset + 8);
            Qidgen = KfsFormat.ReadU32(this.Data, SuperOffset + 12);
            Fsok = KfsFormat.ReadU32(this.Data, SuperOffset + 16);

            byte[] RootBlock = ReadRawBlock(2);
            if ((RootBlock == null) ||
                !ParseDentry(RootBlock, 0, out DentryInfo RootDentry))
                throw new InvalidOperationException("Invalid kfs root directory");

            Root = CreateNode(RootDentry, "");
            Root.Name = "/";
            Nodes[""] = Root;
            Root.Path = "";
            VisitedDirs.Add(Root.Qid);
            LoadDirectory(Root, 0);
        }

        public static bool IsKfs(byte[] Data)
        {
            if (!KfsFormat.TryReadGeometry(Data, out int BlockSize, out int TotalBlocks))
                return false;

            int BufSize = KfsFormat.BufferSize(BlockSize);
            long SuperOffset = (long)BlockSize;
            if (!KfsFormat.TagMatches(ReadRawBlock(Data, BlockSize, 1), BlockSize,
                    KfsFormat.TagSuper, KfsFormat.QpSuper))
                return false;
            if (!KfsFormat.TagMatches(ReadRawBlock(Data, BlockSize, 2), BlockSize,
                    KfsFormat.TagDir, KfsFormat.QpRoot))
                return false;

            uint Fstart = KfsFormat.ReadU32(Data, (int)SuperOffset + 0);
            uint Fsize = KfsFormat.ReadU32(Data, (int)SuperOffset + 4);
            uint Tfree = KfsFormat.ReadU32(Data, (int)SuperOffset + 8);
            uint Qidgen = KfsFormat.ReadU32(Data, (int)SuperOffset + 12);
            if ((Fstart != 1) || (Fsize != (uint)TotalBlocks))
                return false;
            if ((Tfree > (uint)(TotalBlocks - 1)) || (Qidgen < KfsFormat.QpRoot))
                return false;

            byte[] RootBlock = ReadRawBlock(Data, BlockSize, 2);
            int RootOff = 0;
            ushort Mode = KfsFormat.ReadU16(RootBlock, RootOff + 32);
            if (((Mode & KfsFormat.ModeAllocated) == 0) ||
                ((Mode & KfsFormat.ModeDirectory) == 0))
                return false;
            uint Qid = KfsFormat.ReadU32(RootBlock, RootOff + 36);
            if (((Qid & KfsFormat.QpDir) == 0) ||
                ((Qid & ~KfsFormat.QpDir) != KfsFormat.QpRoot))
                return false;
            if ((RootBlock[RootOff] != (byte)'/') ||
                (RootBlock[RootOff + 1] != 0))
                return false;
            // Dentry record must fit inside the block payload.
            if (BufSize < KfsFormat.DentrySize)
                return false;
            return true;
        }

        public string VolumeName => null;
        public long VolumeBytes => Data.LongLength;
        public int BlockSizeBytes => BlockSize;
        public int BufferBytes => BufSize;
        public int DirectoryEntriesPerBlock => DirPerBuf;
        public int IndirectEntriesPerBlock => IndPerBuf;
        public long TotalBlocks => Fsize;
        public long UsedBlocks => (long)Fsize - 1L - Tfree;
        public long FreeBlocks => Tfree;
        public bool IsClean => Fsok != 0;
        public uint QidGenerator => Qidgen;
        public int SuperBlockOffset => BlockSize;
        public bool IsComplete => Complete;

        public byte[] Read(string Path)
        {
            Node Node = Find(Path);
            if ((Node == null) || Node.IsDir || (Node.Size < 0))
                return null;
            if (Node.Size == 0)
                return Array.Empty<byte>();

            byte[] Result = new byte[Node.Size];
            int DataBlocks = (int)(((long)Node.Size + BufSize - 1) / BufSize);
            for (int I = 0; I < DataBlocks; I++)
            {
                if (!TryResolveBlock(Node, I, out uint Addr))
                {
                    Complete = false;
                    return null;
                }

                long Offset = (long)I * BufSize;
                int Count = (int)Math.Min(BufSize, (long)Node.Size - Offset);
                if (Addr == 0)
                    continue; // sparse hole reads as zeroes

                if (!ReadValidatedBlock(Addr, KfsFormat.TagFile, Node.Qid,
                        out byte[] Block))
                    return null;
                Array.Copy(Block, 0, Result, Offset, Count);
            }
            return Result;
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Node = Find(Path);
            if ((Node == null) || !Node.IsDir)
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>(Node.Children.Count);
            foreach (var Child in Node.Children)
            {
                uint Size = Child.IsDir ? 0u : (uint)Math.Max(Child.Size, 0);
                DateTime Time = FromUnix(Child.Mtime);
                Result.Add(new FilesystemEntry(
                    Child.Type,
                    Child.Path,
                    MapId(Child.UidRaw),
                    MapId(Child.GidRaw),
                    (uint)(Child.Mode & 0x1FF),
                    Size)
                {
                    Created = Time,
                    Modified = Time,
                    InodeId = Child.Qid,
                    LinkCount = 1
                });
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = MapId(Root.UidRaw);
            Group = MapId(Root.GidRaw);
            Mode = (uint)(Root.Mode & 0x1FF);
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node Node = Find(Path);
            if ((Node == null) || !Node.IsDir)
                return null;
            return "kfs:" + Node.Qid;
        }

        private void LoadDirectory(Node Dir, int Depth)
        {
            if (Depth > MaxDepth)
            {
                Complete = false;
                return;
            }

            if (Dir.Qid == 0)
                Complete = false;

            for (long Index = 0; ; Index++)
            {
                if (Index >= MaxStreamBlocks)
                {
                    Complete = false;
                    break;
                }

                if (!TryResolveBlock(Dir, Index, out uint Addr))
                    break;
                if (Addr == 0)
                    break;

                if (!ReadValidatedBlock(Addr, KfsFormat.TagDir, Dir.Qid, out byte[] Block))
                    break;

                for (int Slot = 0; Slot < DirPerBuf; Slot++)
                {
                    int Off = Slot * KfsFormat.DentrySize;
                    if (Off + KfsFormat.DentrySize > BufSize)
                        break;

                    ushort Mode = KfsFormat.ReadU16(Block, Off + 32);
                    if ((Mode & KfsFormat.ModeAllocated) == 0)
                        continue;
                    if (!ParseDentry(Block, Off, out DentryInfo Entry))
                    {
                        Complete = false;
                        continue;
                    }
                    if ((Entry.Name == ".") || (Entry.Name == "..") ||
                        (Entry.Name.IndexOf('/') >= 0))
                    {
                        Complete = false;
                        continue;
                    }

                    string ChildPath = (Dir.Path.Length == 0) ?
                        Entry.Name : Dir.Path + "/" + Entry.Name;
                    if (Nodes.ContainsKey(ChildPath))
                    {
                        Complete = false;
                        continue;
                    }

                    Node Child = CreateNode(Entry, ChildPath);
                    Dir.Children.Add(Child);
                    Nodes[ChildPath] = Child;

                    if (Child.IsDir)
                    {
                        if ((Child.Qid == 0) || !VisitedDirs.Add(Child.Qid))
                        {
                            Complete = false;
                            continue;
                        }
                        if (Depth + 1 > MaxDepth)
                        {
                            Complete = false;
                            continue;
                        }
                        LoadDirectory(Child, Depth + 1);
                    }
                    else if (Child.Size < 0)
                    {
                        Complete = false;
                    }
                }
            }
        }

        private Node CreateNode(DentryInfo Entry, string Path)
        {
            var Node = new Node
            {
                Name = Entry.Name,
                Path = Path,
                IsDir = (Entry.Mode & KfsFormat.ModeDirectory) != 0,
                Qid = Entry.Qid,
                UidRaw = Entry.UidRaw,
                GidRaw = Entry.GidRaw,
                Mode = Entry.Mode,
                Size = Entry.Size,
                Iblock = Entry.Iblock,
                Diblock = Entry.Diblock,
                Atime = Entry.Atime,
                Mtime = Entry.Mtime
            };
            Array.Copy(Entry.Dblock, Node.Dblock, Node.Dblock.Length);
            return Node;
        }

        private static bool ParseDentry(byte[] Block, int Off, out DentryInfo Entry)
        {
            Entry = null;
            if (Off < 0 || Off + KfsFormat.DentrySize > Block.Length)
                return false;

            int NameLen = 0;
            while ((NameLen < KfsFormat.NameLength) &&
                (Block[Off + NameLen] != 0))
                NameLen++;
            if ((NameLen == 0) || (NameLen >= KfsFormat.NameLength))
                return false;

            string Name;
            try
            {
                Name = new UTF8Encoding(false, true).GetString(Block, Off, NameLen);
            }
            catch (DecoderFallbackException)
            {
                Name = Encoding.UTF8.GetString(Block, Off, NameLen);
            }

            uint RawQid = KfsFormat.ReadU32(Block, Off + 36);
            var Result = new DentryInfo
            {
                Name = Name,
                UidRaw = KfsFormat.ReadU16(Block, Off + 28),
                GidRaw = KfsFormat.ReadU16(Block, Off + 30),
                Mode = KfsFormat.ReadU16(Block, Off + 32),
                Qid = RawQid & ~KfsFormat.QpDir,
                QidIsDirectory = (RawQid & KfsFormat.QpDir) != 0,
                QidVersion = KfsFormat.ReadU32(Block, Off + 40),
                Size = KfsFormat.ReadI32(Block, Off + 44),
                Iblock = KfsFormat.ReadU32(Block, Off + 72),
                Diblock = KfsFormat.ReadU32(Block, Off + 76),
                Atime = KfsFormat.ReadU32(Block, Off + 80),
                Mtime = KfsFormat.ReadU32(Block, Off + 84)
            };
            for (int I = 0; I < KfsFormat.DirectBlocks; I++)
                Result.Dblock[I] = KfsFormat.ReadU32(Block, Off + 48 + I * 4);
            Entry = Result;
            return true;
        }

        private bool TryResolveBlock(Node Node, long BlockIndex, out uint Addr)
        {
            Addr = 0;
            if (BlockIndex < 0)
                return false;

            if (BlockIndex < KfsFormat.DirectBlocks)
            {
                Addr = Node.Dblock[BlockIndex];
                return true;
            }

            long A = BlockIndex - KfsFormat.DirectBlocks;
            if (A < IndPerBuf)
            {
                if (Node.Iblock == 0)
                    return true;
                if (!ReadValidatedBlock(Node.Iblock, KfsFormat.TagInd1, Node.Qid,
                        out byte[] Indirect))
                    return false;
                Addr = KfsFormat.ReadU32(Indirect, (int)A * 4);
                return true;
            }

            A -= IndPerBuf;
            long DoubleRange = (long)IndPerBuf * IndPerBuf;
            if (A >= DoubleRange)
                return false;

            if (Node.Diblock == 0)
                return true;
            if (!ReadValidatedBlock(Node.Diblock, KfsFormat.TagInd2, Node.Qid,
                    out byte[] DoubleIndirect))
                return false;
            uint FirstLevelAddr = KfsFormat.ReadU32(DoubleIndirect,
                (int)(A / IndPerBuf) * 4);
            if (FirstLevelAddr == 0)
                return true;
            if (!ReadValidatedBlock(FirstLevelAddr, KfsFormat.TagInd1, Node.Qid,
                    out byte[] FirstLevel))
                return false;
            Addr = KfsFormat.ReadU32(FirstLevel, (int)(A % IndPerBuf) * 4);
            return true;
        }

        private bool ReadValidatedBlock(uint Addr, int Tag, uint Qid, out byte[] Block)
        {
            Block = null;
            byte[] Raw = ReadRawBlock(Addr);
            if (Raw == null)
            {
                Complete = false;
                return false;
            }
            if (!KfsFormat.TagMatches(Raw, BlockSize, Tag, Qid))
            {
                Complete = false;
                return false;
            }
            Block = Raw;
            return true;
        }

        private byte[] ReadRawBlock(uint Addr)
        {
            if ((Addr < 1) || (Addr >= Fsize))
                return null;
            long Offset = (long)Addr * BlockSize;
            if ((Offset < 0) || (Offset + BlockSize > Data.LongLength))
                return null;
            var Block = new byte[BlockSize];
            Array.Copy(Data, Offset, Block, 0, BlockSize);
            return Block;
        }

        private static byte[] ReadRawBlock(byte[] Data, int BlockSize, uint Addr)
        {
            long Offset = (long)Addr * BlockSize;
            if ((Offset < 0) || (Offset + BlockSize > Data.LongLength))
                return null;
            var Block = new byte[BlockSize];
            Array.Copy(Data, Offset, Block, 0, BlockSize);
            return Block;
        }

        private Node Find(string Path)
        {
            if (String.IsNullOrEmpty(Path))
                return Root;
            string Normalized = Path.Replace('\\', '/');
            while (Normalized.IndexOf("//", StringComparison.Ordinal) >= 0)
                Normalized = Normalized.Replace("//", "/");
            Normalized = Normalized.Trim('/');
            if ((Normalized.Length == 0) || (Normalized == "."))
                return Root;
            return Nodes.TryGetValue(Normalized, out Node Node) ? Node : null;
        }

        private static uint MapId(ushort Raw) =>
            (Raw == 0xFFFF) ? UInt32.MaxValue : Raw;

        private static DateTime FromUnix(uint Seconds)
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(Seconds).UtcDateTime;
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTime.MinValue;
            }
        }
    }
}
