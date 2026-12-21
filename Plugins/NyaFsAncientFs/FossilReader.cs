using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Reader for Plan 9 Fossil volumes (the Venti-based copy-on-write file
    /// system of Plan 9 fourth edition). It understands the Fossil disk
    /// header at byte 128 KiB, the single superblock, the 14-byte block label
    /// array, local block entries (40 bytes), Venti-style pointer trees,
    /// 12-byte MetaBlock directories packed with DirEntry records and the
    /// root wrapper structure produced by flfmt.
    /// </summary>
    public sealed class FossilReader : IFilesystemReader, IReadCompleteness,
        IRootFsInfo, IDirectoryIdentity
    {
        private const int MaxDepth = 64;

        private sealed class Node
        {
            public string Name = "";
            public string Path = "";
            public bool IsDir;
            public ulong Qid;
            public uint User;
            public uint Group;
            public uint Mode;
            public uint MTime;
            public uint CTime;
            public uint ATime;
            public ulong Size;
            public FossilEntry FileEntry;
            public readonly List<Node> Children = new List<Node>();

            public FilesystemItemType Type =>
                IsDir ? FilesystemItemType.Directory : FilesystemItemType.File;
        }

        private readonly byte[] Data;
        private readonly FossilHeader Header;
        private readonly FossilSuper Super;
        private readonly int BlockSize;
        private readonly int DataBlocks;
        private readonly int LabelsPerBlock;
        private readonly Dictionary<string, Node> Nodes =
            new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly HashSet<ulong> SeenQids = new HashSet<ulong>();
        private readonly Node Root;
        private bool Complete = true;

        public FossilReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!FossilFormat.TryReadHeader(this.Data, out Header))
                throw new InvalidOperationException("Not a Plan 9 Fossil file system");

            BlockSize = Header.BlockSize;
            DataBlocks = checked((int)Header.DataBlocks);
            LabelsPerBlock = BlockSize / FossilFormat.LabelSize;
            if (!TryReadSuper(out Super))
                throw new InvalidOperationException("Invalid Fossil superblock");

            Root = BuildTree();
        }

        public static bool IsFossil(byte[] Data)
        {
            if (!FossilFormat.TryReadHeader(Data, out FossilHeader H))
                return false;
            int B = H.BlockSize;
            long SuperOff = (long)H.Super * B;
            if (SuperOff + FossilFormat.SuperSize > Data.LongLength)
                return false;
            var SuperBlock = new byte[FossilFormat.SuperSize];
            Array.Copy(Data, SuperOff, SuperBlock, 0, SuperBlock.Length);
            if (!FossilFormat.TryReadSuper(SuperBlock, out FossilSuper S))
                return false;
            if (S.Active == FossilFormat.NilBlock)
                return false;
            long DataBlocks = (long)H.End - H.Data;
            if ((S.Active >= DataBlocks) ||
                !TryReadLabelStatic(Data, H, S.Active, out FossilLabel Label))
                return false;
            if ((Label.State == FossilFormat.BsFree) ||
                (Label.State == FossilFormat.BsBad) ||
                ((Label.State & FossilFormat.BsAlloc) == 0))
                return false;
            if ((Label.Type != FossilFormat.BtDir) ||
                (Label.Tag != FossilFormat.RootTag))
                return false;
            long ActiveOff = ((long)H.Data + S.Active) * B;
            if (ActiveOff + B > Data.LongLength)
                return false;
            var Holder = new byte[B];
            Array.Copy(Data, ActiveOff, Holder, 0, B);
            if (!FossilFormat.TryReadEntry(Holder, 0, out FossilEntry RootEntry))
                return false;
            if (!RootEntry.IsActive || !RootEntry.IsDir ||
                !RootEntry.IsLocal || (RootEntry.Depth != 0))
                return false;
            return true;
        }

        public string VolumeName => Super.Label;
        public long VolumeBytes => Data.LongLength;
        public int BlockSizeBytes => BlockSize;
        public int TotalDiskBlocks => checked((int)(Data.LongLength / BlockSize));
        public uint SuperBlockIndex => Header.Super;
        public uint LabelStart => Header.Label;
        public uint DataStart => Header.Data;
        public uint DataEnd => Header.End;
        public int DataBlocksCount => DataBlocks;
        public int LabelBlocks => checked((int)(Header.Data - Header.Label));
        public uint EpochLow => Super.EpochLow;
        public uint EpochHigh => Super.EpochHigh;
        public ulong QidNext => Super.Qid;
        public bool IsComplete => Complete;

        public byte[] Read(string Path)
        {
            Node N = Find(Path);
            if ((N == null) || N.IsDir)
                return null;
            if (N.Size == 0)
                return Array.Empty<byte>();
            if ((N.Size > Int32.MaxValue) ||
                !TryReadStreamData(N.FileEntry, out byte[] Content))
            {
                Complete = false;
                return null;
            }
            return Content;
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node N = Find(Path);
            if ((N == null) || !N.IsDir)
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(N.Children.Count);
            foreach (Node Child in N.Children)
            {
                uint Size = Child.IsDir ? 0u :
                    (uint)Math.Min(Child.Size, UInt32.MaxValue);
                Result.Add(new FilesystemEntry(Child.Type, Child.Path,
                    Child.User, Child.Group, Child.Mode, Size)
                {
                    Created = FossilFormat.FromUnix(Child.CTime),
                    Modified = FossilFormat.FromUnix(Child.MTime),
                    InodeId = Child.Qid,
                    LinkCount = 1
                });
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

        public string GetDirectoryIdentity(string Path)
        {
            Node N = Find(Path);
            if ((N == null) || !N.IsDir)
                return null;
            return "fossil:" + N.Qid;
        }

        private Node BuildTree()
        {
            if (!ReadDataBlock(Super.Active, FossilFormat.BtDir,
                    FossilFormat.RootTag, out byte[] Holder))
                throw new InvalidOperationException("Invalid Fossil root block");
            if (!FossilFormat.TryReadEntry(Holder, 0, out FossilEntry RootStream) ||
                !RootStream.IsActive || !RootStream.IsDir ||
                !RootStream.IsLocal || RootStream.Depth != 0)
                throw new InvalidOperationException("Invalid Fossil root entry");

            if (!TryReadStreamData(RootStream, out byte[] Wrapper))
                throw new InvalidOperationException("Invalid Fossil root wrapper");
            if (Wrapper.Length < 3 * FossilFormat.EntrySize)
                throw new InvalidOperationException("Short Fossil root wrapper");
            // TryReadStreamData trims to Entry.Size; pad for entry parsing.
            byte[] WrapperBlock = new byte[BlockSize];
            Array.Copy(Wrapper, 0, WrapperBlock, 0, Wrapper.Length);
            if (!FossilFormat.TryReadEntry(WrapperBlock, 0, out FossilEntry SourceEntry) ||
                !FossilFormat.TryReadEntry(WrapperBlock, 1, out FossilEntry MetaEntry) ||
                !FossilFormat.TryReadEntry(WrapperBlock, 2, out FossilEntry RootMeta))
                throw new InvalidOperationException("Invalid Fossil root wrapper entries");
            if (!SourceEntry.IsActive || !SourceEntry.IsDir ||
                !MetaEntry.IsActive || MetaEntry.IsDir ||
                !RootMeta.IsActive || RootMeta.IsDir)
                throw new InvalidOperationException("Invalid Fossil root wrapper types");

            if (!TryReadMetaEntries(RootMeta, out List<FossilDirEntry> RootEntries) ||
                (RootEntries.Count == 0))
                throw new InvalidOperationException("Invalid Fossil root metadata");
            FossilDirEntry RootDe = RootEntries[0];
            if ((RootDe.Mode & FossilFormat.ModeDir) == 0)
                throw new InvalidOperationException("Fossil root is not a directory");

            var Root = new Node
            {
                Name = "/",
                Path = "",
                IsDir = true,
                Qid = RootDe.Qid,
                User = ParseOwner(RootDe.Uid),
                Group = ParseOwner(RootDe.Gid),
                Mode = RootDe.Mode & FossilFormat.ModeDirBits,
                MTime = RootDe.MTime,
                CTime = RootDe.CTime,
                ATime = RootDe.ATime,
                Size = 0
            };
            if (Root.Qid == 0)
                Complete = false;
            SeenQids.Add(Root.Qid);
            Nodes[""] = Root;
            LoadDirectory(Root, SourceEntry, MetaEntry, 0);
            return Root;
        }

        private void LoadDirectory(Node Dir, FossilEntry SourceEntry,
            FossilEntry MetaEntry, int Depth)
        {
            if (Depth > MaxDepth)
            {
                Complete = false;
                return;
            }
            if (!TryReadMetaEntries(MetaEntry, out List<FossilDirEntry> Entries))
            {
                Complete = false;
                return;
            }
            if (!TryReadStreamBlocks(SourceEntry, out List<byte[]> SourceBlocks))
            {
                Complete = false;
                return;
            }
            if ((SourceEntry.DSize < FossilFormat.EntrySize) ||
                (SourceEntry.DSize > BlockSize))
            {
                Complete = false;
                return;
            }
            int PerBlock = SourceEntry.DSize / FossilFormat.EntrySize;
            int Slots = FossilFormat.DirStreamSlots(SourceEntry.Size, SourceEntry.DSize);
            if (Slots < 0)
            {
                Complete = false;
                return;
            }
            var Referenced = new bool[Slots];

            bool GetSlot(uint Index, out FossilEntry Entry)
            {
                Entry = null;
                if (Index >= (uint)Slots)
                    return false;
                int BlockIndex = (int)(Index / (uint)PerBlock);
                int Slot = (int)(Index % (uint)PerBlock);
                if (BlockIndex >= SourceBlocks.Count)
                    return false;
                return FossilFormat.TryReadEntry(SourceBlocks[BlockIndex], Slot, out Entry);
            }

            foreach (FossilDirEntry De in Entries)
            {
                if (String.IsNullOrEmpty(De.Elem) || (De.Elem == ".") ||
                    (De.Elem == "..") || (De.Elem.IndexOf('/') >= 0) ||
                    (De.Elem.IndexOf('\0') >= 0))
                {
                    Complete = false;
                    continue;
                }
                string Path = (Dir.Path.Length == 0) ? De.Elem : Dir.Path + "/" + De.Elem;
                if (Nodes.ContainsKey(Path))
                {
                    Complete = false;
                    continue;
                }
                if ((De.Qid == 0) || !SeenQids.Add(De.Qid))
                {
                    Complete = false;
                    continue;
                }
                if (De.Entry >= (uint)Slots)
                {
                    Complete = false;
                    continue;
                }
                Referenced[De.Entry] = true;
                if (!GetSlot(De.Entry, out FossilEntry ChildSource) ||
                    !ChildSource.IsActive || (ChildSource.Gen != De.Gen))
                {
                    Complete = false;
                    continue;
                }
                bool IsDir = (De.Mode & FossilFormat.ModeDir) != 0;
                if (ChildSource.IsDir != IsDir)
                {
                    Complete = false;
                    continue;
                }

                var Child = new Node
                {
                    Name = De.Elem,
                    Path = Path,
                    IsDir = IsDir,
                    Qid = De.Qid,
                    User = ParseOwner(De.Uid),
                    Group = ParseOwner(De.Gid),
                    Mode = De.Mode & FossilFormat.ModeDirBits,
                    MTime = De.MTime,
                    CTime = De.CTime,
                    ATime = De.ATime,
                    FileEntry = ChildSource
                };

                if (IsDir)
                {
                    if (De.MEntry >= (uint)Slots)
                    {
                        Complete = false;
                        continue;
                    }
                    Referenced[De.MEntry] = true;
                    if (!GetSlot(De.MEntry, out FossilEntry ChildMeta) ||
                        !ChildMeta.IsActive || ChildMeta.IsDir ||
                        (ChildMeta.Gen != De.MGen))
                    {
                        Complete = false;
                        continue;
                    }
                    Child.Size = 0;
                    Dir.Children.Add(Child);
                    Nodes[Path] = Child;
                    LoadDirectory(Child, ChildSource, ChildMeta, Depth + 1);
                }
                else
                {
                    Child.Size = ChildSource.Size;
                    Dir.Children.Add(Child);
                    Nodes[Path] = Child;
                }
            }

            for (int I = 0; I < Slots; I++)
            {
                if (Referenced[I])
                    continue;
                if ((I / PerBlock < SourceBlocks.Count) &&
                    FossilFormat.TryReadEntry(SourceBlocks[I / PerBlock],
                        I % PerBlock, out FossilEntry Unused) &&
                    Unused.IsActive)
                    Complete = false;
            }
        }

        private bool TryReadMetaEntries(FossilEntry Meta, out List<FossilDirEntry> Entries)
        {
            Entries = new List<FossilDirEntry>();
            if (Meta.Size == 0)
                return true;
            if (!TryReadStreamBlocks(Meta, out List<byte[]> Blocks))
                return false;
            if ((Meta.DSize < 256) || (Meta.DSize > BlockSize))
                return false;

            foreach (byte[] RawBlock in Blocks)
            {
                byte[] Block = new byte[Meta.DSize];
                Array.Copy(RawBlock, 0, Block, 0, Meta.DSize);
                if (FossilFormat.ReadU32(Block, 0) != (uint)FossilFormat.MetaMagic)
                    return false;
                int Size = FossilFormat.ReadU16(Block, 4);
                int Free = FossilFormat.ReadU16(Block, 6);
                int MaxIndex = FossilFormat.ReadU16(Block, 8);
                int NIndex = FossilFormat.ReadU16(Block, 10);
                if ((NIndex > MaxIndex) || (Size > Meta.DSize) ||
                    (Size < FossilFormat.MetaHeaderSize + MaxIndex * FossilFormat.MetaIndexSize))
                    return false;
                int Omin = FossilFormat.MetaHeaderSize +
                    MaxIndex * FossilFormat.MetaIndexSize;

                var Offsets = new List<(int Offset, int Length)>();
                int SumEnd = Omin;
                for (int I = 0; I < NIndex; I++)
                {
                    int IdxOff = FossilFormat.MetaHeaderSize +
                        I * FossilFormat.MetaIndexSize;
                    int Off = FossilFormat.ReadU16(Block, IdxOff);
                    int Len = FossilFormat.ReadU16(Block, IdxOff + 2);
                    if ((Len < 8) || (Off < Omin) || (Off + Len > Size))
                        return false;
                    Offsets.Add((Off, Len));
                }
                // chkMetaBlock requires chunks to be contiguous in offset order.
                Offsets.Sort((A, B) => A.Offset.CompareTo(B.Offset));
                foreach (var Chunk in Offsets)
                {
                    if (Chunk.Offset != SumEnd)
                        return false;
                    SumEnd += Chunk.Length;
                }
                if ((SumEnd != Size) || (Size - SumEnd != Free))
                    return false;

                for (int I = 0; I < NIndex; I++)
                {
                    int IdxOff = FossilFormat.MetaHeaderSize +
                        I * FossilFormat.MetaIndexSize;
                    int Off = FossilFormat.ReadU16(Block, IdxOff);
                    int Len = FossilFormat.ReadU16(Block, IdxOff + 2);
                    if (!FossilFormat.TryUnpackDirEntry(Block, Off, Len,
                            out FossilDirEntry De))
                        return false;
                    Entries.Add(De);
                }
            }
            return true;
        }

        private bool TryReadStreamBlocks(FossilEntry Entry,
            out List<byte[]> LeafBlocks)
        {
            LeafBlocks = new List<byte[]>();
            if (!Entry.IsActive)
                return false;
            if (Entry.Size == 0)
                return true;
            if (!Entry.IsLocal)
                return false; // archived Venti-only stream
            if ((Entry.PSize < 256) || (Entry.PSize > BlockSize) ||
                (Entry.DSize < 256) || (Entry.DSize > BlockSize))
                return false;
            int Np = Entry.PSize / FossilFormat.ScoreSize;
            if (Np < 1)
                return false;
            ulong LeafCount = (Entry.Size + (ulong)Entry.DSize - 1) /
                (ulong)Entry.DSize;
            if (LeafCount > (ulong)Int32.MaxValue)
                return false;
            if (!CanAddressLeaves(Entry.Depth, Np, LeafCount))
                return false;
            if (!FossilFormat.TryGlobalToLocal(Entry.Score, out uint RootAddr) ||
                (RootAddr == FossilFormat.NilBlock))
                return false;

            int BaseType = FossilFormat.BaseType(Entry);
            for (int Leaf = 0; Leaf < (int)LeafCount; Leaf++)
            {
                uint Addr = RootAddr;
                for (int Level = Entry.Depth; Level >= 1; Level--)
                {
                    if (!ReadDataBlock(Addr, BaseType | Level, Entry.Tag,
                            out byte[] Pointer))
                        return false;
                    ulong Div = Pow(Np, Level - 1);
                    int Slot = (int)(((ulong)Leaf / Div) % (ulong)Np);
                    byte[] Score = new byte[FossilFormat.ScoreSize];
                    Array.Copy(Pointer, Slot * FossilFormat.ScoreSize, Score, 0,
                        FossilFormat.ScoreSize);
                    if (!FossilFormat.TryGlobalToLocal(Score, out Addr) ||
                        (Addr == FossilFormat.NilBlock))
                        return false;
                }
                if (!ReadDataBlock(Addr, BaseType, Entry.Tag, out byte[] LeafBlock))
                    return false;
                LeafBlocks.Add(LeafBlock);
            }
            return true;
        }

        private bool TryReadStreamData(FossilEntry Entry, out byte[] Content)
        {
            Content = null;
            if (Entry.Size == 0)
            {
                Content = Array.Empty<byte>();
                return true;
            }
            if (!TryReadStreamBlocks(Entry, out List<byte[]> Blocks))
                return false;
            if (Entry.Size > Int32.MaxValue)
                return false;
            Content = new byte[(int)Entry.Size];
            int Written = 0;
            foreach (byte[] Block in Blocks)
            {
                int Count = Math.Min(Entry.DSize, Content.Length - Written);
                if (Count <= 0)
                    break;
                Array.Copy(Block, 0, Content, Written, Count);
                Written += Count;
            }
            return Written == Content.Length;
        }

        private bool TryReadSuper(out FossilSuper Super)
        {
            Super = null;
            long Off = (long)Header.Super * BlockSize;
            if ((Off < 0) || (Off + BlockSize > Data.LongLength))
                return false;
            var Raw = new byte[FossilFormat.SuperSize];
            Array.Copy(Data, Off, Raw, 0, Raw.Length);
            return FossilFormat.TryReadSuper(Raw, out Super);
        }

        private bool ReadDataBlock(uint Addr, int ExpectedType, uint ExpectedTag,
            out byte[] Block)
        {
            Block = null;
            if ((Addr >= (uint)DataBlocks) ||
                !TryReadLabel(Addr, out FossilLabel Label))
                return false;
            if ((Label.State == FossilFormat.BsFree) ||
                (Label.State == FossilFormat.BsBad) ||
                ((Label.State & FossilFormat.BsAlloc) == 0))
                return false;
            if ((Label.Type != ExpectedType) || (Label.Tag != ExpectedTag))
                return false;
            long Off = ((long)Header.Data + Addr) * BlockSize;
            if ((Off < 0) || (Off + BlockSize > Data.LongLength))
                return false;
            Block = new byte[BlockSize];
            Array.Copy(Data, Off, Block, 0, BlockSize);
            return true;
        }

        private bool TryReadLabel(uint Addr, out FossilLabel Label)
        {
            return TryReadLabelStatic(Data, Header, Addr, out Label);
        }

        private static bool TryReadLabelStatic(byte[] Data, FossilHeader H,
            uint Addr, out FossilLabel Label)
        {
            Label = default;
            long DataBlocks = (long)H.End - H.Data;
            if (Addr >= (uint)DataBlocks)
                return false;
            int Lpb = H.BlockSize / FossilFormat.LabelSize;
            long BlockIndex = Addr / (uint)Lpb;
            int Slot = (int)(Addr % (uint)Lpb);
            long Off = ((long)H.Label + BlockIndex) * H.BlockSize +
                (long)Slot * FossilFormat.LabelSize;
            if ((Off < 0) || (Off + FossilFormat.LabelSize > Data.LongLength))
                return false;
            byte State = Data[Off];
            byte Type = Data[Off + 1];
            uint Epoch = FossilFormat.ReadU32(Data, (int)Off + 2);
            uint EpochClose = FossilFormat.ReadU32(Data, (int)Off + 6);
            uint Tag = FossilFormat.ReadU32(Data, (int)Off + 10);
            if (Type > FossilFormat.BtMax)
                return false;
            if ((State != FossilFormat.BsBad) && (State != FossilFormat.BsFree))
            {
                if (((State & FossilFormat.BsAlloc) == 0) ||
                    ((State & ~FossilFormat.BsMask) != 0))
                    return false;
                if ((State & FossilFormat.BsClosed) != 0)
                {
                    if (EpochClose == FossilFormat.NilBlock)
                        return false;
                }
                else if (EpochClose != FossilFormat.NilBlock)
                    return false;
            }
            Label = new FossilLabel
            {
                State = State, Type = Type, Epoch = Epoch,
                EpochClose = EpochClose, Tag = Tag
            };
            return true;
        }

        private static bool CanAddressLeaves(int Depth, int Np, ulong LeafCount)
        {
            if (LeafCount == 0)
                return true;
            if (Depth < 0 || Depth > 7)
                return false;
            ulong Capacity = 1;
            for (int I = 0; I < Depth; I++)
            {
                if (Capacity > UInt64.MaxValue / (ulong)Np)
                    return true;
                Capacity *= (ulong)Np;
            }
            return LeafCount <= Capacity;
        }

        private static ulong Pow(int Base, int Exp)
        {
            ulong Result = 1;
            for (int I = 0; I < Exp; I++)
                Result *= (ulong)Base;
            return Result;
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
            return Nodes.TryGetValue(Normalized, out Node N) ? N : null;
        }

        private static uint ParseOwner(string Value)
        {
            if (String.IsNullOrEmpty(Value))
                return 0;
            if (String.Equals(Value, "adm", StringComparison.Ordinal))
                return 0;
            if (UInt32.TryParse(Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out uint Id))
                return Id;
            return 0;
        }
    }
}
