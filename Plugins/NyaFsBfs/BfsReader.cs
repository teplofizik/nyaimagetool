using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace NyaFsBfs
{
    /// <summary>
    /// Be File System (BeOS / Haiku BFS) reader. Little-endian BFS volumes with
    /// 1/2/4/8 KiB blocks are supported. Directories are B+tree streams, files use
    /// the 12 direct + indirect + double-indirect data stream layout, short
    /// symlinks live inside the inode and attributes are read from the inode
    /// small_data area and from external attribute inodes.
    /// </summary>
    public sealed class BfsReader : IFilesystemReader, IRootFsInfo, IRootXattrs,
        IDirectoryIdentity, IReadCompleteness
    {
        private const int SuperBlockOffset = 512;
        private const uint Magic1 = 0x42465331;      // 'BFS1'
        private const uint Magic2 = 0xDD121031;
        private const uint Magic3 = 0x15B6830E;
        private const uint ByteOrderLittle = 0x42494745; // 'BIGE'
        private const uint InodeMagic = 0x3BBE0AD9;
        private const uint TreeMagic = 0x69F6C2E8;

        private const uint InodeInUse = 0x00000001;
        private const uint InodeDeleted = 0x00000010;
        private const uint InodeLongSymlink = 0x00000040;

        private const uint ExtAttrDir = 0x08000000;
        private const uint ExtAttr = 0x10000000;
        private const uint ExtIndexDir = 0x20000000;
        private const uint ExtMask = ExtAttrDir | ExtAttr | ExtIndexDir;

        private const uint IfFifo = 0x1000;
        private const uint IfChr = 0x2000;
        private const uint IfDir = 0x4000;
        private const uint IfBlk = 0x6000;
        private const uint IfReg = 0x8000;
        private const uint IfLnk = 0xA000;
        private const uint IfSock = 0xC000;
        private const uint IfMask = 0xF000;

        private const int InodeFixedSize = 232;
        private const int ShortSymlinkSize = 144;
        private const int TreeNodeHeader = 28;
        private const int TreeHeaderSize = 40;
        private const long TreeNull = -1;

        private readonly byte[] Data;

        public uint BlockSize { get; }
        public uint BlockShift { get; }
        public uint InodeSize { get; }
        public uint AgShift { get; }
        public int BlocksPerAg { get; }
        public int NumAgs { get; }
        public long NumBlocks { get; }
        public long UsedBlocks { get; }
        public long LogStart { get; }
        public long LogEnd { get; }
        public string Label { get; }
        public long VolumeBytes => NumBlocks * BlockSize;
        public bool IsComplete { get; private set; } = true;
        public bool JournalPresent { get; private set; }
        public bool JournalDirty { get; private set; }
        public bool JournalReplayed { get; private set; }
        public int JournalReplayedBlocks { get; private set; }
        public string JournalError { get; private set; }

        private readonly BlockRun LogRun;
        private readonly BlockRun RootRun;
        private readonly BlockRun IndicesRun;
        private readonly long RootInodeId;

        private sealed class InodeInfo
        {
            public long Block;
            public uint Magic;
            public BlockRun InodeNum;
            public uint Uid;
            public uint Gid;
            public uint Mode;
            public uint Flags;
            public long CreateTime;
            public long ModifyTime;
            public long StatusChangeTime;
            public BlockRun Parent;
            public BlockRun Attributes;
            public uint Type;
            public int InodeSize;
            public uint Etc;
            public long DataSize;
            public byte[] Raw;
        }

        private sealed class DirListing
        {
            public readonly List<KeyValuePair<string, long>> Entries = new List<KeyValuePair<string, long>>();
            public readonly Dictionary<string, long> ByName = new Dictionary<string, long>(StringComparer.Ordinal);
        }

        private readonly Dictionary<long, InodeInfo> InodeCache = new Dictionary<long, InodeInfo>();
        private readonly Dictionary<long, DirListing> DirCache = new Dictionary<long, DirListing>();
        private readonly Dictionary<string, long> PathCache = new Dictionary<string, long>(StringComparer.Ordinal);

        public BfsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsBfs(this.Data))
                throw new InvalidOperationException("Not a BFS filesystem");

            var Replay = BfsJournalReplay.TryReplay(this.Data);
            JournalPresent = Replay.Present;
            JournalDirty = Replay.Dirty;
            JournalReplayed = Replay.Replayed;
            JournalReplayedBlocks = Replay.ReplayedBlocks;
            JournalError = Replay.Error;
            if (Replay.Error != null)
                IsComplete = false;
            if (Replay.Replayed && (Replay.Image != null))
                this.Data = Replay.Image;

            int sb = SuperBlockOffset;
            BlockSize = BinaryPrimitives.ReadUInt32LittleEndian(this.Data.AsSpan(sb + 0x28));
            BlockShift = BinaryPrimitives.ReadUInt32LittleEndian(this.Data.AsSpan(sb + 0x2C));
            NumBlocks = BinaryPrimitives.ReadInt64LittleEndian(this.Data.AsSpan(sb + 0x30));
            UsedBlocks = BinaryPrimitives.ReadInt64LittleEndian(this.Data.AsSpan(sb + 0x38));
            InodeSize = (uint)BinaryPrimitives.ReadInt32LittleEndian(this.Data.AsSpan(sb + 0x40));
            BlocksPerAg = BinaryPrimitives.ReadInt32LittleEndian(this.Data.AsSpan(sb + 0x48));
            AgShift = (uint)BinaryPrimitives.ReadInt32LittleEndian(this.Data.AsSpan(sb + 0x4C));
            NumAgs = BinaryPrimitives.ReadInt32LittleEndian(this.Data.AsSpan(sb + 0x50));
            LogRun = ReadRun(sb + 0x58);
            LogStart = BinaryPrimitives.ReadInt64LittleEndian(this.Data.AsSpan(sb + 0x60));
            LogEnd = BinaryPrimitives.ReadInt64LittleEndian(this.Data.AsSpan(sb + 0x68));
            RootRun = ReadRun(sb + 0x74);
            IndicesRun = ReadRun(sb + 0x7C);
            Label = ReadCString(this.Data, sb, 32);

            if ((long)BlockSize * NumBlocks > (long)this.Data.Length)
                throw new InvalidOperationException("BFS image is smaller than the volume size");

            RootInodeId = ToBlock(RootRun);
            var Root = GetInode(RootInodeId);
            if (Root == null)
                throw new InvalidOperationException("BFS root inode is invalid");

            PathCache[""] = RootInodeId;
        }

        public static bool IsBfs(byte[] Data)
        {
            if (!IsBfsHeader(Data))
                return false;

            int sb = SuperBlockOffset;
            uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sb + 0x28));
            long numBlocks = BinaryPrimitives.ReadInt64LittleEndian(Data.AsSpan(sb + 0x30));
            return (long)blockSize * numBlocks <= (long)Data.Length;
        }

        public static bool IsBfsHeader(byte[] Data)
        {
            if ((Data == null) || (Data.Length < SuperBlockOffset + 0x84))
                return false;

            int sb = SuperBlockOffset;
            if (BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sb + 0x20)) != Magic1)
                return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sb + 0x24)) != ByteOrderLittle)
                return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sb + 0x44)) != Magic2)
                return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sb + 0x70)) != Magic3)
                return false;

            uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sb + 0x28));
            uint blockShift = BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(sb + 0x2C));
            int inodeSize = BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(sb + 0x40));
            int blocksPerAg = BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(sb + 0x48));
            int agShift = BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(sb + 0x4C));
            int numAgs = BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(sb + 0x50));
            long numBlocks = BinaryPrimitives.ReadInt64LittleEndian(Data.AsSpan(sb + 0x30));

            if ((blockSize != 1024) && (blockSize != 2048) && (blockSize != 4096) && (blockSize != 8192))
                return false;
            if (inodeSize != (int)blockSize)
                return false;
            if ((blockShift < 10) || (blockShift > 13) || ((1u << (int)blockShift) != blockSize))
                return false;
            if ((agShift < 1) || (agShift > 16) || (blocksPerAg < 1) || (numAgs < 1))
                return false;
            if (numBlocks < 10)
                return false;
            if (numAgs != (int)((numBlocks + (1L << agShift) - 1) >> agShift))
                return false;
            if ((long)blockSize * numBlocks < 0)
                return false;

            return true;
        }

        private struct BlockRun
        {
            public int Ag;
            public ushort Start;
            public ushort Length;

            public bool IsZero => (Ag == 0) && (Start == 0) && (Length == 0);
            public long ToBlock(uint AgShift) => ((long)Ag << (int)AgShift) | Start;
        }

        private static string ReadCString(byte[] Buffer, int Offset, int MaxLength)
        {
            int Length = 0;
            while ((Length < MaxLength) && (Offset + Length < Buffer.Length) && (Buffer[Offset + Length] != 0))
                Length++;
            return Encoding.UTF8.GetString(Buffer, Offset, Length);
        }

        private BlockRun ReadRun(int Offset)
        {
            return new BlockRun
            {
                Ag = BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(Offset)),
                Start = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(Offset + 4)),
                Length = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(Offset + 6))
            };
        }

        private static BlockRun ReadRun(byte[] Buffer, int Offset)
        {
            return new BlockRun
            {
                Ag = BinaryPrimitives.ReadInt32LittleEndian(Buffer.AsSpan(Offset)),
                Start = BinaryPrimitives.ReadUInt16LittleEndian(Buffer.AsSpan(Offset + 4)),
                Length = BinaryPrimitives.ReadUInt16LittleEndian(Buffer.AsSpan(Offset + 6))
            };
        }

        private long ToBlock(BlockRun Run)
        {
            if (Run.Ag < 0)
                return -1;
            return ((long)Run.Ag << (int)AgShift) | Run.Start;
        }

        private bool TryResolveRun(BlockRun Run, out long Block, out long Blocks)
        {
            Block = -1;
            Blocks = 0;
            if (Run.IsZero || (Run.Length == 0) || (Run.Ag < 0) || (Run.Ag >= NumAgs))
                return false;

            long GroupBlocks = 1L << (int)AgShift;
            if ((Run.Start >= GroupBlocks) || ((long)Run.Start + Run.Length > GroupBlocks))
                return false;

            Block = ToBlock(Run);
            Blocks = Run.Length;
            if ((Block < 0) || (Block + Blocks > NumBlocks))
                return false;

            return true;
        }

        private byte[] ReadBlockBytes(long Block)
        {
            if ((Block < 0) || (Block >= NumBlocks))
                return null;

            long Offset = Block * BlockSize;
            if ((Offset + BlockSize) > Data.Length)
                return null;

            var Result = new byte[BlockSize];
            Buffer.BlockCopy(Data, (int)Offset, Result, 0, (int)BlockSize);
            return Result;
        }

        private InodeInfo GetInode(long Block)
        {
            if (InodeCache.TryGetValue(Block, out InodeInfo Cached))
                return Cached;

            byte[] Raw = ReadBlockBytes(Block);
            if (Raw == null)
                return null;

            uint Magic = BinaryPrimitives.ReadUInt32LittleEndian(Raw.AsSpan(0));
            if (Magic != InodeMagic)
                return null;

            var Inode = new InodeInfo
            {
                Block = Block,
                Magic = Magic,
                InodeNum = ReadRun(Raw, 4),
                Uid = BinaryPrimitives.ReadUInt32LittleEndian(Raw.AsSpan(12)),
                Gid = BinaryPrimitives.ReadUInt32LittleEndian(Raw.AsSpan(16)),
                Mode = BinaryPrimitives.ReadUInt32LittleEndian(Raw.AsSpan(20)),
                Flags = BinaryPrimitives.ReadUInt32LittleEndian(Raw.AsSpan(24)),
                CreateTime = BinaryPrimitives.ReadInt64LittleEndian(Raw.AsSpan(28)),
                ModifyTime = BinaryPrimitives.ReadInt64LittleEndian(Raw.AsSpan(36)),
                Parent = ReadRun(Raw, 44),
                Attributes = ReadRun(Raw, 52),
                Type = BinaryPrimitives.ReadUInt32LittleEndian(Raw.AsSpan(60)),
                InodeSize = BinaryPrimitives.ReadInt32LittleEndian(Raw.AsSpan(64)),
                Etc = BinaryPrimitives.ReadUInt32LittleEndian(Raw.AsSpan(68)),
                StatusChangeTime = BinaryPrimitives.ReadInt64LittleEndian(Raw.AsSpan(216)),
                Raw = Raw
            };

            if ((Inode.Flags & InodeInUse) == 0)
                return null;
            if ((Inode.Flags & InodeDeleted) != 0)
                return null;
            if ((Inode.InodeSize != (int)BlockSize) || (Raw.Length < InodeFixedSize))
                return null;
            if (ToBlock(Inode.InodeNum) != Block)
                return null;

            Inode.DataSize = BinaryPrimitives.ReadInt64LittleEndian(Raw.AsSpan(72 + 136));
            InodeCache[Block] = Inode;
            return Inode;
        }

        private static bool IsRegularDirectory(InodeInfo Inode)
        {
            return (((Inode.Mode & IfMask) == IfDir) && ((Inode.Mode & ExtMask) == 0));
        }

        private static bool IsAttributeDirectory(InodeInfo Inode)
        {
            return ((Inode.Mode & ExtMask) == ExtAttrDir);
        }

        private static bool IsDirectoryLike(InodeInfo Inode)
        {
            return ((Inode.Mode & IfMask) == IfDir);
        }

        private static FilesystemItemType MapType(uint Mode)
        {
            switch (Mode & IfMask)
            {
                case IfReg: return FilesystemItemType.File;
                case IfDir: return FilesystemItemType.Directory;
                case IfLnk: return FilesystemItemType.SymLink;
                case IfChr: return FilesystemItemType.Character;
                case IfBlk: return FilesystemItemType.Block;
                case IfFifo: return FilesystemItemType.Fifo;
                case IfSock: return FilesystemItemType.Socket;
                default: return FilesystemItemType.Unknown;
            }
        }

        private byte[] ReadDataStream(InodeInfo Inode)
        {
            byte[] Raw = Inode.Raw;
            int DS = 72;
            long Size64 = BinaryPrimitives.ReadInt64LittleEndian(Raw.AsSpan(DS + 136));
            if (Size64 <= 0)
                return Array.Empty<byte>();

            if (Size64 > int.MaxValue - 64)
                throw new InvalidOperationException("BFS file is too large for an in-memory byte[]");
            int Size = (int)Size64;

            long MaxDirect = BinaryPrimitives.ReadInt64LittleEndian(Raw.AsSpan(DS + 96));
            BlockRun Indirect = ReadRun(Raw, DS + 104);
            long MaxIndirect = BinaryPrimitives.ReadInt64LittleEndian(Raw.AsSpan(DS + 112));
            BlockRun DoubleIndirect = ReadRun(Raw, DS + 120);
            long MaxDouble = BinaryPrimitives.ReadInt64LittleEndian(Raw.AsSpan(DS + 128));

            var Output = new byte[Size];
            int Position = 0;
            bool Failed = false;

            void AppendRun(BlockRun Run)
            {
                if (Position >= Size)
                    return;

                if (!TryResolveRun(Run, out long Block, out long Blocks))
                {
                    Failed = true;
                    return;
                }

                long Bytes = Blocks * BlockSize;
                int Take = (int)Math.Min(Bytes, Size - Position);
                long Offset = Block * BlockSize;
                if ((Offset < 0) || (Offset + Take > Data.Length))
                {
                    Failed = true;
                    return;
                }

                Buffer.BlockCopy(Data, (int)Offset, Output, Position, Take);
                Position += Take;
            }

            // direct block range
            for (int I = 0; I < 12 && Position < Size; I++)
            {
                BlockRun Run = ReadRun(Raw, DS + I * 8);
                if (Run.IsZero)
                    break;
                AppendRun(Run);
            }

            int RunsPerBlock = (int)(BlockSize / 8);

            // indirect block range
            if ((Position < Size) && (MaxIndirect > 0) && !Indirect.IsZero)
            {
                if (TryResolveRun(Indirect, out long IndirectBlock, out long IndirectBlocks))
                {
                    var PointerBlock = new byte[BlockSize];
                    for (long BlockIdx = 0; (BlockIdx < IndirectBlocks) && (Position < Size); BlockIdx++)
                    {
                        long Offset = (IndirectBlock + BlockIdx) * BlockSize;
                        if ((Offset < 0) || (Offset + BlockSize > Data.Length))
                        {
                            Failed = true;
                            break;
                        }

                        Buffer.BlockCopy(Data, (int)Offset, PointerBlock, 0, (int)BlockSize);
                        for (int I = 0; I < RunsPerBlock && Position < Size; I++)
                        {
                            BlockRun Run = ReadRun(PointerBlock, I * 8);
                            if (Run.IsZero)
                                break;
                            AppendRun(Run);
                        }
                    }
                }
                else
                    Failed = true;
            }

            // double indirect block range
            if ((Position < Size) && (MaxDouble > 0) && !DoubleIndirect.IsZero)
            {
                int BaseLength = DoubleIndirect.Length;
                if ((BaseLength <= 0) || !TryResolveRun(DoubleIndirect, out long DoubleBlock, out long DoubleBlocks))
                    Failed = true;
                else
                {
                    var ArrayBlock = new byte[BlockSize];
                    bool StopAll = false;
                    for (long TopIdx = 0; (TopIdx < DoubleBlocks) && (Position < Size) && !StopAll; TopIdx++)
                    {
                        long TopOffset = (DoubleBlock + TopIdx) * BlockSize;
                        if ((TopOffset < 0) || (TopOffset + BlockSize > Data.Length))
                        {
                            Failed = true;
                            break;
                        }

                        Buffer.BlockCopy(Data, (int)TopOffset, ArrayBlock, 0, (int)BlockSize);
                        for (int TopEntry = 0; (TopEntry < RunsPerBlock) && (Position < Size) && !StopAll; TopEntry++)
                        {
                            BlockRun SubArray = ReadRun(ArrayBlock, TopEntry * 8);
                            if (SubArray.IsZero)
                            {
                                StopAll = true;
                                break;
                            }

                            if (!TryResolveRun(SubArray, out long SubBlock, out long SubBlocks))
                            {
                                Failed = true;
                                StopAll = true;
                                break;
                            }

                            for (long SubIdx = 0; (SubIdx < SubBlocks) && (Position < Size) && !StopAll; SubIdx++)
                            {
                                long SubOffset = (SubBlock + SubIdx) * BlockSize;
                                if ((SubOffset < 0) || (SubOffset + BlockSize > Data.Length))
                                {
                                    Failed = true;
                                    StopAll = true;
                                    break;
                                }

                                var SubPointerBlock = new byte[BlockSize];
                                Buffer.BlockCopy(Data, (int)SubOffset, SubPointerBlock, 0, (int)BlockSize);
                                for (int Entry = 0; (Entry < RunsPerBlock) && (Position < Size); Entry++)
                                {
                                    BlockRun Run = ReadRun(SubPointerBlock, Entry * 8);
                                    if (Run.IsZero)
                                    {
                                        StopAll = true;
                                        break;
                                    }

                                    // Haiku's Inode::FindBlockRun expects double-indirect
                                    // data runs to span BaseLength blocks. Be tolerant of
                                    // preallocated runs that are longer and read only one
                                    // base-sized chunk per entry.
                                    if ((Run.Length % BaseLength) == 0)
                                    {
                                        for (int Chunk = 0; (Chunk < Run.Length) && (Position < Size); Chunk += BaseLength)
                                        {
                                            var Part = new BlockRun
                                            {
                                                Ag = Run.Ag,
                                                Start = (ushort)(Run.Start + Chunk),
                                                Length = (ushort)BaseLength
                                            };
                                            AppendRun(Part);
                                        }
                                    }
                                    else
                                        AppendRun(Run);
                                }
                            }
                        }
                    }
                }
            }

            if (Position < Size)
            {
                Failed = true;
                // Leave the remaining tail zeroed.
            }

            if (Failed)
                IsComplete = false;

            return Output;
        }

        private sealed class TreeEntry
        {
            public byte[] Key;
            public long Value;
        }

        private List<TreeEntry> ReadTree(byte[] TreeData)
        {
            var Result = new List<TreeEntry>();
            if ((TreeData == null) || (TreeData.Length < TreeHeaderSize))
            {
                IsComplete = false;
                return Result;
            }

            uint Magic = BinaryPrimitives.ReadUInt32LittleEndian(TreeData.AsSpan(0));
            uint NodeSize = BinaryPrimitives.ReadUInt32LittleEndian(TreeData.AsSpan(4));
            uint MaxLevels = BinaryPrimitives.ReadUInt32LittleEndian(TreeData.AsSpan(8));
            uint DataType = BinaryPrimitives.ReadUInt32LittleEndian(TreeData.AsSpan(12));
            long Root = BinaryPrimitives.ReadInt64LittleEndian(TreeData.AsSpan(16));
            long MaxSize = BinaryPrimitives.ReadInt64LittleEndian(TreeData.AsSpan(32));

            if ((Magic != TreeMagic) || (NodeSize < 64) || (NodeSize > 65536) ||
                ((NodeSize & (NodeSize - 1)) != 0) || (Root < 0) ||
                ((Root % NodeSize) != 0) || (Root + NodeSize > TreeData.Length) ||
                (DataType > 6) || (MaxLevels == 0) || (MaxLevels > 64))
            {
                IsComplete = false;
                return Result;
            }

            if ((MaxSize > TreeData.Length) || (MaxSize < NodeSize * 2))
                IsComplete = false;

            var Visited = new HashSet<long>();
            var Stack = new Stack<(long Offset, int Level)>();
            Stack.Push((Root, 0));

            while (Stack.Count > 0)
            {
                var (Offset, Level) = Stack.Pop();
                if ((Offset < 0) || (Offset + NodeSize > TreeData.Length))
                {
                    IsComplete = false;
                    continue;
                }
                if ((Level > MaxLevels + 4) || (Level > 40) || !Visited.Add(Offset))
                {
                    IsComplete = false;
                    continue;
                }

                int BaseOffset = (int)Offset;
                long Overflow = BinaryPrimitives.ReadInt64LittleEndian(TreeData.AsSpan(BaseOffset + 16));
                int KeyCount = BinaryPrimitives.ReadUInt16LittleEndian(TreeData.AsSpan(BaseOffset + 24));
                int AllKeyLength = BinaryPrimitives.ReadUInt16LittleEndian(TreeData.AsSpan(BaseOffset + 26));

                if ((AllKeyLength > NodeSize) || (KeyCount > (NodeSize - TreeNodeHeader) / 10))
                {
                    IsComplete = false;
                    continue;
                }

                int KeyLengthsOffset = (TreeNodeHeader + AllKeyLength + 7) & ~7;
                int ValuesOffset = KeyLengthsOffset + KeyCount * 2;
                if ((ValuesOffset + KeyCount * 8) > NodeSize)
                {
                    IsComplete = false;
                    continue;
                }

                var Keys = new List<byte[]>(KeyCount);
                var Values = new long[KeyCount];
                int KeyCursor = TreeNodeHeader;
                int PreviousEnd = 0;
                bool Bad = false;
                for (int I = 0; I < KeyCount; I++)
                {
                    int KeyEnd = BinaryPrimitives.ReadUInt16LittleEndian(TreeData.AsSpan(BaseOffset + KeyLengthsOffset + I * 2));
                    if ((KeyEnd < PreviousEnd) || (KeyEnd > AllKeyLength))
                    {
                        Bad = true;
                        break;
                    }
                    int KeyLen = KeyEnd - PreviousEnd;
                    var Key = new byte[KeyLen];
                    if (KeyLen > 0)
                        Buffer.BlockCopy(TreeData, BaseOffset + KeyCursor, Key, 0, KeyLen);
                    Keys.Add(Key);
                    KeyCursor += KeyLen;
                    PreviousEnd = KeyEnd;
                    Values[I] = BinaryPrimitives.ReadInt64LittleEndian(
                        TreeData.AsSpan(BaseOffset + ValuesOffset + I * 8));
                }
                if (Bad)
                {
                    IsComplete = false;
                    continue;
                }

                bool IsLeaf = Overflow == TreeNull;
                if (IsLeaf)
                {
                    for (int I = 0; I < KeyCount; I++)
                    {
                        Result.Add(new TreeEntry { Key = Keys[I], Value = Values[I] });
                    }
                }
                else
                {
                    // BFS internal nodes hold values[0..n-1] pointing to the children
                    // bounded by keys[i] (maximum key of that child) and the rightmost
                    // child in overflow_link. Push in reverse so the traversal is ordered.
                    if (Overflow >= 0)
                        Stack.Push((Overflow, Level + 1));
                    else
                        IsComplete = false;

                    for (int I = KeyCount - 1; I >= 0; I--)
                    {
                        if (Values[I] >= 0)
                            Stack.Push((Values[I], Level + 1));
                        else
                            IsComplete = false;
                    }
                }
            }

            return Result;
        }

        private static string NormalizePath(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/"))
                return "";
            var Builder = new StringBuilder();
            foreach (var Part in Path.Split('/'))
            {
                if ((Part.Length == 0) || (Part == "."))
                    continue;
                if (Part == "..")
                {
                    // Do not let readers escape the volume root.
                    return null;
                }
                if (Builder.Length > 0)
                    Builder.Append('/');
                Builder.Append(Part);
            }
            return Builder.ToString();
        }

        private long Resolve(string Path)
        {
            string Normalized = NormalizePath(Path);
            if (Normalized == null)
                return -1;
            if (PathCache.TryGetValue(Normalized, out long Cached))
                return Cached;

            long Current = RootInodeId;
            var Parts = Normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string Walked = "";
            foreach (var Part in Parts)
            {
                var Inode = GetInode(Current);
                if ((Inode == null) || !IsRegularDirectory(Inode))
                    return -1;

                DirListing Listing = GetDirListing(Inode);
                if ((Listing == null) || !Listing.ByName.TryGetValue(Part, out long Next))
                    return -1;

                Walked = (Walked.Length == 0) ? Part : Walked + "/" + Part;
                Current = Next;
                PathCache[Walked] = Current;
            }
            return Current;
        }

        private DirListing GetDirListing(InodeInfo Inode)
        {
            if (DirCache.TryGetValue(Inode.Block, out DirListing Cached))
                return Cached;

            var Listing = new DirListing();
            byte[] TreeData = ReadDataStream(Inode);
            List<TreeEntry> Entries = ReadTree(TreeData);
            foreach (var Entry in Entries)
            {
                if ((Entry.Key == null) || (Entry.Key.Length == 0))
                    continue;
                string Name = Encoding.UTF8.GetString(Entry.Key);
                if ((Name == ".") || (Name == ".."))
                    continue;
                if (Entry.Value <= 0)
                    continue;
                if (!Listing.ByName.ContainsKey(Name))
                {
                    Listing.ByName[Name] = Entry.Value;
                    Listing.Entries.Add(new KeyValuePair<string, long>(Name, Entry.Value));
                }
            }
            DirCache[Inode.Block] = Listing;
            return Listing;
        }

        private Dictionary<string, byte[]> ReadXattrs(InodeInfo Inode)
        {
            var Result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            byte[] Raw = Inode.Raw;
            int Limit = Math.Min(Inode.InodeSize, Raw.Length);

            // small_data entries are a packed list terminated by a zero name_size
            int Pos = InodeFixedSize;
            while (Pos + 8 <= Limit)
            {
                uint Type = BinaryPrimitives.ReadUInt32LittleEndian(Raw.AsSpan(Pos));
                int NameSize = BinaryPrimitives.ReadUInt16LittleEndian(Raw.AsSpan(Pos + 4));
                int DataSize = BinaryPrimitives.ReadUInt16LittleEndian(Raw.AsSpan(Pos + 6));
                if ((NameSize == 0) || (Pos > Limit - 8))
                    break;
                long EntryEnd = (long)Pos + 8 + NameSize + 3 + DataSize + 1;
                if (EntryEnd > Limit)
                    break;

                byte[] NameBytes = new byte[NameSize];
                Buffer.BlockCopy(Raw, Pos + 8, NameBytes, 0, NameSize);
                int NameLen = NameSize;
                while ((NameLen > 0) && (NameBytes[NameLen - 1] == 0))
                    NameLen--;
                if ((NameLen > 0) && !((NameLen == 1) && (NameBytes[0] == 0x13) &&
                    (Type == 0x43535452)))
                {
                    string Name = Encoding.UTF8.GetString(NameBytes, 0, NameLen);
                    var Value = new byte[DataSize];
                    if (DataSize > 0)
                        Buffer.BlockCopy(Raw, Pos + 8 + NameSize + 3, Value, 0, DataSize);
                    if (!Result.ContainsKey(Name))
                        Result[Name] = Value;
                }

                Pos = (int)EntryEnd;
            }

            // external attributes live in an attribute directory inode
            if (!Inode.Attributes.IsZero && TryResolveRun(Inode.Attributes, out long AttrBlock, out long AttrBlocks))
            {
                var AttrDir = GetInode(AttrBlock);
                if ((AttrDir != null) && IsAttributeDirectory(AttrDir))
                {
                    byte[] TreeData = ReadDataStream(AttrDir);
                    List<TreeEntry> Entries = ReadTree(TreeData);
                    foreach (var Entry in Entries)
                    {
                        if ((Entry.Key == null) || (Entry.Key.Length == 0) || (Entry.Value <= 0))
                            continue;
                        string Name = Encoding.UTF8.GetString(Entry.Key);
                        if (Result.ContainsKey(Name))
                            continue;
                        var AttrInode = GetInode(Entry.Value);
                        if (AttrInode == null)
                            continue;
                        Result[Name] = ReadDataStream(AttrInode);
                    }
                }
            }

            return (Result.Count > 0) ? Result : null;
        }

        private string ReadShortSymlink(InodeInfo Inode)
        {
            byte[] Raw = Inode.Raw;
            int Start = 72;
            int Length = 0;
            while ((Length < ShortSymlinkSize) && (Start + Length < Raw.Length) && (Raw[Start + Length] != 0))
                Length++;
            return Encoding.UTF8.GetString(Raw, Start, Length);
        }

        private long EntrySize(InodeInfo Inode)
        {
            if (((Inode.Mode & IfMask) == IfLnk) && ((Inode.Flags & InodeLongSymlink) == 0))
                return Encoding.UTF8.GetByteCount(ReadShortSymlink(Inode));
            return Inode.DataSize;
        }

        private static DateTime FromInodeTime(long Value)
        {
            if (Value <= 0)
                return DateTime.MinValue;

            long Seconds = Value >> 16;
            if (Seconds <= 0)
                return DateTime.MinValue;
            if (Seconds > 253402300799L)
                return DateTime.MinValue;

            long Nsecs = 0;
            if ((Value & 0xF000) != 0xF000)
                Nsecs = (Value & 0xFFF0) << 14;
            if ((Nsecs < 0) || (Nsecs > 999999999))
                Nsecs = 0;

            var Result = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Result = Result.AddSeconds(Seconds);
            Result = Result.AddTicks(Nsecs / 100);
            return Result;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            string Normalized = NormalizePath(Path);
            if (Normalized == null)
                return Array.Empty<FilesystemEntry>();
            long DirId = Resolve(Normalized);
            if (DirId < 0)
                return Array.Empty<FilesystemEntry>();

            var Dir = GetInode(DirId);
            if ((Dir == null) || !IsRegularDirectory(Dir))
                return Array.Empty<FilesystemEntry>();

            DirListing Listing = GetDirListing(Dir);
            if (Listing == null)
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>(Listing.Entries.Count);
            foreach (var Item in Listing.Entries)
            {
                var Child = GetInode(Item.Value);
                if (Child == null)
                    continue;
                FilesystemItemType Type = MapType(Child.Mode);
                if (Type == FilesystemItemType.Unknown)
                    continue;

                string ChildPath = (Normalized.Length == 0) ? Item.Key : Normalized + "/" + Item.Key;
                long Size64 = EntrySize(Child);
                uint Size = (Size64 < 0) ? 0u : ((Size64 > uint.MaxValue) ? uint.MaxValue : (uint)Size64);

                var Entry = new FilesystemEntry(Type, ChildPath, Child.Uid, Child.Gid,
                    Child.Mode & 0xFFF, Size)
                {
                    Created = FromInodeTime(Child.CreateTime),
                    Modified = FromInodeTime(Child.ModifyTime),
                    InodeId = (ulong)Child.Block,
                    LinkCount = 1,
                    Xattrs = ReadXattrs(Child)
                };
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            long Id = Resolve(Path);
            if (Id < 0)
                return null;
            var Inode = GetInode(Id);
            if (Inode == null)
                return null;
            if (((Inode.Mode & IfMask) != IfReg) || ((Inode.Mode & ExtMask) != 0))
                return null;
            return ReadDataStream(Inode);
        }

        public string ReadLink(string Path)
        {
            long Id = Resolve(Path);
            if (Id < 0)
                return null;
            var Inode = GetInode(Id);
            if ((Inode == null) || ((Inode.Mode & IfMask) != IfLnk))
                return null;
            if ((Inode.Flags & InodeLongSymlink) == 0)
                return ReadShortSymlink(Inode);
            byte[] Target = ReadDataStream(Inode);
            int Length = Target.Length;
            while ((Length > 0) && (Target[Length - 1] == 0))
                Length--;
            return Encoding.UTF8.GetString(Target, 0, Length);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            long Id = Resolve(Path);
            if (Id < 0)
                return null;
            var Inode = GetInode(Id);
            if (Inode == null)
                return null;
            uint Type = Inode.Mode & IfMask;
            if ((Type != IfChr) && (Type != IfBlk))
                return null;
            return new DeviceInfo((Inode.Etc >> 16) & 0xFFFF, Inode.Etc & 0xFFFF);
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = 0;
            var Root = GetInode(RootInodeId);
            if (Root == null)
                return false;
            User = Root.Uid;
            Group = Root.Gid;
            Mode = Root.Mode & 0xFFF;
            return true;
        }

        public Dictionary<string, byte[]> GetRootXattrs()
        {
            var Root = GetInode(RootInodeId);
            return (Root != null) ? ReadXattrs(Root) : null;
        }

        public string GetDirectoryIdentity(string Path)
        {
            long Id = Resolve(Path);
            if (Id < 0)
                return null;
            var Inode = GetInode(Id);
            if ((Inode == null) || !IsDirectoryLike(Inode))
                return null;
            return "bfs:" + Id.ToString();
        }
    }
}
