using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsBtrfs
{
    /// <summary>
    /// Read-only Btrfs reader for single-device images: superblock and chunk
    /// tree mapping, root tree, subvolumes/snapshots, inline and regular file
    /// extents, zlib/LZO/zstd compression, symlinks and device nodes.
    /// </summary>
    public sealed class BtrfsReader : IFilesystemReader, IReadCompleteness, IRootFsInfo, IRootXattrs
    {
        private sealed class RootItem
        {
            public ulong Bytenr;
            public byte Level;
            public ulong RootDirId;
            public ulong Generation;
            public uint Refs;
            public ulong Flags;
            public ulong KeyOffset;
        }

        private sealed class InodeItem
        {
            public ulong Generation;
            public ulong TransId;
            public ulong Size;
            public ulong Nbytes;
            public uint NLink;
            public uint Uid;
            public uint Gid;
            public uint Mode;
            public ulong RDev;
            public ulong Flags;
            public DateTime Atime;
            public DateTime Mtime;
            public DateTime Ctime;
            public DateTime Otime;
        }

        private sealed class DirEntry
        {
            public string Name;
            public ulong ObjectId;
            public byte LocationType;
            public byte FileType;
            public ulong KeyOffset;
        }

        private sealed class DirLogRange
        {
            public ulong Start;
            public ulong End;
        }

        private sealed class ExtentItem
        {
            public ulong Offset;
            public byte[] Data;
        }

        private sealed class TreeData
        {
            public readonly Dictionary<ulong, InodeItem> Inodes = new();
            public readonly Dictionary<ulong, List<DirEntry>> DirItems = new();
            public readonly Dictionary<ulong, List<DirEntry>> DirIndexes = new();
            public readonly Dictionary<ulong, List<ExtentItem>> Extents = new();
            public readonly Dictionary<ulong, Dictionary<string, byte[]>> Xattrs = new();
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public FilesystemItemType Type;
            public ulong TreeId;
            public ulong Ino;
            public InodeItem Inode;
            public uint User;
            public uint Group;
            public uint Mode;
            public uint Size;
            public Dictionary<string, byte[]> Xattrs;
            public readonly List<Node> Children = new();
        }

        private readonly byte[] Data;
        private readonly int NodeSize;
        private readonly int SectorSize;
        private readonly int CsumType;
        private readonly ulong TotalBytes;
        private readonly ulong IncompatFlags;
        private readonly byte[] FsId = new byte[16];
        private readonly byte[] MetadataUuid = new byte[16];

        private readonly BtrfsChunkMap Chunks;
        private readonly BtrfsTreeReader Trees;
        private readonly ulong LogRoot;

        private readonly Dictionary<ulong, RootItem> Roots = new();
        private readonly Dictionary<ulong, RootItem> LogRoots = new();
        private bool LogRootLoaded;
        private readonly Dictionary<ulong, TreeData> TreeCache = new();
        private readonly Dictionary<string, Node> Nodes = new(StringComparer.Ordinal);

        private Node Root;
        private ulong DefaultSubvolId = BtrfsFormat.FsTreeObjectid;
        private ulong RootTreeId = BtrfsFormat.FsTreeObjectid;

        public bool IsComplete { get; private set; } = true;
        public long VolumeBytes => (long)TotalBytes;

        /// <summary>Superblock has a pending tree log (log_root != 0).</summary>
        public bool LogTreePresent { get; private set; }

        /// <summary>At least one subvolume tree log was applied in memory.</summary>
        public bool LogTreeReplayed { get; private set; }

        /// <summary>Number of items read from applied tree logs.</summary>
        public int LogTreeReplayedItems { get; private set; }

        /// <summary>Set when the pending tree log could not be parsed/replayed (IsComplete becomes false).</summary>
        public string LogTreeError { get; private set; }
        public string VolumeName { get; } = "";
        public string Label => VolumeName;

        public BtrfsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));

            if (!TryReadSuperblock(this.Data, out var Sb, out long SbOffset))
                throw new InvalidOperationException("Not a Btrfs filesystem");
            _ = SbOffset;

            NodeSize = (int)BtrfsFormat.U32(Sb, BtrfsFormat.SbNodeSize);
            SectorSize = (int)BtrfsFormat.U32(Sb, BtrfsFormat.SbSectorSize);
            CsumType = BtrfsFormat.U16(Sb, BtrfsFormat.SbCsumType);
            TotalBytes = BtrfsFormat.U64(Sb, BtrfsFormat.SbTotalBytes);
            IncompatFlags = BtrfsFormat.U64(Sb, BtrfsFormat.SbIncompatFlags);
            LogRoot = BtrfsFormat.U64(Sb, BtrfsFormat.SbLogRoot);
            LogTreePresent = LogRoot != 0;
            VolumeName = BtrfsFormat.TrimAscii(Sb, BtrfsFormat.SbLabel, 256);

            Array.Copy(Sb, BtrfsFormat.SbFsid, FsId, 0, 16);
            Array.Copy(Sb, BtrfsFormat.SbMetadataUuid, MetadataUuid, 0, 16);

            if ((BtrfsFormat.U64(Sb, BtrfsFormat.SbNumDevices) != 1) &&
                (BtrfsFormat.U64(Sb, BtrfsFormat.SbNumDevices) != 0))
                throw new NotSupportedException("Btrfs multi-device images are not supported");
            if ((NodeSize < 4096) || (NodeSize > 65536) || ((NodeSize & (NodeSize - 1)) != 0))
                throw new InvalidOperationException("Btrfs: invalid node size");
            if ((SectorSize < 512) || (SectorSize > 65536) ||
                ((SectorSize & (SectorSize - 1)) != 0) || (SectorSize > NodeSize))
                throw new InvalidOperationException("Btrfs: invalid sector size");

            Chunks = new BtrfsChunkMap(this.Data);
            LoadSystemChunks(Sb);
            Trees = new BtrfsTreeReader(Chunks, NodeSize, CsumType, FsId, MetadataUuid,
                (IncompatFlags & BtrfsFormat.IncompatMetadataUuid) != 0);

            ulong ChunkRoot = BtrfsFormat.U64(Sb, BtrfsFormat.SbChunkRoot);
            foreach (var Item in Trees.Enumerate(ChunkRoot))
            {
                if (Item.Key.Type == BtrfsFormat.KeyChunkItem)
                    Chunks.Add(Item.Key.Offset, Item.Data);
            }
            Chunks.Sort();
            if (!Chunks.IsComplete)
                IsComplete = false;

            ulong RootTree = BtrfsFormat.U64(Sb, BtrfsFormat.SbRoot);
            ReadRootTree(RootTree);

            Build();
        }

        public static bool IsBtrfs(byte[] Data) =>
            TryReadSuperblock(Data, out _, out _);

        private static bool TryReadSuperblock(byte[] Data, out byte[] Superblock, out long Offset)
        {
            Superblock = null;
            Offset = 0;
            if (Data == null)
                return false;

            long[] Candidates =
            {
                BtrfsFormat.SuperblockOffset,
                BtrfsFormat.SuperblockMirror1,
                BtrfsFormat.SuperblockMirror2
            };

            foreach (long Candidate in Candidates)
            {
                if ((Candidate < 0) || (Candidate + BtrfsFormat.SuperblockSize > Data.LongLength))
                    continue;

                var Sb = new byte[BtrfsFormat.SuperblockSize];
                Array.Copy(Data, Candidate, Sb, 0, Sb.Length);

                if (BtrfsFormat.U64(Sb, BtrfsFormat.SbMagic) != BtrfsFormat.Magic)
                    continue;

                int Type = BtrfsFormat.U16(Sb, BtrfsFormat.SbCsumType);
                if (!VerifySuperblockChecksum(Sb, Type))
                    continue;

                uint SectorSize = BtrfsFormat.U32(Sb, BtrfsFormat.SbSectorSize);
                uint NodeSize = BtrfsFormat.U32(Sb, BtrfsFormat.SbNodeSize);
                if ((NodeSize < 4096) || (NodeSize > 65536) ||
                    (SectorSize < 512) || (SectorSize > 65536))
                    continue;

                Superblock = Sb;
                Offset = Candidate;
                return true;
            }

            return false;
        }

        private static bool VerifySuperblockChecksum(byte[] Sb, int CsumType)
        {
            switch (CsumType)
            {
                case 0:
                    return BtrfsTreeReader.Crc32c(Sb, 32, Sb.Length - 32) ==
                        BtrfsFormat.U32(Sb, 0);
                case 2:
                    using (var Sha = System.Security.Cryptography.SHA256.Create())
                    {
                        var Hash = Sha.ComputeHash(Sb, 32, Sb.Length - 32);
                        for (int I = 0; I < Hash.Length; I++)
                            if (Hash[I] != Sb[I])
                                return false;
                        return true;
                    }
                default:
                    // xxhash64 / blake2b are accepted without verification.
                    return true;
            }
        }

        private void LoadSystemChunks(byte[] Sb)
        {
            int Size = (int)BtrfsFormat.U32(Sb, BtrfsFormat.SbSysChunkArraySize);
            if ((Size < 0) || (Size > BtrfsFormat.SysChunkArraySize))
                throw new InvalidOperationException("Btrfs: invalid system chunk array");

            int Pos = 0;
            while (Pos + BtrfsFormat.DiskKeySize + 48 <= Size)
            {
                ulong Start = BtrfsFormat.U64(Sb, BtrfsFormat.SbSysChunkArray + Pos + 9);
                int Stripes = BtrfsFormat.U16(Sb, BtrfsFormat.SbSysChunkArray + Pos + 17 + 44);
                int Length = 48 + Stripes * 32;
                if (Pos + BtrfsFormat.DiskKeySize + Length > Size)
                    break;

                var Item = new byte[Length];
                Array.Copy(Sb, BtrfsFormat.SbSysChunkArray + Pos + BtrfsFormat.DiskKeySize,
                    Item, 0, Length);
                Chunks.Add(Start, Item);
                Pos += BtrfsFormat.DiskKeySize + Length;
            }
        }

        private void ReadRootTree(ulong Bytenr)
        {
            foreach (var Item in Trees.Enumerate(Bytenr))
            {
                if (Item.Key.Type == BtrfsFormat.KeyRootItem)
                {
                    var R = ParseRootItem(Item.Data);
                    R.KeyOffset = Item.Key.Offset;
                    if (!Roots.TryGetValue(Item.Key.ObjectId, out var Existing) ||
                        (R.KeyOffset >= Existing.KeyOffset))
                        Roots[Item.Key.ObjectId] = R;
                }
                else if ((Item.Key.Type == BtrfsFormat.KeyDirItem) &&
                    (Item.Key.ObjectId == BtrfsFormat.RootTreeDirObjectid))
                {
                    foreach (var Entry in ParseDirEntries(Item.Data))
                    {
                        if (Entry.Name == "default")
                            DefaultSubvolId = Entry.ObjectId;
                    }
                }
            }

            if (!Roots.ContainsKey(BtrfsFormat.FsTreeObjectid))
                throw new InvalidOperationException("Btrfs: no filesystem tree root");
        }

        private static RootItem ParseRootItem(byte[] Data)
        {
            if (Data.Length < 239)
                throw new InvalidOperationException("Btrfs: truncated root item");
            return new RootItem
            {
                Generation = BtrfsFormat.U64(Data, 160),
                RootDirId = BtrfsFormat.U64(Data, 168),
                Bytenr = BtrfsFormat.U64(Data, 176),
                Refs = BtrfsFormat.U32(Data, 216),
                Level = Data[238],
                Flags = BtrfsFormat.U64(Data, 208)
            };
        }

        private static InodeItem ParseInode(byte[] Data)
        {
            if (Data.Length < 160)
                return null;
            return new InodeItem
            {
                Generation = BtrfsFormat.U64(Data, 0),
                TransId = BtrfsFormat.U64(Data, 8),
                Size = BtrfsFormat.U64(Data, 16),
                Nbytes = BtrfsFormat.U64(Data, 24),
                NLink = BtrfsFormat.U32(Data, 40),
                Uid = BtrfsFormat.U32(Data, 44),
                Gid = BtrfsFormat.U32(Data, 48),
                Mode = BtrfsFormat.U32(Data, 52),
                RDev = BtrfsFormat.U64(Data, 56),
                Flags = BtrfsFormat.U64(Data, 64),
                Atime = ReadTime(Data, 112),
                Mtime = ReadTime(Data, 124),
                Ctime = ReadTime(Data, 136),
                Otime = ReadTime(Data, 148)
            };
        }

        /// <summary>btrfs_timespec: little-endian u64 seconds + u32 nanoseconds.</summary>
        private static DateTime ReadTime(byte[] Data, int Offset)
        {
            if (Offset + 12 > Data.Length)
                return DateTime.MinValue;

            return NyaFs.Filesystem.Universal.Helper.FsHelper.UnixSecondsToTime((long)BtrfsFormat.U64(Data, Offset));
        }

        private static IEnumerable<DirEntry> ParseDirEntries(byte[] Data)
        {
            int Pos = 0;
            while (Pos + 30 <= Data.Length)
            {
                ulong ObjectId = BtrfsFormat.U64(Data, Pos);
                byte LocationType = Data[Pos + 8];
                int DataLength = BtrfsFormat.U16(Data, Pos + 25);
                int NameLength = BtrfsFormat.U16(Data, Pos + 27);
                byte FileType = Data[Pos + 29];

                if (Pos + 30 + NameLength + DataLength > Data.Length)
                    yield break;

                string Name = Encoding.UTF8.GetString(Data, Pos + 30, NameLength);
                yield return new DirEntry
                {
                    Name = Name,
                    ObjectId = ObjectId,
                    LocationType = LocationType,
                    FileType = FileType
                };

                Pos += 30 + NameLength + DataLength;
            }
        }

        private TreeData LoadTree(ulong TreeId)
        {
            if (TreeCache.TryGetValue(TreeId, out var Cached))
                return Cached;

            if (!Roots.TryGetValue(TreeId, out var RootItem))
                return null;

            var Result = new TreeData();
            LoadTreeItems(RootItem.Bytenr, Result);

            if (LogRoot != 0)
            {
                try
                {
                    var LogItems = LoadLogItemsForTree(TreeId);
                    if (LogItems != null)
                    {
                        ApplyLogItems(Result, LogItems);
                        LogTreeReplayed = true;
                        LogTreeReplayedItems += LogItems.Count;
                    }
                }
                catch (Exception E)
                {
                    LogTreeError = E.Message;
                    IsComplete = false;
                    // Fall back to the committed tree without a partially applied log.
                    Result = new TreeData();
                    LoadTreeItems(RootItem.Bytenr, Result);
                }
            }

            TreeCache[TreeId] = Result;
            return Result;
        }

        private void LoadTreeItems(ulong Bytenr, TreeData Result)
        {
            foreach (var Item in Trees.Enumerate(Bytenr))
            {
                switch (Item.Key.Type)
                {
                    case BtrfsFormat.KeyInodeItem:
                        {
                            var Inode = ParseInode(Item.Data);
                            if (Inode != null)
                                Result.Inodes[Item.Key.ObjectId] = Inode;
                            break;
                        }
                    case BtrfsFormat.KeyDirItem:
                        AddEntries(Result.DirItems, Item.Key.ObjectId, Item.Data, Item.Key.Offset);
                        break;
                    case BtrfsFormat.KeyXattrItem:
                        AddXattrs(Result.Xattrs, Item.Key.ObjectId, Item.Data);
                        break;
                    case BtrfsFormat.KeyDirIndex:
                        AddEntries(Result.DirIndexes, Item.Key.ObjectId, Item.Data, Item.Key.Offset);
                        break;
                    case BtrfsFormat.KeyExtentData:
                        if (!Result.Extents.TryGetValue(Item.Key.ObjectId, out var List))
                        {
                            List = new List<ExtentItem>();
                            Result.Extents[Item.Key.ObjectId] = List;
                        }
                        List.Add(new ExtentItem { Offset = Item.Key.Offset, Data = Item.Data });
                        break;
                }
            }

            foreach (var List in Result.Extents.Values)
                List.Sort((A, B) => A.Offset.CompareTo(B.Offset));
        }

        private List<BtrfsItem> LoadLogItemsForTree(ulong TreeId)
        {
            if (!LogRootLoaded)
            {
                foreach (var Item in Trees.Enumerate(LogRoot))
                {
                    if ((Item.Key.ObjectId != BtrfsFormat.TreeLogObjectid) ||
                        (Item.Key.Type != BtrfsFormat.KeyRootItem))
                        continue;

                    var LogRootItem = ParseRootItem(Item.Data);
                    if (!LogRoots.TryGetValue(Item.Key.Offset, out var Existing) ||
                        (LogRootItem.Generation >= Existing.Generation))
                        LogRoots[Item.Key.Offset] = LogRootItem;
                }
                LogRootLoaded = true;
            }

            if (!LogRoots.TryGetValue(TreeId, out var Root))
                return null;

            return new List<BtrfsItem>(Trees.Enumerate(Root.Bytenr));
        }

        private void ApplyLogItems(TreeData Tree, List<BtrfsItem> Items)
        {
            var LoggedInodes = new HashSet<ulong>();
            var DirLogRanges = new Dictionary<ulong, List<DirLogRange>>();
            var DirItemRanges = new Dictionary<ulong, List<DirLogRange>>();
            var LogDirIndexes = new List<BtrfsItem>();
            var LogDirItems = new List<BtrfsItem>();
            var LogExtents = new List<BtrfsItem>();
            var LogXattrs = new List<BtrfsItem>();

            foreach (var Item in Items)
            {
                switch (Item.Key.Type)
                {
                    case BtrfsFormat.KeyInodeItem:
                        {
                            var NewInode = ParseInode(Item.Data);
                            if (NewInode == null)
                            {
                                IsComplete = false;
                                continue;
                            }

                            if (Tree.Inodes.TryGetValue(Item.Key.ObjectId, out var Existing) &&
                                (NewInode.Generation == 0))
                            {
                                // Generation zero means the inode was only logged to ensure it
                                // exists; do not overwrite the committed inode (a regular file
                                // may still carry its new size).
                                if (IsFileLikeMode(NewInode.Mode) && (NewInode.Size != 0))
                                    Existing.Size = NewInode.Size;
                            }
                            else
                            {
                                Tree.Inodes[Item.Key.ObjectId] = NewInode;
                            }

                            LoggedInodes.Add(Item.Key.ObjectId);
                            break;
                        }
                    case BtrfsFormat.KeyDirLogIndex:
                        AddDirLogRange(DirLogRanges, Item);
                        break;
                    case BtrfsFormat.KeyDirLogItem:
                        AddDirLogRange(DirItemRanges, Item);
                        break;
                    case BtrfsFormat.KeyDirIndex:
                        LogDirIndexes.Add(Item);
                        break;
                    case BtrfsFormat.KeyDirItem:
                        LogDirItems.Add(Item);
                        break;
                    case BtrfsFormat.KeyExtentData:
                        LogExtents.Add(Item);
                        break;
                    case BtrfsFormat.KeyXattrItem:
                        LogXattrs.Add(Item);
                        break;
                    default:
                        // Inode refs/extrefs and other logged metadata are not needed to
                        // build the read-only tree view; directory ranges + DIR_INDEX items
                        // define the names.
                        break;
                }
            }

            ApplyDirLogRanges(Tree, DirLogRanges, DirItemRanges);

            foreach (var Item in LogDirIndexes)
                AddLogDirEntries(Tree, Item, true);
            foreach (var Item in LogDirItems)
                AddLogDirEntries(Tree, Item, false);

            // Truncate committed extents beyond the final inode size for every logged file.
            foreach (var INo in LoggedInodes)
            {
                if (!Tree.Inodes.TryGetValue(INo, out var Inode) || !IsFileLikeMode(Inode.Mode))
                    continue;
                if (!Tree.Extents.TryGetValue(INo, out var BaseExtents))
                    continue;

                ulong Limit = AlignUp(Inode.Size, (ulong)SectorSize);
                BaseExtents.RemoveAll(E => E.Offset >= Limit);
            }

            foreach (var Item in LogExtents)
            {
                if (!Tree.Extents.TryGetValue(Item.Key.ObjectId, out var Extents))
                {
                    Extents = new List<ExtentItem>();
                    Tree.Extents[Item.Key.ObjectId] = Extents;
                }

                var NewExtent = new ExtentItem { Offset = Item.Key.Offset, Data = Item.Data };
                ulong Start = NewExtent.Offset;
                ulong End = ExtentEnd(NewExtent, Start);
                if (End <= Start)
                    End = Start + 1;

                Extents.RemoveAll(E =>
                {
                    // Remove committed extents whose start falls in the logged range.
                    // An older extent starting before Start is kept: the logged extent
                    // overwrites the overlapping tail when the file is read.
                    ulong EStart = E.Offset;
                    return (EStart >= Start) && (EStart < End);
                });

                Extents.Add(NewExtent);
            }

            foreach (var List in Tree.Extents.Values)
                List.Sort((A, B) => A.Offset.CompareTo(B.Offset));

            foreach (var Item in LogXattrs)
                AddXattrs(Tree.Xattrs, Item.Key.ObjectId, Item.Data);
        }

        private static void AddDirLogRange(Dictionary<ulong, List<DirLogRange>> Map, BtrfsItem Item)
        {
            if (Item.Data.Length < 8)
                return;

            ulong Start = Item.Key.Offset;
            ulong End = BtrfsFormat.U64(Item.Data, 0);
            if (!Map.TryGetValue(Item.Key.ObjectId, out var Ranges))
            {
                Ranges = new List<DirLogRange>();
                Map[Item.Key.ObjectId] = Ranges;
            }
            Ranges.Add(new DirLogRange { Start = Start, End = End });
        }

        private static bool IsInRanges(ulong Value, List<DirLogRange> Ranges)
        {
            foreach (var Range in Ranges)
                if ((Value >= Range.Start) && (Value <= Range.End))
                    return true;
            return false;
        }

        private static void ApplyDirLogRanges(TreeData Tree,
            Dictionary<ulong, List<DirLogRange>> IndexRanges,
            Dictionary<ulong, List<DirLogRange>> ItemRanges)
        {
            var Dirs = new HashSet<ulong>();
            foreach (var Key in IndexRanges.Keys) Dirs.Add(Key);
            foreach (var Key in ItemRanges.Keys) Dirs.Add(Key);

            foreach (var DirId in Dirs)
            {
                IndexRanges.TryGetValue(DirId, out var IxRanges);
                ItemRanges.TryGetValue(DirId, out var ItRanges);
                var RemovedNames = new HashSet<string>(StringComparer.Ordinal);

                if (Tree.DirIndexes.TryGetValue(DirId, out var Indexes) && (IxRanges != null))
                {
                    for (int I = Indexes.Count - 1; I >= 0; I--)
                    {
                        if (IsInRanges(Indexes[I].KeyOffset, IxRanges))
                        {
                            RemovedNames.Add(Indexes[I].Name);
                            Indexes.RemoveAt(I);
                        }
                    }
                }

                if (Tree.DirItems.TryGetValue(DirId, out var Names) && (ItRanges != null))
                {
                    for (int I = Names.Count - 1; I >= 0; I--)
                    {
                        if (IsInRanges(Names[I].KeyOffset, ItRanges))
                        {
                            RemovedNames.Add(Names[I].Name);
                            Names.RemoveAt(I);
                        }
                    }
                }

                if (RemovedNames.Count == 0)
                    continue;

                // The name may exist only in the other index (e.g. modern logs are
                // DIR_INDEX-based while committed trees carry both maps).
                if (Tree.DirIndexes.TryGetValue(DirId, out Indexes))
                    Indexes.RemoveAll(E => RemovedNames.Contains(E.Name));
                if (Tree.DirItems.TryGetValue(DirId, out Names))
                    Names.RemoveAll(E => RemovedNames.Contains(E.Name));
            }
        }

        private static void AddLogDirEntries(TreeData Tree, BtrfsItem Item, bool IsIndex)
        {
            var Added = new List<DirEntry>();
            foreach (var Entry in ParseDirEntries(Item.Data))
            {
                Entry.KeyOffset = Item.Key.Offset;
                Added.Add(Entry);
            }
            if (Added.Count == 0)
                return;

            var Map = IsIndex ? Tree.DirIndexes : Tree.DirItems;
            var OtherMap = IsIndex ? Tree.DirItems : Tree.DirIndexes;
            if (!Map.TryGetValue(Item.Key.ObjectId, out var List))
            {
                List = new List<DirEntry>();
                Map[Item.Key.ObjectId] = List;
            }

            var AddedNames = new HashSet<string>(StringComparer.Ordinal);
            var AddedOffsets = new HashSet<ulong>();
            foreach (var E in Added)
            {
                AddedNames.Add(E.Name);
                AddedOffsets.Add(E.KeyOffset);
            }

            List.RemoveAll(E => AddedNames.Contains(E.Name) || AddedOffsets.Contains(E.KeyOffset));
            if (OtherMap.TryGetValue(Item.Key.ObjectId, out var Other))
                Other.RemoveAll(E => AddedNames.Contains(E.Name));

            List.AddRange(Added);
        }

        private static bool IsFileLikeMode(uint Mode)
        {
            uint Type = Mode & 0xF000;
            return (Type == 0x8000) || (Type == 0xA000);
        }

        private static ulong AlignUp(ulong Value, ulong Alignment)
        {
            if (Alignment == 0)
                return Value;
            return ((Value + Alignment - 1) / Alignment) * Alignment;
        }

        private ulong ExtentEnd(ExtentItem Extent, ulong Start)
        {
            if (Extent.Data.Length < 21)
                return Start;
            byte Type = Extent.Data[20];
            if (Type == BtrfsFormat.ExtentInline)
                return Start + AlignUp(BtrfsFormat.U64(Extent.Data, 8), (ulong)SectorSize);
            if ((Type == BtrfsFormat.ExtentReg) || (Type == BtrfsFormat.ExtentPrealloc))
            {
                if (Extent.Data.Length < 53)
                    return Start;
                return Start + BtrfsFormat.U64(Extent.Data, 45);
            }
            return Start;
        }

        private static void AddEntries(Dictionary<ulong, List<DirEntry>> Map,
            ulong ObjectId, byte[] Data, ulong KeyOffset)
        {
            if (!Map.TryGetValue(ObjectId, out var List))
            {
                List = new List<DirEntry>();
                Map[ObjectId] = List;
            }
            int Start = List.Count;
            List.AddRange(ParseDirEntries(Data));
            for (int I = Start; I < List.Count; I++)
                List[I].KeyOffset = KeyOffset;
        }

        private static void AddXattrs(Dictionary<ulong, Dictionary<string, byte[]>> Map,
            ulong ObjectId, byte[] Data)
        {
            if (!Map.TryGetValue(ObjectId, out var Values))
            {
                Values = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                Map[ObjectId] = Values;
            }

            int Pos = 0;
            while (Pos + 30 <= Data.Length)
            {
                int DataLength = BtrfsFormat.U16(Data, Pos + 25);
                int NameLength = BtrfsFormat.U16(Data, Pos + 27);
                if (Pos + 30 + NameLength + DataLength > Data.Length)
                    break;

                string Name = Encoding.UTF8.GetString(Data, Pos + 30, NameLength);
                var Value = new byte[DataLength];
                Array.Copy(Data, Pos + 30 + NameLength, Value, 0, DataLength);
                Values[Name] = Value;
                Pos += 30 + NameLength + DataLength;
            }
        }

        private void Build()
        {
            ulong TreeId = DefaultSubvolId;
            if (!Roots.ContainsKey(TreeId))
                TreeId = BtrfsFormat.FsTreeObjectid;

            var RootItem = Roots[TreeId];
            var Inode = LoadTree(TreeId)?.Inodes.GetValueOrDefault(RootItem.RootDirId);

            RootTreeId = TreeId;
            Root = NewNode("", "", FilesystemItemType.Directory, TreeId, RootItem.RootDirId, Inode);
            ApplyXattrs(Root, LoadTree(TreeId));
            Nodes[""] = Root;

            var Stack = new HashSet<(ulong, ulong)>();
            Walk(Root, Stack, 0);
        }

        private void Walk(Node Dir, HashSet<(ulong, ulong)> Stack, int Depth)
        {
            if (Depth > 64)
            {
                IsComplete = false;
                return;
            }
            if (!Stack.Add((Dir.TreeId, Dir.Ino)))
            {
                IsComplete = false;
                return;
            }

            var Tree = LoadTree(Dir.TreeId);
            if (Tree == null)
            {
                IsComplete = false;
                Stack.Remove((Dir.TreeId, Dir.Ino));
                return;
            }

            foreach (var Entry in GetEntries(Tree, Dir.Ino))
            {
                if ((Entry.Name.Length == 0) || (Entry.Name == ".") || (Entry.Name == ".."))
                    continue;

                string Path = Dir.Path.Length == 0 ? "/" + Entry.Name : Dir.Path + "/" + Entry.Name;

                if (Entry.LocationType == BtrfsFormat.KeyRootItem)
                {
                    if (!Roots.TryGetValue(Entry.ObjectId, out var SubRoot))
                    {
                        IsComplete = false;
                        continue;
                    }

                    var SubTree = LoadTree(Entry.ObjectId);
                    var SubInode = SubTree?.Inodes.GetValueOrDefault(SubRoot.RootDirId);
                    var Child = NewNode(Path, Entry.Name, FilesystemItemType.Directory,
                        Entry.ObjectId, SubRoot.RootDirId, SubInode);
                    ApplyXattrs(Child, SubTree);
                    AddChild(Dir, Child);
                    Walk(Child, Stack, Depth + 1);
                    continue;
                }

                if (!Tree.Inodes.TryGetValue(Entry.ObjectId, out var Inode))
                {
                    IsComplete = false;
                    continue;
                }

                var Type = TypeOf(Inode.Mode);
                var Node = NewNode(Path, Entry.Name, Type, Dir.TreeId, Entry.ObjectId, Inode);
                ApplyXattrs(Node, Tree);
                AddChild(Dir, Node);

                if (Type == FilesystemItemType.Directory)
                    Walk(Node, Stack, Depth + 1);
            }

            Stack.Remove((Dir.TreeId, Dir.Ino));
        }

        private static void ApplyXattrs(Node Node, TreeData Tree)
        {
            if ((Tree != null) && Tree.Xattrs.TryGetValue(Node.Ino, out var Xattrs))
                Node.Xattrs = Xattrs;
        }

        private Node NewNode(string Path, string Name, FilesystemItemType Type, ulong TreeId,
            ulong Ino, InodeItem Inode)
        {
            return new Node
            {
                Path = Path,
                Name = Name,
                Type = Type,
                TreeId = TreeId,
                Ino = Ino,
                Inode = Inode,
                User = Inode?.Uid ?? 0,
                Group = Inode?.Gid ?? 0,
                Mode = (Inode != null) ? (Inode.Mode & 0xFFF) : 0x1ED,
                Size = (Inode != null)
                    ? (uint)Math.Min(Inode.Size, uint.MaxValue)
                    : 0
            };
        }

        private void AddChild(Node Parent, Node Child)
        {
            string Key = Normalize(Child.Path);
            if (Nodes.ContainsKey(Key))
            {
                IsComplete = false;
                return;
            }
            Parent.Children.Add(Child);
            Nodes[Key] = Child;
        }

        private static List<DirEntry> GetEntries(TreeData Tree, ulong Ino)
        {
            var Result = new List<DirEntry>();
            var Seen = new HashSet<string>(StringComparer.Ordinal);

            if (Tree.DirIndexes.TryGetValue(Ino, out var Indexed))
            {
                foreach (var Entry in Indexed)
                    if (Seen.Add(Entry.Name))
                        Result.Add(Entry);
            }

            // Some trees only carry DIR_ITEM (or a name only exists there).
            if (Tree.DirItems.TryGetValue(Ino, out var Named))
            {
                foreach (var Entry in Named)
                    if (Seen.Add(Entry.Name))
                        Result.Add(Entry);
            }

            Result.Sort((A, B) => StringComparer.Ordinal.Compare(A.Name, B.Name));
            return Result;
        }

        private static FilesystemItemType TypeOf(uint Mode)
        {
            switch (Mode & 0xF000)
            {
                case 0x4000: return FilesystemItemType.Directory;
                case 0x8000: return FilesystemItemType.File;
                case 0xA000: return FilesystemItemType.SymLink;
                case 0x2000: return FilesystemItemType.Character;
                case 0x6000: return FilesystemItemType.Block;
                case 0x1000: return FilesystemItemType.Fifo;
                case 0xC000: return FilesystemItemType.Socket;
                default: return FilesystemItemType.File;
            }
        }

        private Node Find(string Path)
        {
            string Key = Normalize(Path);
            return Nodes.TryGetValue(Key, out var Node) ? Node : null;
        }

        private static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path) || (Path == "/") || (Path == "."))
                return "";
            var Result = Path.Replace('\\', '/').Trim();
            if (Result.StartsWith("/", StringComparison.Ordinal))
                Result = Result.Substring(1);
            return Result.TrimEnd('/');
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.File))
                return null;
            return ReadFile(Node);
        }

        public string ReadLink(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.SymLink))
                return null;
            var Data = ReadFile(Node);
            return (Data == null) ? null : Encoding.UTF8.GetString(Data);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) ||
                ((Node.Type != FilesystemItemType.Character) && (Node.Type != FilesystemItemType.Block)))
                return null;

            ulong RDev = Node.Inode?.RDev ?? 0;
            uint Major;
            uint Minor;
            if ((RDev >> 20) != 0)
            {
                Major = (uint)(RDev >> 20);
                Minor = (uint)(RDev & 0xFFFFF);
            }
            else
            {
                Major = (uint)((RDev >> 8) & 0xFFF);
                Minor = (uint)((RDev & 0xFF) | ((RDev >> 12) & 0xFFF00));
            }
            return new DeviceInfo(Major, Minor);
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.Directory))
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                var Entry = new FilesystemEntry(Child.Type, Child.Path, Child.User, Child.Group,
                    Child.Mode, Child.Size);
                if (Child.Inode != null)
                {
                    Entry.Modified = Child.Inode.Mtime;
                    if (Child.Inode.Otime != DateTime.MinValue)
                        Entry.Created = Child.Inode.Otime;
                }

                // Inode numbers are per subvolume, so names living in another subvolume/tree get
                // a tree-qualified identity; two names of one inode then always compare equal.
                // (Subvolume ids and inode numbers are 32-bit quantities in practice, so both
                // halves are masked before they are combined.)
                Entry.InodeId = (Child.TreeId == RootTreeId)
                    ? Child.Ino
                    : (((Child.TreeId & 0xFFFFFFFFUL) << 32) | (Child.Ino & 0xFFFFFFFFUL));
                Entry.LinkCount = Child.Inode?.NLink ?? 1;

                if ((Child.Xattrs != null) && (Child.Xattrs.Count > 0))
                    Entry.Xattrs = Child.Xattrs;
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public Dictionary<string, byte[]> GetRootXattrs() => Root?.Xattrs;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root?.User ?? 0;
            Group = Root?.Group ?? 0;
            Mode = Root?.Mode ?? 0x1ED;
            return Root != null;
        }

        private byte[] ReadFile(Node Node)
        {
            long Size = (long)Node.Inode.Size;
            if (Size <= 0)
                return Array.Empty<byte>();
            if (Size > int.MaxValue - 16)
            {
                IsComplete = false;
                return null;
            }

            var Result = new byte[Size];
            var Tree = LoadTree(Node.TreeId);
            if ((Tree == null) || !Tree.Extents.TryGetValue(Node.Ino, out var Extents))
                return Result;

            foreach (var Extent in Extents)
            {
                long Position = (long)Extent.Offset;
                if (Position >= Size)
                    break;

                var Item = Extent.Data;
                if (Item.Length < 21)
                {
                    IsComplete = false;
                    continue;
                }

                ulong RamBytes = BtrfsFormat.U64(Item, 8);
                byte Compression = Item[16];
                byte Encryption = Item[17];
                byte Type = Item[20];
                long Room = Size - Position;

                if (Encryption != 0)
                {
                    IsComplete = false;
                    continue;
                }

                if (Type == BtrfsFormat.ExtentInline)
                {
                    var Payload = new byte[Item.Length - 21];
                    Array.Copy(Item, 21, Payload, 0, Payload.Length);
                    var Decoded = Decode(Compression, Payload, RamBytes);
                    if (Decoded == null)
                        continue;
                    Copy(Result, Position, Decoded, 0, Room);
                    continue;
                }

                if ((Type != BtrfsFormat.ExtentReg) && (Type != BtrfsFormat.ExtentPrealloc))
                {
                    IsComplete = false;
                    continue;
                }

                ulong DiskBytenr = BtrfsFormat.U64(Item, 21);
                ulong DiskBytes = BtrfsFormat.U64(Item, 29);
                ulong ExtentOffset = BtrfsFormat.U64(Item, 37);
                ulong NumBytes = BtrfsFormat.U64(Item, 45);

                // Holes and preallocated extents read as zeros.
                if ((DiskBytenr == 0) || (Type == BtrfsFormat.ExtentPrealloc))
                    continue;
                if (DiskBytes > int.MaxValue)
                {
                    IsComplete = false;
                    continue;
                }

                var Raw = Chunks.Read(DiskBytenr, (long)DiskBytes);
                if (Compression == BtrfsFormat.CompressionNone)
                {
                    Copy(Result, Position, Raw, (long)ExtentOffset, Room);
                }
                else
                {
                    var Decoded = Decode(Compression, Raw, RamBytes);
                    if (Decoded == null)
                        continue;
                    Copy(Result, Position, Decoded, (long)ExtentOffset,
                        Math.Min(Room, (long)NumBytes));
                }
            }

            return Result;
        }

        private static void Copy(byte[] Dst, long DstOffset, byte[] Src, long SrcOffset, long Count)
        {
            if ((Count <= 0) || (DstOffset < 0) || (DstOffset >= Dst.LongLength))
                return;
            long SrcStart = Math.Max(0, SrcOffset);
            long Skip = SrcStart - SrcOffset;
            long Available = Src.LongLength - SrcStart;
            long Length = Math.Min(Count, Math.Min(Available, Dst.LongLength - DstOffset));
            if (Length > 0)
                Array.Copy(Src, SrcStart, Dst, DstOffset + Skip, Length);
        }

        private byte[] Decode(byte Compression, byte[] Raw, ulong RamBytes)
        {
            int Expected = (int)Math.Min(RamBytes, int.MaxValue - 16);
            switch (Compression)
            {
                case BtrfsFormat.CompressionNone:
                    return Raw;
                case BtrfsFormat.CompressionZlib:
                    try
                    {
                        using var Input = new MemoryStream(Raw);
                        using var Zlib = new ZLibStream(Input, CompressionMode.Decompress);
                        using var Output = new MemoryStream();
                        Zlib.CopyTo(Output);
                        return Output.ToArray();
                    }
                    catch (Exception)
                    {
                        IsComplete = false;
                        return null;
                    }
                case BtrfsFormat.CompressionLzo:
                    {
                        var Result = DecompressLzo(Raw, Expected);
                        if (Result == null)
                            IsComplete = false;
                        return Result;
                    }
                case BtrfsFormat.CompressionZstd:
                    try
                    {
                        // The on-disk extent is padded with zeros after the frame, so
                        // decode through a stream and stop once the expected bytes are
                        // produced instead of handing the padding to the decoder.
                        using var Input = new MemoryStream(Raw);
                        using var Zstd = new ZstdSharp.DecompressionStream(Input);
                        var Buffer = new byte[Math.Max(Expected, 1)];
                        int Read = 0;
                        while (Read < Buffer.Length)
                        {
                            int Count = Zstd.Read(Buffer, Read, Buffer.Length - Read);
                            if (Count <= 0)
                                break;
                            Read += Count;
                        }
                        if (Read != Buffer.Length)
                            Array.Resize(ref Buffer, Read);
                        return Buffer;
                    }
                    catch (Exception)
                    {
                        IsComplete = false;
                        return null;
                    }
                default:
                    IsComplete = false;
                    return null;
            }
        }

        /// <summary>
        /// Btrfs LZO stream: a 4-byte total length (including the header), then
        /// segments of a 4-byte length and an LZO1X payload. Each segment
        /// decodes at most one sector; a segment header never crosses a sector
        /// boundary, so zero padding may precede it.
        /// </summary>
        private byte[] DecompressLzo(byte[] Src, int Expected)
        {
            if (Src.Length < 4)
                return null;

            long Total = Math.Min((long)BtrfsFormat.U32(Src, 0), Src.LongLength);
            var Output = new List<byte>(Math.Max(Expected, 0));
            int Pos = 4;

            while ((Pos + 4 <= Total) && (Output.Count < Expected))
            {
                int InSector = Pos % SectorSize;
                if (SectorSize - InSector < 4)
                {
                    Pos += SectorSize - InSector;
                    continue;
                }

                int Length = (int)BtrfsFormat.U32(Src, Pos);
                Pos += 4;

                if (Length <= 0)
                {
                    // Padding: continue at the next sector boundary.
                    int Remaining = SectorSize - (Pos % SectorSize);
                    Pos += Remaining;
                    continue;
                }
                if (Pos + Length > Total)
                    return null;

                var Segment = new byte[Length];
                Array.Copy(Src, Pos, Segment, 0, Length);
                var Decoded = NyaLZO.LZO1xDecompressor.Decompress(Segment);
                Output.AddRange(Decoded);
                Pos += Length;
            }

            if (Output.Count == 0)
                return null;

            var Result = new byte[Expected];
            int CopyCount = Math.Min(Expected, Output.Count);
            for (int I = 0; I < CopyCount; I++)
                Result[I] = Output[I];
            return Result;
        }
    }
}
