using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only AtheOS / Syllable AFS (AtheOS File System) reader. Supports
    /// 1024..8192-byte blocks, little/big-endian superblocks, old superblocks
    /// at offset 0, directory B+trees, direct/indirect/double-indirect data
    /// streams, SmallData and attribute-directory extended attributes, symlinks,
    /// FIFO and device mode bits. Pending journal blocks (if any) are replayed
    /// in memory before reading.
    /// </summary>
    public sealed class AfsReader : IFilesystemReader, IReadCompleteness,
        IRootFsInfo, IRootXattrs, IDirectoryIdentity
    {
        private sealed class Node
        {
            public string Name;
            public string Path;
            public FilesystemItemType Type;
            public uint Mode;
            public uint User;
            public uint Group;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public long InodeBlock;
            public long DataSize;
            public AfsInode Inode;
            public Dictionary<string, byte[]> Xattrs;
            public readonly List<Node> Children = new List<Node>();
            public bool IsDirectory => Type == FilesystemItemType.Directory;
        }

        private const int DirectoryRecordSize = 1024;
        private const int MaxKeySize = 255;

        private readonly byte[] SourceData;
        private readonly byte[] Bytes;
        private readonly AfsSuperBlock Sb;
        private readonly int BlockSize;
        private readonly int BlockShift;
        private readonly bool BigEndian;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes =
            new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly HashSet<int> VisitedDirectories = new HashSet<int>();
        private bool Complete = true;

        public string VolumeName => Sb.VolumeName;
        public int BlockSizeValue => BlockSize;
        public int BlockSizeBytes => BlockSize;
        public int BlockShiftValue => BlockShift;
        public long TotalBlocks => Sb.NumBlocks;
        public long UsedBlocks => Sb.UsedBlocks;
        public long FreeBlocks => Sb.NumBlocks - Sb.UsedBlocks;
        public long BitmapUsedBlocks { get; private set; }
        public long VolumeBytes => SourceData.Length;
        public bool BigEndianOrder => BigEndian;
        public int SuperBlockOffset => Sb.SuperBlockOffset;
        public bool JournalReplayed { get; private set; }
        public int BitmapStart => checked((int)Sb.BitmapStart);
        public bool IsComplete => Complete;

        private AfsReader()
        {
        }

        public AfsReader(byte[] Data, string SourceName = null)
        {
            if (!AfsSuperBlock.TryRead(Data, out var parsed))
                throw new InvalidOperationException("Not an AtheOS/Syllable AFS filesystem");

            SourceData = Data;
            Sb = parsed;
            BlockSize = Sb.BlockSize;
            BlockShift = Sb.BlockShift;
            BigEndian = Sb.BigEndian;
            Bytes = ReplayJournal(Data);

            Root = new Node
            {
                Name = "",
                Path = "",
                Type = FilesystemItemType.Directory,
                Mode = 0x1ED,
                InodeBlock = -1
            };
            Nodes[""] = Root;

            try
            {
                BitmapUsedBlocks = CountBitmapUsedBlocks();
            }
            catch
            {
                Complete = false;
                BitmapUsedBlocks = 0;
            }

            LoadRoot();
        }

        private AfsReader(byte[] Data, AfsSuperBlock Sb, byte[] Bytes, bool journalReplayed)
        {
            SourceData = Data;
            this.Sb = Sb;
            BlockSize = Sb.BlockSize;
            BlockShift = Sb.BlockShift;
            BigEndian = Sb.BigEndian;
            this.Bytes = Bytes;
            JournalReplayed = journalReplayed;
        }

        public static bool IsAfs(byte[] Data) =>
            AfsSuperBlock.TryRead(Data, out _);

        private byte[] ReplayJournal(byte[] Data)
        {
            if (Sb.ValidLogBlocks == 0)
                return Data;
            var Copy = (byte[])Data.Clone();
            JournalReplayed = true;
            long LogStart = Sb.LogStart;
            int LogSize = Sb.LogSize;
            long Pos = LogStart;
            int Remaining = Sb.ValidLogBlocks;
            int Entries = Math.Min(128, BlockSize / 8);
            var Temp = new byte[BlockSize];
            while (Remaining > 0)
            {
                if (!ReadRawBlockInto(Copy, Pos, Temp))
                {
                    Complete = false;
                    break;
                }
                Pos = NextLogPos(Pos, LogStart, LogSize);
                Remaining--;
                for (int I = 0; (I < Entries) && (Remaining > 0); I++)
                {
                    long Dest = AfsFormat.ReadI64(Temp, I * 8, BigEndian);
                    if (Dest == 0)
                        break;
                    if ((Dest < 0) || (Dest >= Sb.NumBlocks))
                    {
                        Complete = false;
                        return Copy;
                    }
                    if (Remaining <= 0)
                        break;
                    if (!ReadRawBlockInto(Copy, Pos, Temp))
                    {
                        Complete = false;
                        return Copy;
                    }
                    Pos = NextLogPos(Pos, LogStart, LogSize);
                    Remaining--;
                    long Off = Dest * BlockSize;
                    if ((Off < 0) || (Off + BlockSize > Copy.Length))
                    {
                        Complete = false;
                        return Copy;
                    }
                    Array.Copy(Temp, 0, Copy, Off, BlockSize);
                }
            }
            return Copy;
        }

        private static long NextLogPos(long Pos, long Start, int Size)
        {
            Pos++;
            if (Pos >= Start + Size)
                Pos = Start;
            return Pos;
        }

        private static bool ReadRawBlockInto(byte[] Data, long Block, byte[] Output)
        {
            long Off = Block * Output.Length;
            if ((Block < 0) || (Off < 0) || (Off + Output.Length > Data.Length))
                return false;
            Array.Copy(Data, Off, Output, 0, Output.Length);
            return true;
        }

        private bool ReadBlock(long Block, out byte[] Output)
        {
            Output = null;
            if ((Block < 0) || (Block >= Sb.NumBlocks))
                return false;
            long Off = Block * BlockSize;
            if ((Off < 0) || (Off + BlockSize > Bytes.Length))
                return false;
            Output = new byte[BlockSize];
            Array.Copy(Bytes, Off, Output, 0, BlockSize);
            return true;
        }

        private bool ReadInode(long Block, out AfsInode Inode, out byte[] Raw)
        {
            Inode = null;
            Raw = null;
            if (!ReadBlock(Block, out Raw))
                return false;
            Inode = AfsInode.Parse(Raw, BlockSize, BigEndian);
            if ((Inode == null) || !Inode.Validate(Sb, Block))
            {
                Inode = null;
                return false;
            }
            return true;
        }

        private long CountBitmapUsedBlocks()
        {
            long Count = 0;
            for (long Block = 0; Block < Sb.NumBlocks; Block++)
                if (BitmapBit(Block))
                    Count++;
            return Count;
        }

        private bool BitmapBit(long Block)
        {
            long BitmapBlock = Sb.BitmapStart + Block / (BlockSize * 8);
            int Bit = (int)(Block % (BlockSize * 8));
            long Off = BitmapBlock * BlockSize;
            if ((Off < 0) || (Off + BlockSize > Bytes.Length))
                throw new InvalidOperationException("AFS bitmap outside image");
            int WordOff = (int)(Off + (Bit / 32) * 4);
            uint Word = AfsFormat.ReadU32(Bytes, WordOff, BigEndian);
            return (Word & (1u << (Bit % 32))) != 0;
        }

        private void LoadRoot()
        {
            long RootBlock = Sb.RunToBlock(Sb.RootDir);
            if (!ReadInode(RootBlock, out var Inode, out byte[] Raw))
            {
                Complete = false;
                return;
            }
            FillNode(Root, Inode, RootBlock, out var Xattrs);
            Root.Xattrs = Xattrs;
            if (!Inode.IsDirectory)
            {
                Complete = false;
                return;
            }
            VisitedDirectories.Add(checked((int)RootBlock));
            LoadDirectory(Root, Inode, RootBlock, 0);
        }

        private void FillNode(Node Node, AfsInode Inode, long InodeBlock,
            out Dictionary<string, byte[]> Xattrs)
        {
            Node.Inode = Inode;
            Node.InodeBlock = InodeBlock;
            Node.DataSize = Inode.Data.Size;
            Node.Mode = (uint)(Inode.Mode & 0xFFF);
            Node.User = (Inode.Uid < 0) ? 0u : (uint)Inode.Uid;
            Node.Group = (Inode.Gid < 0) ? 0u : (uint)Inode.Gid;
            Node.Created = FromMicroseconds(Inode.CreateTime);
            Node.Modified = FromMicroseconds(Inode.ModifiedTime);
            switch (Inode.Mode & AfsFormat.IFmt)
            {
                case AfsFormat.IDir: Node.Type = FilesystemItemType.Directory; break;
                case AfsFormat.IReg: Node.Type = FilesystemItemType.File; break;
                case AfsFormat.ILnk: Node.Type = FilesystemItemType.SymLink; break;
                case AfsFormat.IFifo: Node.Type = FilesystemItemType.Fifo; break;
                case AfsFormat.IChr: Node.Type = FilesystemItemType.Character; break;
                case AfsFormat.IBlk: Node.Type = FilesystemItemType.Block; break;
                case AfsFormat.ISock: Node.Type = FilesystemItemType.Socket; break;
                default: Node.Type = FilesystemItemType.Unknown; break;
            }
            if (!ReadInode(InodeBlock, out _, out byte[] Raw))
            {
                Xattrs = null;
                return;
            }
            LoadAttributes(InodeBlock, Inode, Raw, out Xattrs);
        }

        private void LoadAttributes(long OwnerBlock, AfsInode Inode, byte[] Raw,
            out Dictionary<string, byte[]> Xattrs)
        {
            Xattrs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            int Pos = AfsInode.SmallDataOffset;
            int Guard = 0;
            while (Pos + 8 <= BlockSize)
            {
                uint Type = AfsFormat.ReadU32(Raw, Pos, BigEndian);
                int NameLen = AfsFormat.ReadU16(Raw, Pos + 4, BigEndian);
                int DataLen = AfsFormat.ReadU16(Raw, Pos + 6, BigEndian);
                if (NameLen == 0)
                    break;
                if ((NameLen > 0x10000) || (DataLen > 0x10000) ||
                    (Pos + 8 + NameLen + DataLen > BlockSize) || (++Guard > 4096))
                {
                    Complete = false;
                    break;
                }
                byte[] NameBytes = new byte[NameLen];
                Array.Copy(Raw, Pos + 8, NameBytes, 0, NameLen);
                string Name = AfsFormat.DecodeName(NameBytes);
                byte[] Value = new byte[DataLen];
                Array.Copy(Raw, Pos + 8 + NameLen, Value, 0, DataLen);
                if (Name.Length > 0)
                    Xattrs[Name] = Value;
                Pos += 8 + NameLen + DataLen;
            }

            if ((Inode.AttribDir.Len == 0) || (Inode.AttribDir.Len != 1))
                return;
            long AttrDirBlock = Sb.RunToBlock(Inode.AttribDir);
            if (!ReadInode(AttrDirBlock, out var AttrDirInode, out _) ||
                !AttrDirInode.IsDirectory)
            {
                Complete = false;
                return;
            }
            if (!ReadDirectoryRaw(AttrDirInode, out var Entries))
                return;
            foreach (var Entry in Entries)
            {
                string Name = AfsFormat.DecodeName(Entry.Key);
                if ((Name.Length == 0) || Xattrs.ContainsKey(Name))
                    continue;
                if ((Entry.Value < 0) || (Entry.Value >= Sb.NumBlocks))
                {
                    Complete = false;
                    continue;
                }
                if (!ReadInode(Entry.Value, out var AttrInode, out _))
                {
                    Complete = false;
                    continue;
                }
                if (AttrInode.IsDirectory)
                {
                    Complete = false;
                    continue;
                }
                if (!ReadStreamAll(AttrInode.Data, out byte[] Value))
                {
                    Complete = false;
                    continue;
                }
                Xattrs[Name] = Value;
            }
        }

        private void LoadDirectory(Node Parent, AfsInode DirInode,
            long DirBlock, int Depth)
        {
            if (Depth > 64)
            {
                Complete = false;
                return;
            }
            if (!ReadDirectoryRaw(DirInode, out var Entries))
                return;
            foreach (var Entry in Entries)
            {
                long InodeBlock = Entry.Value;
                if ((InodeBlock < 0) || (InodeBlock >= Sb.NumBlocks))
                {
                    Complete = false;
                    continue;
                }
                string Name = AfsFormat.DecodeName(Entry.Key);
                if ((Name == ".") || (Name == ".."))
                    continue;
                if (Name.Length == 0)
                {
                    Complete = false;
                    continue;
                }
                if ((Name.IndexOf('/') >= 0) || (Name.IndexOf('\0') >= 0))
                {
                    Complete = false;
                    Name = Name.Replace('/', '_').Replace('\0', '_');
                }
                if (Parent.Children.Exists(C => C.Name == Name))
                {
                    Complete = false;
                    continue;
                }
                if (!ReadInode(InodeBlock, out var ChildInode, out byte[] Raw))
                {
                    Complete = false;
                    continue;
                }
                var Child = new Node
                {
                    Name = Name,
                    Path = (Parent.Path.Length == 0) ? Name : Parent.Path + "/" + Name
                };
                FillNode(Child, ChildInode, InodeBlock, out var Xattrs);
                if ((Xattrs != null) && (Xattrs.Count > 0))
                    Child.Xattrs = Xattrs;
                Parent.Children.Add(Child);
                Nodes[Child.Path] = Child;
                if (Child.Type == FilesystemItemType.Directory)
                {
                    if ((InodeBlock <= Int32.MaxValue) &&
                        VisitedDirectories.Add((int)InodeBlock))
                        LoadDirectory(Child, ChildInode, InodeBlock, Depth + 1);
                    else
                        Complete = false;
                }
            }
        }

        private static DateTime FromMicroseconds(long Microseconds)
        {
            if (Microseconds <= 0)
                return DateTime.MinValue;
            long Seconds = Microseconds / 1000000L;
            if ((Seconds <= 0) || (Seconds > 253402300799L))
                return DateTime.MinValue;
            try
            {
                return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    .AddSeconds(Seconds);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private bool ReadDirectoryRaw(AfsInode DirInode,
            out List<KeyValuePair<byte[], long>> Entries)
        {
            Entries = new List<KeyValuePair<byte[], long>>();
            if (DirInode.Data.Size == 0)
                return true;
            if (!ReadStreamRange(DirInode.Data, 0, AfsFormat.BTreeHeaderSize,
                    out byte[] Header))
            {
                Complete = false;
                return false;
            }
            uint Magic = AfsFormat.ReadU32(Header, 0, BigEndian);
            long RootNode = AfsFormat.ReadI64(Header, 4, BigEndian);
            int Depth = AfsFormat.ReadI32(Header, 12, BigEndian);
            long LastNode = AfsFormat.ReadI64(Header, 16, BigEndian);
            if ((Magic != AfsFormat.BTreeMagic) || (Depth < 1) || (Depth > 100) ||
                (RootNode < 0) || (RootNode + DirectoryRecordSize > DirInode.Data.Size) ||
                (LastNode > DirInode.Data.Size))
            {
                Complete = false;
                return false;
            }

            var Visited = new HashSet<long>();
            long Cur = RootNode;
            for (int Level = 0; Level < Depth - 1; Level++)
            {
                if (!Visited.Add(Cur) ||
                    !ReadBTreeNode(DirInode.Data, Cur, out var Internal))
                {
                    Complete = false;
                    return false;
                }
                if ((Internal.Values == null) || (Internal.Values.Count == 0))
                {
                    Complete = false;
                    return false;
                }
                Cur = Internal.Values[0];
            }

            var All = new List<KeyValuePair<byte[], long>>();
            int NodeGuard = 0;
            int MaxNodes = checked((int)Math.Min(1000000L,
                DirInode.Data.Size / DirectoryRecordSize + 2));
            byte[] PreviousKey = null;
            while (true)
            {
                if ((++NodeGuard > MaxNodes) || !Visited.Add(Cur) ||
                    !ReadBTreeNode(DirInode.Data, Cur, out var Leaf))
                {
                    Complete = false;
                    break;
                }
                for (int I = 0; I < Leaf.Keys.Count; I++)
                {
                    byte[] Key = Leaf.Keys[I];
                    if ((PreviousKey != null) &&
                        (AfsBTree.CompareKeys(PreviousKey, Key) >= 0))
                    {
                        Complete = false;
                        PreviousKey = Key;
                        continue;
                    }
                    PreviousKey = Key;
                    All.Add(new KeyValuePair<byte[], long>(Key, Leaf.Values[I]));
                }
                if (Leaf.Right == AfsFormat.NullValue)
                    break;
                Cur = Leaf.Right;
            }
            Entries = All;
            return true;
        }

        private sealed class ParsedNode
        {
            public long Left;
            public long Right;
            public long Overflow;
            public readonly List<byte[]> Keys = new List<byte[]>();
            public readonly List<long> Values = new List<long>();
        }

        private bool ReadBTreeNode(AfsDataStream Stream, long NodeOffset,
            out ParsedNode Node)
        {
            Node = null;
            if (!ReadStreamRange(Stream, NodeOffset, DirectoryRecordSize,
                    out byte[] Buf))
            {
                Complete = false;
                return false;
            }
            var P = new ParsedNode
            {
                Left = AfsFormat.ReadI64(Buf, 0, BigEndian),
                Right = AfsFormat.ReadI64(Buf, 8, BigEndian),
                Overflow = AfsFormat.ReadI64(Buf, 16, BigEndian)
            };
            int KeyCount = AfsFormat.ReadI32(Buf, 24, BigEndian);
            int TotalKeySize = AfsFormat.ReadI32(Buf, 28, BigEndian);
            if ((KeyCount < 0) || (KeyCount > 1000) ||
                (TotalKeySize < 0) || (TotalKeySize > DirectoryRecordSize))
            {
                Complete = false;
                return false;
            }
            int IndexOff = (AfsFormat.BTreeHeaderSize + TotalKeySize + 3) & ~3;
            if (IndexOff + KeyCount * 2 + KeyCount * 8 > DirectoryRecordSize)
            {
                Complete = false;
                return false;
            }
            int Prev = 0;
            for (int I = 0; I < KeyCount; I++)
            {
                int End = AfsFormat.ReadU16(Buf, IndexOff + I * 2, BigEndian);
                if ((End <= Prev) || (End > TotalKeySize))
                {
                    Complete = false;
                    return false;
                }
                int KeyLen = End - Prev;
                if ((KeyLen <= 0) || (KeyLen > MaxKeySize))
                {
                    Complete = false;
                    return false;
                }
                byte[] Key = new byte[KeyLen];
                Array.Copy(Buf, AfsFormat.BTreeHeaderSize + Prev, Key, 0, KeyLen);
                P.Keys.Add(Key);
                Prev = End;
            }
            int ValueOff = IndexOff + KeyCount * 2;
            for (int I = 0; I < KeyCount; I++)
                P.Values.Add(AfsFormat.ReadI64(Buf, ValueOff + I * 8, BigEndian));
            Node = P;
            return true;
        }

        private bool ReadStreamRange(AfsDataStream Stream, long Offset,
            int Length, out byte[] Result)
        {
            Result = null;
            if ((Offset < 0) || (Length < 0) || (Offset + Length > Stream.Size))
                return false;
            if (Length == 0)
            {
                Result = Array.Empty<byte>();
                return true;
            }
            Result = new byte[Length];
            long Pos = Offset;
            int Done = 0;
            while (Done < Length)
            {
                long BlockIndex = Pos / BlockSize;
                int InBlock = (int)(Pos % BlockSize);
                int Chunk = Math.Min(Length - Done, BlockSize - InBlock);
                if (!TryMapBlock(Stream, BlockIndex, out long BlockNum))
                {
                    Result = null;
                    return false;
                }
                long DataOff = BlockNum * BlockSize + InBlock;
                if ((DataOff < 0) || (DataOff + Chunk > Bytes.Length))
                {
                    Result = null;
                    return false;
                }
                Array.Copy(Bytes, (int)DataOff, Result, Done, Chunk);
                Pos += Chunk;
                Done += Chunk;
            }
            return true;
        }

        private bool ReadStreamAll(AfsDataStream Stream, out byte[] Result)
        {
            Result = null;
            if ((Stream.Size < 0) || (Stream.Size > Int32.MaxValue))
                return false;
            if (Stream.Size == 0)
            {
                Result = Array.Empty<byte>();
                return true;
            }
            return ReadStreamRange(Stream, 0, (int)Stream.Size, out Result);
        }

        private bool TryMapBlock(AfsDataStream Stream, long BlockIndex,
            out long BlockNum)
        {
            BlockNum = -1;
            if (BlockIndex < 0)
                return false;
            if (BlockIndex < Stream.MaxDirectRange)
            {
                long Cursor = 0;
                for (int I = 0; I < AfsDataStream.DirectCount; I++)
                {
                    var Run = Stream.Direct[I];
                    int Len = (Run == null) ? 0 : Run.Len;
                    if (Len <= 0)
                        continue;
                    if (BlockIndex < Cursor + Len)
                    {
                        long B = Sb.RunToBlock(Run) + (BlockIndex - Cursor);
                        if ((B >= 0) && (B < Sb.NumBlocks))
                        {
                            BlockNum = B;
                            return true;
                        }
                        return false;
                    }
                    Cursor += Len;
                }
                return false;
            }
            if (BlockIndex < Stream.MaxIndirectRange)
            {
                long Cursor = Stream.MaxDirectRange;
                int RunsPerBlock = BlockSize / 8;
                long PtrBase = Sb.RunToBlock(Stream.Indirect);
                if ((Stream.Indirect.Len <= 0) || (PtrBase < 0))
                    return false;
                for (int I = 0; I < Stream.Indirect.Len; I++)
                {
                    if (!ReadBlock(PtrBase + I, out byte[] PtrBlock))
                        return false;
                    for (int J = 0; J < RunsPerBlock; J++)
                    {
                        var Run = AfsFormat.ReadRun(PtrBlock, J * 8, BigEndian);
                        if (Run.Len <= 0)
                            break;
                        if (BlockIndex < Cursor + Run.Len)
                        {
                            long B = Sb.RunToBlock(Run) + (BlockIndex - Cursor);
                            if ((B >= 0) && (B < Sb.NumBlocks))
                            {
                                BlockNum = B;
                                return true;
                            }
                            return false;
                        }
                        Cursor += Run.Len;
                    }
                }
                return false;
            }
            if (BlockIndex < Stream.MaxDoubleIndirectRange)
            {
                long CurPos = BlockIndex - Stream.MaxIndirectRange;
                if (CurPos < 0)
                    return false;
                int PtrsPerBlock = BlockSize / 8;
                int DPtrSize = AfsFormat.BlocksPerDiRun;
                int DBlkSize = DPtrSize * PtrsPerBlock;
                int IDPtrSize = DPtrSize * PtrsPerBlock * DPtrSize;
                int IDBlkSize = DPtrSize * PtrsPerBlock * DPtrSize * PtrsPerBlock;
                int Off = (int)(CurPos % DPtrSize);
                int DPtr = (int)((CurPos / DPtrSize) % PtrsPerBlock);
                int DBlk = (int)((CurPos / DBlkSize) % DPtrSize);
                int IDPtr = (int)((CurPos / IDPtrSize) % PtrsPerBlock);
                int IDBlk = (int)(CurPos / IDBlkSize);
                if ((IDBlk < 0) || (IDBlk >= Stream.DoubleIndirect.Len))
                    return false;
                long FirstPtrBlock = Sb.RunToBlock(Stream.DoubleIndirect) + IDBlk;
                if (!ReadBlock(FirstPtrBlock, out byte[] FirstPtrs))
                    return false;
                var Level1Run = AfsFormat.ReadRun(FirstPtrs, IDPtr * 8, BigEndian);
                if ((Level1Run.Len <= 0) || (DBlk >= Level1Run.Len))
                    return false;
                long SecondPtrBlock = Sb.RunToBlock(Level1Run) + DBlk;
                if (!ReadBlock(SecondPtrBlock, out byte[] SecondPtrs))
                    return false;
                var DataRun = AfsFormat.ReadRun(SecondPtrs, DPtr * 8, BigEndian);
                if ((DataRun.Len <= Off) || (DataRun.Len <= 0))
                    return false;
                long B = Sb.RunToBlock(DataRun) + Off;
                if ((B < 0) || (B >= Sb.NumBlocks))
                    return false;
                BlockNum = B;
                return true;
            }
            return false;
        }

        private Node Find(string Path)
        {
            string Key = Normalize(Path);
            return Nodes.TryGetValue(Key, out var Node) ? Node : null;
        }

        private static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.File))
                return null;
            if (!ReadStreamAll(Node.Inode.Data, out byte[] Result))
            {
                Complete = false;
                return null;
            }
            return Result;
        }

        public string ReadLink(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.SymLink))
                return null;
            if (!ReadStreamAll(Node.Inode.Data, out byte[] Result))
            {
                Complete = false;
                return null;
            }
            return AfsFormat.DecodeUnixName(Result, 0, Result.Length);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) ||
                ((Node.Type != FilesystemItemType.Character) &&
                 (Node.Type != FilesystemItemType.Block)))
                return null;
            return new DeviceInfo(0, 0);
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || !Node.IsDirectory)
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(Node.Children.Count);
            foreach (var Child in Node.Children)
            {
                uint Size = 0;
                if (!Child.IsDirectory)
                    Size = (uint)Math.Min(Math.Max(Child.DataSize, 0), UInt32.MaxValue);
                var Entry = new FilesystemEntry(Child.Type, Child.Path,
                    Child.User, Child.Group, Child.Mode, Size)
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    InodeId = (ulong)Child.InodeBlock,
                    LinkCount = 1
                };
                if ((Child.Xattrs != null) && (Child.Xattrs.Count > 0))
                    Entry.Xattrs = new Dictionary<string, byte[]>(Child.Xattrs,
                        StringComparer.Ordinal);
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root.User;
            Group = Root.Group;
            Mode = Root.Mode;
            return true;
        }

        public Dictionary<string, byte[]> GetRootXattrs()
        {
            if ((Root.Xattrs == null) || (Root.Xattrs.Count == 0))
                return null;
            return new Dictionary<string, byte[]>(Root.Xattrs,
                StringComparer.Ordinal);
        }

        public string GetDirectoryIdentity(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || !Node.IsDirectory)
                return null;
            return "afs:" + Node.InodeBlock;
        }
    }
}
