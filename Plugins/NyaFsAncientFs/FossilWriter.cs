using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh Plan 9 Fossil volume (epoch 1, local blocks only) in the
    /// same layout as the reference flfmt formatter: header at 128 KiB, one
    /// superblock, a 14-byte-per-block label area, local BtData/BtDir blocks
    /// with 40-byte entries and Venti-style score pointer trees, MetaBlock
    /// directory blocks containing version-9 DirEntry records, and the root
    /// wrapper with the root source/meta streams and root metadata stream.
    /// </summary>
    public sealed class FossilWriter : Writer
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
            public byte[] Content = Array.Empty<byte>();
            public readonly List<Node> Children = new List<Node>();
            public WStream SourceStream;
            public WStream MetaStream;
            public WStream DataStream;
            public uint SlotEntry;
            public uint SlotMeta;
        }

        private sealed class WStream
        {
            public const int KindFileData = 0;
            public const int KindMeta = 1;
            public const int KindDirSource = 2;

            public int Kind;
            public Node Owner;
            public ulong Size;
            public int Tag;
            public int Depth;
            public int LeafCount;
            public int Np;
            public int PSize;
            public int DSize;
            public byte[] FileContent;
            public readonly List<byte[]> MetaBlocks = new List<byte[]>();
            public readonly List<WStream> Slots = new List<WStream>();
            public readonly List<List<uint>> LevelAddrs = new List<List<uint>>();
            public uint RootAddr;
            public FossilEntry Descriptor;

            public bool IsDirType => Kind == KindDirSource;
            public int BaseType => IsDirType ? FossilFormat.BtDir : FossilFormat.BtData;
        }

        private sealed class Plan
        {
            public int BlockSize;
            public int PSize;
            public int Np;
            public int Epb;
            public int NBlock;
            public FossilHeader Header;
            public Node Root;
            public WStream RootParentMeta;
            public WStream RootWrap;
            public readonly List<WStream> Streams = new List<WStream>();
            public ulong NextQid;
            public string SuperLabel = "vfs";
            public uint NextTag = FossilFormat.UserTag;
            public long NextAddr;
            public uint HolderAddr;
            public readonly Dictionary<uint, (byte Type, uint Tag)> Labels =
                new Dictionary<uint, (byte Type, uint Tag)>();
        }

        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs) => TryPlan(Fs, out _);

        private static bool TryParseLong(string Value, out long Result) =>
            Int64.TryParse((Value ?? "").Trim(), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out Result);

        private static string OwnerName(uint Value) =>
            Value.ToString(CultureInfo.InvariantCulture);

        private static uint ToUnix(DateTime Modified, DateTime Created)
        {
            DateTime T = (Modified != DateTime.MinValue) ? Modified : Created;
            return FossilFormat.ToUnix(T);
        }

        private static uint ToUnixCreated(DateTime Created, DateTime Modified)
        {
            DateTime T = (Created > DateTime.UnixEpoch) ? Created : Modified;
            return FossilFormat.ToUnix(T);
        }

        private static bool TryPlan(LinuxFilesystem Fs, out Plan Plan)
        {
            Plan = null;
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            string BufText = Fs.GetFilesystemOption("fossil", "blocksize",
                FossilFormat.DefaultBlockSize.ToString(CultureInfo.InvariantCulture));
            if (!TryParseLong(BufText, out long BlockSizeLong))
                return false;
            if ((BlockSizeLong < FossilFormat.MinBlockSize) ||
                (BlockSizeLong > FossilFormat.MaxBlockSize) ||
                ((BlockSizeLong & 511) != 0))
                return false;
            int BlockSize = (int)BlockSizeLong;
            int PSize = (BlockSize / FossilFormat.EntrySize) * FossilFormat.EntrySize;
            int Np = PSize / FossilFormat.ScoreSize;
            int Epb = BlockSize / FossilFormat.EntrySize;
            if ((Np < 1) || (Epb < 1))
                return false;

            string BlocksText = Fs.GetFilesystemOption("fossil", "blocks", "0");
            if (!TryParseLong(BlocksText, out long OptionBlocks) || (OptionBlocks < 0))
                return false;

            string Label = Fs.GetFilesystemOption("fossil", "label", "vfs") ?? "vfs";
            if (Label.IndexOf('\0') >= 0)
                return false;
            if (Encoding.UTF8.GetByteCount(Label) > 127)
                return false;

            var P = new Plan
            {
                BlockSize = BlockSize,
                PSize = PSize,
                Np = Np,
                Epb = Epb,
                SuperLabel = Label
            };

            var Root = new Node
            {
                Name = "/",
                Path = "",
                IsDir = true,
                Qid = 1,
                User = Fs.Fs.Root.User,
                Group = Fs.Fs.Root.Group,
                Mode = Fs.Fs.Root.Mode & 0x1FF,
                MTime = ToUnix(Fs.Fs.Root.Modified, Fs.Fs.Root.Created),
                ATime = ToUnix(Fs.Fs.Root.Modified, Fs.Fs.Root.Created),
                CTime = ToUnixCreated(Fs.Fs.Root.Created, Fs.Fs.Root.Modified)
            };
            Root.SourceStream = new WStream
            {
                Kind = WStream.KindDirSource, Owner = Root,
                PSize = PSize, DSize = BlockSize, Np = Np
            };
            Root.MetaStream = new WStream
            {
                Kind = WStream.KindMeta, Owner = Root,
                PSize = PSize, DSize = BlockSize, Np = Np
            };
            P.Root = Root;
            ulong NextQid = 2;
            if (!TryBuildChildren(Fs.Fs.Root, Root, 0, P, ref NextQid))
                return false;
            if (!PrepareDirectory(P, Root, 0))
                return false;
            P.NextQid = NextQid;

            P.RootParentMeta = new WStream
            {
                Kind = WStream.KindMeta, Owner = Root,
                PSize = PSize, DSize = BlockSize, Np = Np
            };
            var RootDe = new FossilDirEntry
            {
                Elem = "root",
                Entry = 0, Gen = 0, MEntry = 1, MGen = 0,
                Qid = Root.Qid,
                Uid = OwnerName(Root.User),
                Gid = OwnerName(Root.Group),
                Mid = OwnerName(Root.User),
                MTime = Root.MTime, MCount = 0,
                CTime = Root.CTime, ATime = Root.ATime,
                Mode = FossilFormat.ModeDir | Root.Mode
            };
            if (!PackMetaBlocks(new List<FossilDirEntry> { RootDe }, BlockSize,
                    out List<byte[]> RootMetaBlocks))
                return false;
            P.RootParentMeta.MetaBlocks.AddRange(RootMetaBlocks);
            P.RootParentMeta.Size = (ulong)P.RootParentMeta.MetaBlocks.Count * (ulong)BlockSize;
            P.RootWrap = new WStream
            {
                Kind = WStream.KindDirSource, Owner = Root,
                PSize = PSize, DSize = BlockSize, Np = Np
            };
            P.RootWrap.Slots.Add(Root.SourceStream);
            P.RootWrap.Slots.Add(Root.MetaStream);
            P.RootWrap.Slots.Add(P.RootParentMeta);
            P.RootWrap.Size = FossilFormat.DirStreamSize(3, BlockSize);

            CollectStreams(P, Root, P.Streams);
            P.Streams.Insert(0, P.RootParentMeta);
            P.Streams.Add(P.RootWrap);

            long RequiredBlocks = 1; // root holder block
            foreach (WStream S in P.Streams)
            {
                if (S.Size == 0)
                {
                    S.Tag = 0;
                    S.Depth = 0;
                    S.LeafCount = 0;
                    continue;
                }
                if (S.Size > (ulong)Int32.MaxValue)
                    return false;
                if ((P.NextTag == 0) || ((uint)P.NextTag < FossilFormat.UserTag))
                    return false;
                S.Tag = (int)P.NextTag++;
                S.Depth = FossilFormat.SizeToDepth(S.Size, P.PSize, P.BlockSize);
                if (S.Depth > 7)
                    return false;
                S.LeafCount = (int)((S.Size + (ulong)S.DSize - 1) / (ulong)S.DSize);
                if ((S.LeafCount <= 0) ||
                    !CanAddressLeaves(S.Depth, S.Np, (ulong)S.LeafCount))
                    return false;
                long Count = S.LeafCount;
                RequiredBlocks += Count;
                for (int L = 1; L <= S.Depth; L++)
                {
                    Count = (Count + S.Np - 1) / S.Np;
                    RequiredBlocks += Count;
                }
            }

            long? ExplicitBlocks = null;
            if (Fs.FsSize > 0)
            {
                if ((Fs.FsSize % BlockSize) != 0)
                    return false;
                long SizeBlocks = Fs.FsSize / BlockSize;
                if (SizeBlocks < 3)
                    return false;
                if ((OptionBlocks > 0) && (OptionBlocks != SizeBlocks))
                    return false;
                ExplicitBlocks = SizeBlocks;
            }
            else if (OptionBlocks > 0)
            {
                ExplicitBlocks = OptionBlocks;
            }

            FossilHeader Header = null;
            long NBlock = 0;
            if (ExplicitBlocks.HasValue)
            {
                NBlock = ExplicitBlocks.Value;
                if ((NBlock > Int32.MaxValue) ||
                    (NBlock * (long)BlockSize > Int32.MaxValue))
                    return false;
                if (!TryPartition(BlockSize, NBlock, out Header))
                    return false;
                if (Header.DataBlocks < RequiredBlocks)
                    return false;
            }
            else
            {
                long Slack = Math.Max(8L, RequiredBlocks / 16L);
                long MinSanity = ((long)FossilFormat.HeaderOffset * 10L) / BlockSize;
                long Candidate = Math.Max(3L, MinSanity);
                bool Found = false;
                for (long Iter = 0; Iter < 1000000; Iter++, Candidate++)
                {
                    if ((Candidate * (long)BlockSize) > Int32.MaxValue)
                        break;
                    if (!TryPartition(BlockSize, Candidate, out FossilHeader H))
                        continue;
                    if (H.DataBlocks >= RequiredBlocks + Slack)
                    {
                        NBlock = Candidate;
                        Header = H;
                        Found = true;
                        break;
                    }
                }
                if (!Found)
                    return false;
            }
            P.NBlock = (int)NBlock;
            P.Header = Header;

            if (!TryAllocate(P))
                return false;
            Plan = P;
            return true;
        }

        private static bool TryBuildChildren(Dir Source, Node Parent, int Depth,
            Plan P, ref ulong NextQid)
        {
            if (Depth > MaxDepth)
                return false;
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Source.Items)
            {
                if (Item == null)
                    return false;
                string Name = Item.ShortFilename ?? "";
                if (!IsValidName(Name))
                    return false;
                if (!Names.Add(Name))
                    return false;
                if ((NextQid == 0) || (NextQid == UInt64.MaxValue))
                    return false;

                var Node = new Node
                {
                    Name = Name,
                    Path = (Parent.Path.Length == 0) ? Name : Parent.Path + "/" + Name,
                    Qid = NextQid++,
                    User = Item.User,
                    Group = Item.Group,
                    Mode = Item.Mode & 0x1FF,
                    MTime = ToUnix(Item.Modified, Item.Created),
                    ATime = ToUnix(Item.Modified, Item.Created),
                    CTime = ToUnixCreated(Item.Created, Item.Modified)
                };

                if (Item.ItemType == FilesystemItemType.Directory)
                {
                    if (!(Item is Dir DirItem))
                        return false;
                    Node.IsDir = true;
                    Node.SourceStream = new WStream
                    {
                        Kind = WStream.KindDirSource, Owner = Node,
                        PSize = P.PSize, DSize = P.BlockSize, Np = P.Np
                    };
                    Node.MetaStream = new WStream
                    {
                        Kind = WStream.KindMeta, Owner = Node,
                        PSize = P.PSize, DSize = P.BlockSize, Np = P.Np
                    };
                    if (!TryBuildChildren(DirItem, Node, Depth + 1, P, ref NextQid))
                        return false;
                }
                else if (Item.ItemType == FilesystemItemType.File)
                {
                    if (!(Item is File FileItem))
                        return false;
                    Node.IsDir = false;
                    Node.Content = FileItem.Content ?? Array.Empty<byte>();
                    Node.DataStream = new WStream
                    {
                        Kind = WStream.KindFileData, Owner = Node,
                        PSize = P.PSize, DSize = P.BlockSize, Np = P.Np,
                        FileContent = Node.Content
                    };
                    Node.DataStream.Size = (ulong)Node.Content.Length;
                }
                else
                {
                    return false;
                }

                Parent.Children.Add(Node);
            }
            return true;
        }

        private static bool IsValidName(string Name)
        {
            if (String.IsNullOrEmpty(Name) || (Name == ".") || (Name == ".."))
                return false;
            if ((Name.IndexOf('/') >= 0) || (Name.IndexOf('\0') >= 0))
                return false;
            byte[] Bytes = Encoding.UTF8.GetBytes(Name);
            return (Bytes.Length > 0) && (Bytes.Length <= 4096);
        }

        private static FossilDirEntry MakeDirEntry(Node Child)
        {
            return new FossilDirEntry
            {
                Elem = Child.Name,
                Entry = Child.SlotEntry,
                Gen = 0,
                MEntry = Child.IsDir ? Child.SlotMeta : 0,
                MGen = 0,
                Qid = Child.Qid,
                Uid = OwnerName(Child.User),
                Gid = OwnerName(Child.Group),
                Mid = OwnerName(Child.User),
                MTime = Child.MTime,
                MCount = 0,
                CTime = Child.CTime,
                ATime = Child.ATime,
                Mode = (Child.IsDir ? FossilFormat.ModeDir : 0u) | Child.Mode
            };
        }

        private static bool PrepareDirectory(Plan P, Node Dir, int Depth)
        {
            if (Depth > MaxDepth)
                return false;
            var Slots = new List<WStream>();
            var Entries = new List<FossilDirEntry>();
            uint Slot = 0;
            foreach (Node Child in Dir.Children)
            {
                Child.SlotEntry = Slot;
                if (Child.IsDir)
                {
                    Slots.Add(Child.SourceStream);
                    Slot++;
                    Child.SlotMeta = Slot;
                    Slots.Add(Child.MetaStream);
                    Slot++;
                }
                else
                {
                    Slots.Add(Child.DataStream);
                    Slot++;
                }
                Entries.Add(MakeDirEntry(Child));
            }
            Dir.SourceStream.Slots.AddRange(Slots);
            if (Slots.Count > 0)
                Dir.SourceStream.Size = FossilFormat.DirStreamSize(Slots.Count, P.BlockSize);
            else
                Dir.SourceStream.Size = 0;
            if (!PackMetaBlocks(Entries, P.BlockSize, out List<byte[]> Blocks))
                return false;
            Dir.MetaStream.MetaBlocks.AddRange(Blocks);
            Dir.MetaStream.Size = (ulong)Blocks.Count * (ulong)P.BlockSize;

            foreach (Node Child in Dir.Children)
                if (Child.IsDir && !PrepareDirectory(P, Child, Depth + 1))
                    return false;
            return true;
        }

        private static bool PackMetaBlocks(List<FossilDirEntry> Entries, int BlockSize,
            out List<byte[]> Blocks)
        {
            Blocks = new List<byte[]>();
            var Sorted = new List<(byte[] ElemBytes, FossilDirEntry Entry)>(Entries.Count);
            foreach (FossilDirEntry De in Entries)
                Sorted.Add((Encoding.UTF8.GetBytes(De.Elem), De));
            Sorted.Sort((A, B) => FossilFormat.CompareBytes(A.ElemBytes, B.ElemBytes));

            int Index = 0;
            while (Index < Sorted.Count)
            {
                int Start = Index;
                int Count = 0;
                long DataBytes = 0;
                while (Index < Sorted.Count)
                {
                    int EntrySize = FossilFormat.DirEntrySize(Sorted[Index].Entry);
                    int NewCount = Count + 1;
                    long Needed = FossilFormat.MetaHeaderSize +
                        (long)NewCount * FossilFormat.MetaIndexSize +
                        DataBytes + EntrySize;
                    if (Needed > BlockSize)
                        break;
                    DataBytes += EntrySize;
                    Count = NewCount;
                    Index++;
                }
                if (Count == 0)
                    return false;

                byte[] Block = new byte[BlockSize];
                int DataOffset = FossilFormat.MetaHeaderSize +
                    Count * FossilFormat.MetaIndexSize;
                int Position = DataOffset;
                for (int I = 0; I < Count; I++)
                {
                    int BytesWritten;
                    if (!FossilFormat.TryPackDirEntry(Sorted[Start + I].Entry,
                            Block, Position, out BytesWritten))
                        return false;
                    FossilFormat.WriteU16(Block,
                        FossilFormat.MetaHeaderSize + I * FossilFormat.MetaIndexSize,
                        (ushort)Position);
                    FossilFormat.WriteU16(Block,
                        FossilFormat.MetaHeaderSize + I * FossilFormat.MetaIndexSize + 2,
                        (ushort)BytesWritten);
                    Position += BytesWritten;
                }
                FossilFormat.WriteU32(Block, 0, (uint)FossilFormat.MetaMagic);
                FossilFormat.WriteU16(Block, 4, (ushort)Position);
                FossilFormat.WriteU16(Block, 6, 0);
                FossilFormat.WriteU16(Block, 8, (ushort)Count);
                FossilFormat.WriteU16(Block, 10, (ushort)Count);
                Blocks.Add(Block);
            }
            return true;
        }

        private static void CollectStreams(Plan P, Node Dir, List<WStream> Streams)
        {
            Streams.Add(Dir.SourceStream);
            Streams.Add(Dir.MetaStream);
            foreach (Node Child in Dir.Children)
            {
                if (Child.IsDir)
                    CollectStreams(P, Child, Streams);
                else
                    Streams.Add(Child.DataStream);
            }
        }

        private static bool CanAddressLeaves(int Depth, int Np, ulong LeafCount)
        {
            if (LeafCount == 0)
                return true;
            ulong Capacity = 1;
            for (int I = 0; I < Depth; I++)
            {
                if (Capacity > UInt64.MaxValue / (ulong)Np)
                    return true;
                Capacity *= (ulong)Np;
            }
            return LeafCount <= Capacity;
        }

        private static bool TryPartition(int BlockSize, long NBlock,
            out FossilHeader Header)
        {
            Header = null;
            if ((BlockSize < FossilFormat.MinBlockSize) ||
                (BlockSize > FossilFormat.MaxBlockSize) ||
                ((BlockSize & 511) != 0) || (NBlock < 4) ||
                (NBlock > Int32.MaxValue))
                return false;
            long MinSanity = ((long)FossilFormat.HeaderOffset * 10L) / BlockSize;
            if (NBlock < MinSanity)
                return false;
            long Super = FossilFormat.HeaderOffset / BlockSize + 2;
            long Label = Super + 1;
            if ((Super < 1) || (Label >= NBlock))
                return false;
            long Lpb = BlockSize / FossilFormat.LabelSize;
            long Nd = Lpb * (NBlock - Label) / (Lpb + 1);
            if (Nd < 1)
                return false;
            long NLabel = (Nd + Lpb - 1) / Lpb;
            long DataStart = Label + NLabel;
            long End = DataStart + Nd;
            if ((End > NBlock) || (DataStart >= End) ||
                (End > UInt32.MaxValue) || (DataStart > UInt32.MaxValue))
                return false;
            Header = new FossilHeader
            {
                BlockSize = BlockSize,
                Super = (uint)Super,
                Label = (uint)Label,
                Data = (uint)DataStart,
                End = (uint)End
            };
            return true;
        }

        private static bool TryAllocate(Plan P)
        {
            P.NextAddr = 0;
            foreach (WStream S in P.Streams)
            {
                if (S.LeafCount == 0)
                    continue;
                S.LevelAddrs.Clear();
                var Leaves = new List<uint>(S.LeafCount);
                for (int I = 0; I < S.LeafCount; I++)
                {
                    if (!AllocBlock(P, S.BaseType, (uint)S.Tag, out uint Addr))
                        return false;
                    Leaves.Add(Addr);
                }
                S.LevelAddrs.Add(Leaves);
                List<uint> Current = Leaves;
                for (int Level = 1; Level <= S.Depth; Level++)
                {
                    int ParentCount = (Current.Count + P.Np - 1) / P.Np;
                    var Parents = new List<uint>(ParentCount);
                    for (int I = 0; I < ParentCount; I++)
                    {
                        if (!AllocBlock(P, S.BaseType | Level, (uint)S.Tag,
                                out uint Addr))
                            return false;
                        Parents.Add(Addr);
                    }
                    S.LevelAddrs.Add(Parents);
                    Current = Parents;
                }
                S.RootAddr = S.LevelAddrs[S.Depth][0];
                S.Descriptor = new FossilEntry
                {
                    Gen = 0,
                    PSize = (ushort)P.PSize,
                    DSize = (ushort)P.BlockSize,
                    Flags = (byte)(FossilFormat.EntryActive |
                        (S.IsDirType ? FossilFormat.EntryDir : 0) |
                        FossilFormat.EntryLocal),
                    Depth = S.Depth,
                    Size = S.Size,
                    Tag = (uint)S.Tag,
                    Score = new byte[FossilFormat.ScoreSize]
                };
                FossilFormat.LocalToScore(S.Descriptor.Score, S.RootAddr);
            }
            foreach (WStream S in P.Streams)
            {
                if (S.Size != 0)
                    continue;
                S.Descriptor = new FossilEntry
                {
                    Gen = 0,
                    PSize = (ushort)P.PSize,
                    DSize = (ushort)P.BlockSize,
                    Flags = (byte)(FossilFormat.EntryActive |
                        (S.IsDirType ? FossilFormat.EntryDir : 0)),
                    Depth = 0,
                    Size = 0,
                    Tag = 0,
                    Score = (byte[])FossilFormat.ZeroScore.Clone()
                };
            }

            if (!AllocBlock(P, FossilFormat.BtDir, FossilFormat.RootTag,
                    out P.HolderAddr))
                return false;
            if (P.NextAddr > P.Header.DataBlocks)
                return false;
            return true;
        }

        private static bool AllocBlock(Plan P, int Type, uint Tag, out uint Addr)
        {
            Addr = 0;
            if (P.NextAddr >= P.Header.DataBlocks)
                return false;
            Addr = (uint)P.NextAddr++;
            P.Labels[Addr] = ((byte)Type, Tag);
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryPlan(Fs, out Plan P))
                throw new InvalidOperationException(
                    "Fossil cannot store this filesystem (only files and directories, " +
                    "valid UTF-8 names, valid options, and a volume large enough for " +
                    "all streams and metadata)");
            FsData = Render(P);
        }

        private static byte[] Render(Plan P)
        {
            int BlockSize = P.BlockSize;
            byte[] Image = new byte[checked(P.NBlock * BlockSize)];

            foreach (WStream S in P.Streams)
            {
                if (S.LeafCount == 0)
                    continue;
                RenderLeaves(P, Image, S);
                RenderPointers(P, Image, S);
            }

            // Root holder block (label RootTag) contains the root stream entry
            // at slot 0; super.active points at it.
            byte[] Holder = new byte[BlockSize];
            FossilFormat.WriteEntry(Holder, 0, P.RootWrap.Descriptor);
            CopyDataBlock(P, Image, P.HolderAddr, Holder);

            // Labels for all allocated data blocks.
            int Lpb = BlockSize / FossilFormat.LabelSize;
            foreach (var Pair in P.Labels)
            {
                uint Addr = Pair.Key;
                var Info = Pair.Value;
                long BlockIndex = Addr / (uint)Lpb;
                int Slot = (int)(Addr % (uint)Lpb);
                long Off = ((long)P.Header.Label + BlockIndex) * BlockSize +
                    (long)Slot * FossilFormat.LabelSize;
                Image[Off] = FossilFormat.BsAlloc;
                Image[Off + 1] = Info.Type;
                FossilFormat.WriteU32(Image, (int)Off + 2, 1); // epoch
                FossilFormat.WriteU32(Image, (int)Off + 6, FossilFormat.NilBlock);
                FossilFormat.WriteU32(Image, (int)Off + 10, Info.Tag);
            }

            // Disk header at byte offset 128 KiB.
            int HOff = FossilFormat.HeaderOffset;
            FossilFormat.WriteU32(Image, HOff + 0, FossilFormat.HeaderMagic);
            FossilFormat.WriteU16(Image, HOff + 4, FossilFormat.HeaderVersion);
            FossilFormat.WriteU16(Image, HOff + 6, (ushort)BlockSize);
            FossilFormat.WriteU32(Image, HOff + 8, P.Header.Super);
            FossilFormat.WriteU32(Image, HOff + 12, P.Header.Label);
            FossilFormat.WriteU32(Image, HOff + 16, P.Header.Data);
            FossilFormat.WriteU32(Image, HOff + 20, P.Header.End);

            // Superblock (one block at Header.Super).
            var Super = new FossilSuper
            {
                EpochLow = 1,
                EpochHigh = 1,
                Qid = P.NextQid,
                Active = P.HolderAddr,
                Next = FossilFormat.NilBlock,
                Current = FossilFormat.NilBlock,
                Last = (byte[])FossilFormat.ZeroScore.Clone(),
                Label = P.SuperLabel ?? "vfs"
            };
            byte[] SuperBlock = new byte[BlockSize];
            FossilFormat.WriteSuper(SuperBlock, Super);
            long SuperOff = (long)P.Header.Super * BlockSize;
            Array.Copy(SuperBlock, 0, Image, SuperOff,
                Math.Min(FossilFormat.SuperSize, BlockSize));

            return Image;
        }

        private static void RenderLeaves(Plan P, byte[] Image, WStream S)
        {
            int BlockSize = P.BlockSize;
            if (S.Kind == WStream.KindFileData)
            {
                for (int I = 0; I < S.LeafCount; I++)
                {
                    byte[] Block = new byte[BlockSize];
                    int Offset = I * BlockSize;
                    int Count = Math.Min(BlockSize, S.FileContent.Length - Offset);
                    if (Count > 0)
                        Array.Copy(S.FileContent, Offset, Block, 0, Count);
                    CopyDataBlock(P, Image, S.LevelAddrs[0][I], Block);
                }
                return;
            }
            if (S.Kind == WStream.KindMeta)
            {
                for (int I = 0; I < S.LeafCount; I++)
                {
                    byte[] Block = new byte[BlockSize];
                    if (I < S.MetaBlocks.Count)
                        Array.Copy(S.MetaBlocks[I], 0, Block, 0,
                            Math.Min(S.MetaBlocks[I].Length, BlockSize));
                    CopyDataBlock(P, Image, S.LevelAddrs[0][I], Block);
                }
                return;
            }
            // Directory source stream: 40-byte Entry records.
            for (int I = 0; I < S.LeafCount; I++)
            {
                byte[] Block = new byte[BlockSize];
                for (int Slot = 0; Slot < P.Epb; Slot++)
                {
                    int Index = I * P.Epb + Slot;
                    if (Index >= S.Slots.Count)
                        break;
                    WStream Child = S.Slots[Index];
                    if (Child.Descriptor == null)
                        throw new InvalidOperationException("Unallocated Fossil stream");
                    FossilFormat.WriteEntry(Block, Slot, Child.Descriptor);
                }
                CopyDataBlock(P, Image, S.LevelAddrs[0][I], Block);
            }
        }

        private static void RenderPointers(Plan P, byte[] Image, WStream S)
        {
            int BlockSize = P.BlockSize;
            int SlotsPerBlock = BlockSize / FossilFormat.ScoreSize;
            for (int Level = 1; Level <= S.Depth; Level++)
            {
                List<uint> Children = S.LevelAddrs[Level - 1];
                List<uint> Parents = S.LevelAddrs[Level];
                for (int Parent = 0; Parent < Parents.Count; Parent++)
                {
                    byte[] Block = new byte[BlockSize];
                    // All score slots are vtZeroScore (NilBlock) by default,
                    // including the slots past psize and the trailing slop.
                    for (int I = 0; I < SlotsPerBlock; I++)
                        Array.Copy(FossilFormat.ZeroScore, 0, Block,
                            I * FossilFormat.ScoreSize, FossilFormat.ScoreSize);
                    int BaseIndex = Parent * P.Np;
                    for (int I = 0; I < P.Np; I++)
                    {
                        int ChildIndex = BaseIndex + I;
                        if (ChildIndex >= Children.Count)
                            break;
                        byte[] Score = new byte[FossilFormat.ScoreSize];
                        FossilFormat.LocalToScore(Score, Children[ChildIndex]);
                        Array.Copy(Score, 0, Block, I * FossilFormat.ScoreSize,
                            FossilFormat.ScoreSize);
                    }
                    CopyDataBlock(P, Image, Parents[Parent], Block);
                }
            }
        }

        private static void CopyDataBlock(Plan P, byte[] Image, uint LocalAddr,
            byte[] Block)
        {
            long FileBlock = (long)P.Header.Data + LocalAddr;
            long Offset = FileBlock * P.BlockSize;
            Array.Copy(Block, 0, Image, Offset, P.BlockSize);
        }
    }
}
