using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only QNX4 filesystem reader (QNX 4.x, 512-byte blocks).
    /// Supports 64-byte inline/link directory entries, .inodes inode file,
    /// extent chains with IamXblk blocks, .bitmap allocation bitmap, long
    /// file names stored through .longfilenames, symlinks and timestamps.
    /// </summary>
    public sealed class Qnx4Reader : IFilesystemReader, IRootFsInfo,
        IDirectoryIdentity, IReadCompleteness
    {
        public const int BlockSize = 512;
        public const int EntrySize = 64;
        public const int MaxExtentsPerXblk = 60;

        private const int EntriesPerBlock = 8;
        private const byte FileUsed = 0x01;
        private const byte FileBusy = 0x04;
        private const byte FileLink = 0x08;
        private const byte FileInode = 0x10;

        private const ushort TypeMask = 0xF000;
        private const ushort TypeFifo = 0x1000;
        private const ushort TypeChar = 0x2000;
        private const ushort TypeDir = 0x4000;
        private const ushort TypeBlock = 0x6000;
        private const ushort TypeReg = 0x8000;
        private const ushort TypeLink = 0xA000;
        private const ushort TypeSocket = 0xC000;

        private enum NodeKind
        {
            File,
            Directory,
            SymLink
        }

        private struct Extent
        {
            public int Start; // zero-based block index
            public int Count; // blocks
        }

        private struct InodeInfo
        {
            public uint Size;
            public uint FirstBlock;
            public uint FirstCount;
            public uint Xblk;
            public uint FTime;
            public uint MTime;
            public uint ATime;
            public uint CTime;
            public ushort NumExtents;
            public ushort Mode;
            public ushort Uid;
            public ushort Gid;
            public ushort NLink;
            public byte Type;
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
            public uint FullMode;
            public uint Size;
            public long InodeOffset;
            public ulong InodeId;
            public int LinkCount;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public List<Extent> Extents;
            public string SymlinkTarget;
            public readonly List<Node> Children = new List<Node>();
            public bool Hidden;
        }

        private sealed class RawEntry
        {
            public string Name;
            public byte[] NameBytes;
            public bool IsLink;
            public int RecordOffset;
            public int InodeOffset;
            public int LfnBlock;
            public bool IsDot;
        }

        private readonly byte[] Data;
        private readonly int TotalBlocks;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly HashSet<long> VisitedDirectories = new HashSet<long>();

        public long VolumeBytes => Data.Length;
        public int TotalBlocksCount => TotalBlocks;
        public int FreeBlocks { get; private set; }
        public bool IsComplete { get; private set; } = true;

        private uint RootUser;
        private uint RootGroup;
        private uint RootPerm;

        public Qnx4Reader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if ((this.Data.Length < 4 * BlockSize) || ((this.Data.Length % BlockSize) != 0))
                throw new InvalidOperationException("Not a QNX4 filesystem image (bad size)");

            TotalBlocks = this.Data.Length / BlockSize;

            // Root inode is the first record of block 2 (zero-based block 1).
            byte[] Super = ReadRecord(BlockSize);
            InodeInfo RootInode;
            if (!TryParseInode(Super, 0, out RootInode))
                throw new InvalidOperationException("QNX4 root inode is invalid");
            if ((Super[0] != (byte)'/') || (Super[1] != 0) ||
                ((RootInode.Mode & TypeMask) != TypeDir) ||
                (RootInode.Size == 0) || ((RootInode.Size % EntrySize) != 0))
                throw new InvalidOperationException("Not a QNX4 filesystem image");

            List<Extent> RootExtents;
            if (!TryParseExtents(RootInode, out RootExtents))
                throw new InvalidOperationException("QNX4 root directory extents are invalid");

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
                FullMode = RootInode.Mode,
                Size = RootInode.Size,
                InodeOffset = BlockSize,
                InodeId = (ulong)(BlockSize / EntrySize),
                LinkCount = RootInode.NLink,
                Created = ToDateTime(RootInode.FTime),
                Modified = ToDateTime(RootInode.MTime),
                Extents = RootExtents
            };
            Nodes[""] = Root;
            VisitedDirectories.Add(Root.InodeOffset);

            ValidateRootMetadata();

            ReadDirectoryTree(Root, 0);
        }

        public static bool IsQnx4(byte[] Data, string SourceName = null)
        {
            if ((Data == null) || (Data.Length < 4 * BlockSize) || ((Data.Length % BlockSize) != 0))
                return false;
            if ((Data[BlockSize] != (byte)'/') || (Data[BlockSize + 1] != 0))
                return false;
            try
            {
                new Qnx4Reader(Data, SourceName);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static uint ReadU16(byte[] B, int O) => (uint)(B[O] | (B[O + 1] << 8));

        private static uint ReadU32(byte[] B, int O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        private byte[] ReadRecord(int Offset)
        {
            if ((Offset < 0) || (Offset + EntrySize > Data.Length))
                return null;
            var Result = new byte[EntrySize];
            Buffer.BlockCopy(Data, Offset, Result, 0, EntrySize);
            return Result;
        }

        private static bool TryParseInode(byte[] Rec, int Offset, out InodeInfo Inode)
        {
            Inode = new InodeInfo();
            if ((Rec == null) || (Offset < 0) || (Offset + EntrySize > Rec.Length))
                return false;
            Inode.Size = ReadU32(Rec, Offset + 16);
            Inode.FirstBlock = ReadU32(Rec, Offset + 20);
            Inode.FirstCount = ReadU32(Rec, Offset + 24);
            Inode.Xblk = ReadU32(Rec, Offset + 28);
            Inode.FTime = ReadU32(Rec, Offset + 32);
            Inode.MTime = ReadU32(Rec, Offset + 36);
            Inode.ATime = ReadU32(Rec, Offset + 40);
            Inode.CTime = ReadU32(Rec, Offset + 44);
            Inode.NumExtents = (ushort)ReadU16(Rec, Offset + 48);
            Inode.Mode = (ushort)ReadU16(Rec, Offset + 50);
            Inode.Uid = (ushort)ReadU16(Rec, Offset + 52);
            Inode.Gid = (ushort)ReadU16(Rec, Offset + 54);
            Inode.NLink = (ushort)ReadU16(Rec, Offset + 56);
            Inode.Type = Rec[Offset + 62];
            Inode.Status = Rec[Offset + 63];
            return true;
        }

        private bool TryParseExtents(InodeInfo Inode, out List<Extent> Result)
        {
            Result = new List<Extent>();
            long Needed = ((long)Inode.Size + BlockSize - 1) / BlockSize;
            if (Needed > int.MaxValue)
                return false;

            if (Inode.NumExtents == 0)
            {
                if ((Needed != 0) || (Inode.FirstCount != 0))
                    return false;
                return true;
            }

            if ((Inode.FirstBlock < 1) || (Inode.FirstBlock > (uint)TotalBlocks) || (Inode.FirstCount == 0))
                return false;
            long Start = (long)Inode.FirstBlock - 1;
            if (Start + Inode.FirstCount > TotalBlocks)
                return false;
            Result.Add(new Extent { Start = (int)Start, Count = (int)Inode.FirstCount });

            int Remaining = Inode.NumExtents - 1;
            uint Xblk = Inode.Xblk;
            var Seen = new HashSet<uint>();
            while (Remaining > 0)
            {
                if ((Xblk == 0) || (Xblk > (uint)TotalBlocks) || !Seen.Add(Xblk))
                    return false;
                long Off = ((long)Xblk - 1) * BlockSize;
                if ((Off < 0) || (Off + BlockSize > Data.Length))
                    return false;
                if ((Data[Off + 496] != (byte)'I') || (Data[Off + 497] != (byte)'a') ||
                    (Data[Off + 498] != (byte)'m') || (Data[Off + 499] != (byte)'X') ||
                    (Data[Off + 500] != (byte)'b') || (Data[Off + 501] != (byte)'l') ||
                    (Data[Off + 502] != (byte)'k'))
                    return false;
                int Count = Data[Off + 8];
                if ((Count <= 0) || (Count > MaxExtentsPerXblk) || (Count > Remaining))
                    return false;
                for (int I = 0; I < Count; I++)
                {
                    int EOff = (int)Off + 16 + I * 8;
                    uint B = ReadU32(Data, EOff);
                    uint C = ReadU32(Data, EOff + 4);
                    if ((B < 1) || (B > (uint)TotalBlocks) || (C == 0))
                        return false;
                    long S = (long)B - 1;
                    if (S + C > TotalBlocks)
                        return false;
                    Result.Add(new Extent { Start = (int)S, Count = (int)C });
                    Remaining--;
                }
                Xblk = ReadU32(Data, (int)Off);
            }

            long Total = 0;
            foreach (var E in Result)
                Total += E.Count;
            return Total >= Needed;
        }

        private uint ReadExtentBytes(List<Extent> Extents, uint Size, byte[] Destination, int DestinationOffset = 0)
        {
            uint Remaining = Size;
            int OutPos = DestinationOffset;
            foreach (var E in Extents)
            {
                for (int I = 0; (I < E.Count) && (Remaining > 0); I++)
                {
                    long Off = ((long)(E.Start + I)) * BlockSize;
                    if ((Off < 0) || (Off + BlockSize > Data.Length))
                        return 0;
                    int Take = (int)Math.Min((uint)BlockSize, Remaining);
                    if (Destination != null)
                        Buffer.BlockCopy(Data, (int)Off, Destination, OutPos, Take);
                    OutPos += Take;
                    Remaining -= (uint)Take;
                }
                if (Remaining == 0)
                    break;
            }
            return Size - Remaining;
        }

        private byte[] ReadNodeContent(Node Node)
        {
            if (Node.Size == 0)
                return Array.Empty<byte>();
            if (Node.Size > int.MaxValue)
            {
                IsComplete = false;
                return null;
            }
            var Result = new byte[Node.Size];
            uint Got = ReadExtentBytes(Node.Extents, Node.Size, Result);
            if (Got != Node.Size)
            {
                IsComplete = false;
                return null;
            }
            return Result;
        }

        private void ValidateRootMetadata()
        {
            bool FoundBitmap = false;
            bool FoundInodes = false;

            foreach (RawEntry Entry in EnumerateDirectoryRaw(Root))
            {
                if (Entry.IsDot)
                    continue;
                if ((Entry.Name == ".bitmap") && !Entry.IsLink)
                {
                    byte[] Rec = ReadRecord(Entry.InodeOffset);
                    InodeInfo Bm;
                    if ((Rec == null) || !TryParseInode(Rec, 0, out Bm) ||
                        ((Bm.Mode & TypeMask) != TypeReg) ||
                        ((Bm.Status & FileUsed) == 0))
                        throw new InvalidOperationException("QNX4 .bitmap entry is invalid");
                    List<Extent> BmExt;
                    if (!TryParseExtents(Bm, out BmExt))
                        throw new InvalidOperationException("QNX4 .bitmap extents are invalid");
                    long NeededBytes = ((long)TotalBlocks + 7) / 8;
                    if (Bm.Size < NeededBytes)
                        throw new InvalidOperationException("QNX4 .bitmap is too small");
                    int BmCount = (int)Math.Min((long)Bm.Size, (long)((NeededBytes + BlockSize - 1) / BlockSize) * BlockSize);
                    if (BmCount > int.MaxValue)
                        BmCount = int.MaxValue;
                    var Bits = new byte[BmCount];
                    uint Got = ReadExtentBytes(BmExt, (uint)BmCount, Bits);
                    if (Got < NeededBytes)
                        throw new InvalidOperationException("QNX4 .bitmap cannot be read");
                    int Free = 0;
                    for (int B = 0; B < TotalBlocks; B++)
                    {
                        bool Used = (Bits[B >> 3] & (1 << (B & 7))) != 0;
                        if (!Used)
                            Free++;
                    }
                    FreeBlocks = Free;
                    FoundBitmap = true;
                }
                else if (Entry.Name == ".inodes")
                {
                    byte[] Rec = ReadRecord(Entry.InodeOffset);
                    InodeInfo In;
                    if ((Rec == null) || !TryParseInode(Rec, 0, out In) ||
                        ((In.Mode & TypeMask) != TypeReg) || (In.Size < 16) ||
                        ((In.Status & FileUsed) == 0))
                        throw new InvalidOperationException("QNX4 .inodes entry is invalid");
                    List<Extent> InExt;
                    if (!TryParseExtents(In, out InExt))
                        throw new InvalidOperationException("QNX4 .inodes extents are invalid");
                    var Sig = new byte[16];
                    if (ReadExtentBytes(InExt, 16, Sig) != 16 ||
                        (Encoding.ASCII.GetString(Sig, 0, 16) != "IamTHE.inodeFILE"))
                        throw new InvalidOperationException("QNX4 .inodes signature is invalid");
                    FoundInodes = true;
                }
            }

            if (!FoundBitmap || !FoundInodes)
                throw new InvalidOperationException("QNX4 root metadata entries are missing");
        }

        private IEnumerable<RawEntry> EnumerateDirectoryRaw(Node Dir)
        {
            long Logical = 0;
            foreach (var E in Dir.Extents)
            {
                for (int I = 0; (I < E.Count) && (Logical < Dir.Size); I++)
                {
                    int BlockZb = E.Start + I;
                    long BlockOff = (long)BlockZb * BlockSize;
                    if ((BlockOff < 0) || (BlockOff + BlockSize > Data.Length))
                        yield break;
                    for (int Slot = 0; Slot < EntriesPerBlock; Slot++)
                    {
                        if (Logical >= Dir.Size)
                            yield break;
                        int RecOff = (int)(BlockOff + Slot * EntrySize);
                        byte Status = Data[RecOff + 63];
                        bool Used = (Status & FileUsed) != 0;
                        bool Link = (Status & FileLink) != 0;
                        Logical += EntrySize;
                        if (Data[RecOff] == 0)
                            continue;
                        if (!Used && !Link)
                            continue;
                        if (Used && Link)
                        {
                            IsComplete = false;
                            continue;
                        }

                        RawEntry Result = null;
                        if (Link)
                        {
                            byte[] NameBytes = ReadName(Data, RecOff, 48);
                            int LfnBlock = (int)ReadU32(Data, RecOff + 53);
                            if (LfnBlock != 0)
                            {
                                if ((LfnBlock < 1) || (LfnBlock > TotalBlocks))
                                {
                                    IsComplete = false;
                                    continue;
                                }
                                int LfnOff = (LfnBlock - 1) * BlockSize;
                                if ((LfnOff >= 0) && (LfnOff + BlockSize <= Data.Length))
                                {
                                    byte[] LongName = ReadName(Data, LfnOff + 6, 505);
                                    if (LongName.Length > 0)
                                        NameBytes = LongName;
                                }
                            }
                            uint TargetBlock = ReadU32(Data, RecOff + 48);
                            int TargetSlot = Data[RecOff + 52];
                            if ((TargetBlock < 1) || (TargetBlock > (uint)TotalBlocks) || (TargetSlot >= EntriesPerBlock))
                            {
                                IsComplete = false;
                                continue;
                            }
                            Result = new RawEntry
                            {
                                NameBytes = NameBytes,
                                IsLink = true,
                                RecordOffset = RecOff,
                                InodeOffset = (int)((TargetBlock - 1) * BlockSize) + TargetSlot * EntrySize,
                                LfnBlock = LfnBlock
                            };
                        }
                        else
                        {
                            Result = new RawEntry
                            {
                                NameBytes = ReadName(Data, RecOff, 16),
                                IsLink = false,
                                RecordOffset = RecOff,
                                InodeOffset = RecOff
                            };
                        }

                        if ((Result.NameBytes.Length == 0) || HasInvalidName(Result.NameBytes))
                        {
                            IsComplete = false;
                            continue;
                        }
                        Result.Name = Encoding.UTF8.GetString(Result.NameBytes);
                        if ((Result.Name == ".") || (Result.Name == ".."))
                        {
                            Result.IsDot = true;
                            yield return Result;
                            continue;
                        }
                        yield return Result;
                    }
                }
            }
        }

        private static byte[] ReadName(byte[] Buf, int Offset, int Max)
        {
            int Len = 0;
            while ((Len < Max) && (Buf[Offset + Len] != 0))
                Len++;
            var Result = new byte[Len];
            if (Len > 0)
                Buffer.BlockCopy(Buf, Offset, Result, 0, Len);
            return Result;
        }

        private static bool HasInvalidName(byte[] NameBytes)
        {
            foreach (byte B in NameBytes)
                if ((B == 0) || (B == (byte)'/'))
                    return true;
            return false;
        }

        private void ReadDirectoryTree(Node Dir, int Depth)
        {
            if (Depth > 64)
            {
                IsComplete = false;
                return;
            }

            bool RootDir = ReferenceEquals(Dir, Root);
            var SeenNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (RawEntry Entry in EnumerateDirectoryRaw(Dir))
            {
                if (Entry.IsDot)
                    continue;

                bool Hidden = RootDir && ((Entry.Name == ".bitmap") ||
                    (Entry.Name == ".inodes") || (Entry.Name == ".longfilenames"));
                if (Hidden)
                    continue;

                if (!SeenNames.Add(Entry.Name))
                {
                    IsComplete = false;
                    continue;
                }

                byte[] Rec = ReadRecord(Entry.InodeOffset);
                InodeInfo Inode;
                if ((Rec == null) || !TryParseInode(Rec, 0, out Inode) ||
                    ((Inode.Status & FileUsed) == 0) || ((Inode.Status & FileLink) != 0))
                {
                    IsComplete = false;
                    continue;
                }

                ushort Type = (ushort)(Inode.Mode & TypeMask);
                NodeKind Kind;
                if (Type == TypeDir)
                    Kind = NodeKind.Directory;
                else if (Type == TypeReg)
                    Kind = NodeKind.File;
                else if (Type == TypeLink)
                    Kind = NodeKind.SymLink;
                else
                {
                    // QNX4 device/FIFO/socket records are not used by the driver and
                    // have no portable on-disk major/minor encoding.
                    IsComplete = false;
                    continue;
                }

                List<Extent> Extents;
                if (!TryParseExtents(Inode, out Extents))
                {
                    IsComplete = false;
                    continue;
                }

                string Path = (Dir.Path.Length == 0) ? Entry.Name : Dir.Path + "/" + Entry.Name;
                var Child = new Node
                {
                    Name = Entry.Name,
                    Path = Path,
                    Kind = Kind,
                    User = Inode.Uid,
                    Group = Inode.Gid,
                    Perm = (uint)(Inode.Mode & 0xFFF),
                    FullMode = Inode.Mode,
                    Size = Inode.Size,
                    InodeOffset = Entry.InodeOffset,
                    InodeId = (ulong)(Entry.InodeOffset / EntrySize),
                    LinkCount = Inode.NLink,
                    Created = ToDateTime(Inode.FTime),
                    Modified = ToDateTime(Inode.MTime),
                    Extents = Extents,
                    Hidden = Hidden
                };

                if (Kind == NodeKind.SymLink)
                {
                    byte[] Content = ReadNodeContent(Child);
                    if (Content == null)
                        Child.SymlinkTarget = "";
                    else
                        Child.SymlinkTarget = Encoding.UTF8.GetString(Content);
                }

                Dir.Children.Add(Child);
                Nodes[Path] = Child;

                if (Kind == NodeKind.Directory)
                {
                    if (!VisitedDirectories.Add(Entry.InodeOffset))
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
                uint EntrySizeValue = (Child.Kind == NodeKind.Directory) ? 0u : Child.Size;
                var Entry = new FilesystemEntry(Type, Child.Path, Child.User, Child.Group, Child.Perm, EntrySizeValue)
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    InodeId = Child.InodeId,
                    LinkCount = (uint)(Child.LinkCount == 0 ? 1 : Child.LinkCount)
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
            return ReadNodeContent(Node);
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
            return "qnx4:" + Node.InodeId.ToString();
        }
    }
}
