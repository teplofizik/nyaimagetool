using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh clean NILFS2 (Linux log-structured filesystem, revision 2)
    /// volume. Writes a single-checkpoint log consisting of segment summary
    /// blocks, payload blocks and a super root, with DAT indirect translation,
    /// direct/B-tree inode block maps, checkpoint/ifile/segment-usage metadata,
    /// POSIX permissions, timestamps, symlinks, special files and hardlinks.
    /// </summary>
    public sealed class Nilfs2Writer : Writer
    {
        private enum WKind
        {
            File,
            Directory,
            SymLink,
            Char,
            Block,
            Fifo,
            Socket
        }

        private sealed class WNode
        {
            public bool IsRoot;
            public bool IsAlias;
            public WNode AliasTarget;
            public string Name = "";
            public byte[] NameBytes = Array.Empty<byte>();
            public WNode Parent;
            public WKind Kind;
            public uint Uid;
            public uint Gid;
            public uint Perm;
            public uint Major;
            public uint Minor;
            public ulong Ino;
            public ushort Links;
            public DateTime Ctime;
            public DateTime Mtime;
            public byte[] Data = Array.Empty<byte>();
            public byte[] Target = Array.Empty<byte>();
            public ulong Size;
            public List<byte[]> DataBlocks = new List<byte[]>();
            public readonly List<WNode> Children = new List<WNode>();
            public WNode Effective => AliasTarget ?? this;
            public ulong EffectiveIno => Effective.Ino;
        }

        private sealed class PBlock
        {
            public FilePlan Plan;
            public bool IsNode;
            public int DataKey;
            public int Level;
            public List<ChildRef> Children;
            public byte[] Content;
            public ulong VBlock;
            public int PhysBlock;
            public int PsegIndex;
        }

        private sealed class ChildRef
        {
            public ulong Key;
            public PBlock Block;
        }

        private sealed class FilePlan
        {
            public ulong Ino;
            public string Tag = "";
            public bool IsDat;
            public bool IsMetadata;
            public WNode Node;
            public List<PBlock> DataBlocks = new List<PBlock>();
            public List<PBlock> NodeBlocks = new List<PBlock>();
            public List<ChildRef> RootChildren;
            public int RootLevel;
            public byte[] Bmap = new byte[56];
            public byte[] RawInode;
            public int TotalBlocks => DataBlocks.Count + NodeBlocks.Count;
        }

        private sealed class PsegPlan
        {
            public int Index;
            public int PsegStart;
            public int NSumBlocks;
            public int SumBytes;
            public int NFinfo;
            public List<PBlock> Blocks = new List<PBlock>();
            public int NBlocks;
            public int SRBlock;
        }

        private sealed class LayoutResult
        {
            public int BlockSize;
            public int FirstDataBlock;
            public int BlocksPerSegment;
            public int NSegments;
            public List<FilePlan> Plans = new List<FilePlan>();
            public List<PsegPlan> Psegs = new List<PsegPlan>();
            public int Vnon;
        }

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private const string Prefix = "nilfs2";
        private const int BtreeMaxRootChildren = 3;
        private const int CpFileHeaderSize = 32;
        private const int SuFileHeaderSize = 24;
        private const int FsCreationDefaultPercentage = 5;

        private int BlockSize = 4096;
        private int BpsOption;
        private string LabelOption = "";
        private string UuidOption = "";
        private ulong FsCtime;

        private WNode Root;
        private readonly List<WNode> Canonicals = new List<WNode>();
        private readonly Dictionary<ulong, WNode> Hardlinks = new Dictionary<ulong, WNode>();
        private readonly Dictionary<ulong, byte[]> PlaceholderInodes = new Dictionary<ulong, byte[]>();
        private int NcmaxNonRoot;
        private ulong MaxIno;
        private uint CrcSeed;
        private byte[] UuidBytes = new byte[16];
        private byte[] LabelBytes = Array.Empty<byte>();

        // ------------------------------------------------------------ options / helpers
        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static DateTime PickCreated(FilesystemItem Item)
        {
            if ((Item.Created != DateTime.MinValue) && (Item.Created > UnixEpoch))
                return Item.Created;
            if ((Item.Modified != DateTime.MinValue) && (Item.Modified > UnixEpoch))
                return Item.Modified;
            return UnixEpoch;
        }

        private static DateTime PickModified(FilesystemItem Item)
        {
            if ((Item.Modified != DateTime.MinValue) && (Item.Modified > UnixEpoch))
                return Item.Modified;
            if ((Item.Created != DateTime.MinValue) && (Item.Created > UnixEpoch))
                return Item.Created;
            return UnixEpoch;
        }

        private static void ToUnix(DateTime Time, out ulong Sec, out uint Nsec)
        {
            Sec = 0;
            Nsec = 0;
            if (Time <= UnixEpoch)
                return;
            long Ticks = Time.ToUniversalTime().Ticks - UnixEpoch.Ticks;
            if (Ticks <= 0)
                return;
            Sec = (ulong)(Ticks / TimeSpan.TicksPerSecond);
            long Rest = Ticks % TimeSpan.TicksPerSecond;
            Nsec = (uint)Math.Min(999_999_999L, Rest * 100L);
        }

        private static ulong Align8(ulong Value) => (Value + 7) & ~7UL;

        private static byte[] EncodeUtf8(string Text) => Encoding.UTF8.GetBytes(Text ?? "");

        private void ParseOptions(LinuxFilesystem Fs)
        {
            string BsOpt = (Fs.GetFilesystemOption(Prefix, "block-size", "4096") ?? "4096").Trim();
            if (!Int32.TryParse(BsOpt, NumberStyles.Integer, CultureInfo.InvariantCulture, out BlockSize) ||
                ((BlockSize != 1024) && (BlockSize != 2048) && (BlockSize != 4096)))
                throw new InvalidOperationException("NILFS2: block-size must be 1024, 2048 or 4096");
            string BpsText = (Fs.GetFilesystemOption(Prefix, "blocks-per-segment", "0") ?? "0").Trim();
            if (!Int32.TryParse(BpsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out BpsOption) ||
                (BpsOption < 0))
                throw new InvalidOperationException("NILFS2: invalid blocks-per-segment option");
            if (BpsOption != 0)
            {
                if ((BpsOption < Nilfs2Format.MinSegmentBlocks) || !Nilfs2Format.IsPow2(BpsOption) ||
                    (BpsOption > 65536))
                    throw new InvalidOperationException(
                        "NILFS2: blocks-per-segment must be a power of two between 16 and 65536");
            }
            LabelOption = Fs.GetFilesystemOption(Prefix, "label", "") ?? "";
            LabelBytes = EncodeUtf8(LabelOption);
            if (LabelBytes.Length > 80)
                throw new InvalidOperationException("NILFS2: label is longer than 80 bytes");
            UuidOption = (Fs.GetFilesystemOption(Prefix, "uuid", "") ?? "").Trim();
            if (UuidOption.Length > 0)
                UuidBytes = ParseUuid(UuidOption);
            else
                UuidBytes = Guid.NewGuid().ToByteArray();
            byte[] SeedBytes = Guid.NewGuid().ToByteArray();
            CrcSeed = Nilfs2Format.ReadLe32(SeedBytes, 0);
            FsCtime = (ulong)Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            NcmaxNonRoot = (BlockSize - 16) / 16;
            if (NcmaxNonRoot < 4)
                throw new InvalidOperationException("NILFS2: block size is too small for B-tree nodes");
        }

        private static byte[] ParseUuid(string Text)
        {
            string Hex = Text.Replace("-", "").Trim();
            if (Hex.Length != 32)
                throw new InvalidOperationException("NILFS2: uuid must contain 32 hexadecimal digits");
            byte[] Result = new byte[16];
            for (int I = 0; I < 16; I++)
            {
                if (!Byte.TryParse(Hex.Substring(I * 2, 2), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out Result[I]))
                    throw new InvalidOperationException("NILFS2: invalid uuid");
            }
            return Result;
        }

        private static bool IsValidName(byte[] Name)
        {
            if ((Name == null) || (Name.Length == 0) || (Name.Length > 255))
                return false;
            if ((Name.Length == 1) && (Name[0] == (byte)'.'))
                return false;
            if ((Name.Length == 2) && (Name[0] == (byte)'.') && (Name[1] == (byte)'.'))
                return false;
            foreach (byte B in Name)
            {
                if ((B == 0) || (B == (byte)'/'))
                    return false;
            }
            return true;
        }

        private static uint TypeBits(WKind Kind)
        {
            switch (Kind)
            {
                case WKind.File: return Nilfs2Format.ModeFile;
                case WKind.Directory: return Nilfs2Format.ModeDir;
                case WKind.SymLink: return Nilfs2Format.ModeSymlink;
                case WKind.Char: return Nilfs2Format.ModeChar;
                case WKind.Block: return Nilfs2Format.ModeBlock;
                case WKind.Fifo: return Nilfs2Format.ModeFifo;
                case WKind.Socket: return Nilfs2Format.ModeSocket;
                default: return 0;
            }
        }

        private static uint FullMode(WNode Node)
        {
            WNode E = Node.Effective;
            return TypeBits(E.Kind) | (E.Perm & Nilfs2Format.ModeMask);
        }

        // ------------------------------------------------------------ tree conversion
        private WNode ConvertNode(FilesystemItem Item, WNode Parent, int Depth, HashSet<string> SiblingNames)
        {
            if (Depth > 64)
                throw new InvalidOperationException("NILFS2: directory tree is too deep");
            WKind Kind;
            byte[] Data = Array.Empty<byte>();
            byte[] Target = Array.Empty<byte>();
            uint Major = 0;
            uint Minor = 0;
            switch (Item.ItemType)
            {
                case FilesystemItemType.Directory:
                    Kind = WKind.Directory;
                    break;
                case FilesystemItemType.File:
                    Kind = WKind.File;
                    Data = ((NyaFs.Filesystem.Universal.Items.File)Item).Content ?? Array.Empty<byte>();
                    break;
                case FilesystemItemType.SymLink:
                    Kind = WKind.SymLink;
                    Target = EncodeUtf8(((NyaFs.Filesystem.Universal.Items.SymLink)Item).Target ?? "");
                    if ((Target.Length == 0) || (Target.Length > 512 * 1024))
                        throw new InvalidOperationException("NILFS2: invalid or too long symlink target");
                    break;
                case FilesystemItemType.Character:
                    {
                        Kind = WKind.Char;
                        var Dev = (NyaFs.Filesystem.Universal.Items.Char)Item;
                        Major = Dev.Major;
                        Minor = Dev.Minor;
                        break;
                    }
                case FilesystemItemType.Block:
                    {
                        Kind = WKind.Block;
                        var Dev = (NyaFs.Filesystem.Universal.Items.Block)Item;
                        Major = Dev.Major;
                        Minor = Dev.Minor;
                        break;
                    }
                case FilesystemItemType.Fifo:
                    Kind = WKind.Fifo;
                    break;
                case FilesystemItemType.Socket:
                    Kind = WKind.Socket;
                    break;
                default:
                    throw new InvalidOperationException("NILFS2: unsupported item type " + Item.ItemType);
            }
            if ((Item.Xattrs != null) && (Item.Xattrs.Count > 0))
                throw new InvalidOperationException("NILFS2: extended attributes are not written");

            string Name = Item.ShortFilename ?? "";
            byte[] NameBytes = EncodeUtf8(Name);
            if (!IsValidName(NameBytes))
                throw new InvalidOperationException("NILFS2: invalid filename '" + Name + "'");
            if (!SiblingNames.Add(Name))
                throw new InvalidOperationException("NILFS2: duplicate filename '" + Name + "'");

            var Node = new WNode
            {
                Name = Name,
                NameBytes = NameBytes,
                Parent = Parent,
                Kind = Kind,
                Uid = Item.User,
                Gid = Item.Group,
                Perm = Item.Mode & Nilfs2Format.ModeMask,
                Major = Major,
                Minor = Minor,
                Ctime = PickCreated(Item),
                Mtime = PickModified(Item),
                Data = Data,
                Target = Target,
                Size = Kind == WKind.File ? (ulong)Data.Length :
                       Kind == WKind.SymLink ? (ulong)Target.Length : 0
            };

            if ((Kind != WKind.Directory) && Item.HardlinkId.HasValue)
            {
                if (Hardlinks.TryGetValue(Item.HardlinkId.Value, out WNode Existing))
                {
                    if (Existing.Kind != Kind)
                        throw new InvalidOperationException("NILFS2: hardlink types differ");
                    Node.IsAlias = true;
                    Node.AliasTarget = Existing;
                    Node.Data = Array.Empty<byte>();
                    Node.Target = Array.Empty<byte>();
                    Node.Size = Existing.Size;
                    return Node;
                }
                Hardlinks[Item.HardlinkId.Value] = Node;
            }

            if (Kind == WKind.Directory)
            {
                var Dir = (NyaFs.Filesystem.Universal.Items.Dir)Item;
                var ChildNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (FilesystemItem ChildItem in Dir.Items)
                {
                    WNode Child = ConvertNode(ChildItem, Node, Depth + 1, ChildNames);
                    Node.Children.Add(Child);
                }
            }
            Canonicals.Add(Node);
            return Node;
        }

        private void BuildTree(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                throw new InvalidOperationException("NILFS2: empty filesystem tree");
            Root = new WNode
            {
                IsRoot = true,
                Kind = WKind.Directory,
                Uid = Fs.Fs.Root.User,
                Gid = Fs.Fs.Root.Group,
                Perm = Fs.Fs.Root.Mode & Nilfs2Format.ModeMask,
                Ctime = PickCreated(Fs.Fs.Root),
                Mtime = PickModified(Fs.Fs.Root)
            };
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (FilesystemItem Item in Fs.Fs.Root.Items)
                Root.Children.Add(ConvertNode(Item, Root, 0, Names));
        }

        private void AssignInodes()
        {
            Root.Ino = Nilfs2Format.RootInode;
            ulong Next = Nilfs2Format.FirstUserInode;
            foreach (WNode Node in Canonicals)
            {
                Node.Ino = Next++;
                if (Next > (1UL << 32))
                    throw new InvalidOperationException("NILFS2: too many inodes");
            }
            MaxIno = Math.Max(10UL, Canonicals.Count == 0 ? 10UL : Canonicals[Canonicals.Count - 1].Ino);
        }

        private IEnumerable<WNode> AllDirectories()
        {
            yield return Root;
            foreach (WNode Node in Canonicals)
            {
                if (Node.Kind == WKind.Directory)
                    yield return Node;
            }
        }

        private void CountLinks()
        {
            Root.Links = 2;
            foreach (WNode Node in Canonicals)
            {
                if (Node.Kind == WKind.Directory)
                    Node.Links = 2;
                else
                    Node.Links = 0;
            }
            foreach (WNode Dir in AllDirectories())
            {
                foreach (WNode Child in Dir.Children)
                {
                    WNode E = Child.Effective;
                    if (E.Kind == WKind.Directory)
                        Dir.Links++;
                    else
                        E.Links++;
                }
            }
            if (Root.Links >= 65000)
                throw new InvalidOperationException("NILFS2: too many directory links");
        }

        // ------------------------------------------------------------ user data blocks
        private List<byte[]> SplitContent(byte[] Content, int BlockSize)
        {
            var Result = new List<byte[]>();
            if ((Content == null) || (Content.Length == 0))
                return Result;
            int Count = (Content.Length + BlockSize - 1) / BlockSize;
            for (int I = 0; I < Count; I++)
            {
                byte[] B = new byte[BlockSize];
                int Copy = Math.Min(BlockSize, Content.Length - I * BlockSize);
                Buffer.BlockCopy(Content, I * BlockSize, B, 0, Copy);
                Result.Add(B);
            }
            return Result;
        }

        private sealed class DirEntryData
        {
            public ulong Ino;
            public byte Type;
            public byte[] Name;
        }

        private List<byte[]> BuildDirBlocks(WNode Dir)
        {
            var Entries = new List<DirEntryData>();
            Entries.Add(new DirEntryData { Ino = Dir.Ino, Type = Nilfs2Format.FtDir, Name = EncodeUtf8(".") });
            Entries.Add(new DirEntryData
            {
                Ino = Dir.IsRoot ? Root.Ino : Dir.Parent.Ino,
                Type = Nilfs2Format.FtDir,
                Name = EncodeUtf8("..")
            });
            foreach (WNode Child in Dir.Children)
            {
                WNode E = Child.Effective;
                Entries.Add(new DirEntryData
                {
                    Ino = E.Ino,
                    Type = Nilfs2Format.FileTypeFromMode(TypeBits(E.Kind)),
                    Name = Child.NameBytes
                });
            }
            var Blocks = new List<byte[]>();
            int Index = 0;
            while (Index < Entries.Count)
            {
                int End = Index;
                ulong Used = 0;
                while (End < Entries.Count)
                {
                    ulong Rec = Align8((ulong)12 + (ulong)Entries[End].Name.Length);
                    if ((Used + Rec > (ulong)BlockSize) && (End > Index))
                        break;
                    if (Rec > (ulong)BlockSize)
                        throw new InvalidOperationException("NILFS2: directory entry is too long");
                    Used += Rec;
                    End++;
                }
                byte[] Block = new byte[BlockSize];
                int Pos = 0;
                for (int J = Index; J < End; J++)
                {
                    DirEntryData E = Entries[J];
                    ulong Min = Align8((ulong)12 + (ulong)E.Name.Length);
                    ulong RecLen = (J == End - 1) ? (ulong)(BlockSize - Pos) : Min;
                    if ((ulong)Pos + RecLen > (ulong)BlockSize)
                        throw new InvalidOperationException("NILFS2: internal directory block overflow");
                    Nilfs2Format.WriteLe64(Block, Pos, E.Ino);
                    Nilfs2Format.WriteLe16(Block, Pos + 8,
                        RecLen == 65536 ? 0xFFFFu : (uint)RecLen);
                    Block[Pos + 10] = (byte)E.Name.Length;
                    Block[Pos + 11] = E.Type;
                    Buffer.BlockCopy(E.Name, 0, Block, Pos + 12, E.Name.Length);
                    Pos += (int)(J == End - 1 ? RecLen : Min);
                }
                Blocks.Add(Block);
                Index = End;
            }
            if (Blocks.Count == 0)
                Blocks.Add(new byte[BlockSize]);
            return Blocks;
        }

        private void PrepareUserData()
        {
            foreach (WNode Dir in AllDirectories())
            {
                Dir.DataBlocks = BuildDirBlocks(Dir);
                Dir.Size = (ulong)Dir.DataBlocks.Count * (ulong)BlockSize;
            }
            foreach (WNode Node in Canonicals)
            {
                if (Node.Kind == WKind.Directory)
                    continue;
                switch (Node.Kind)
                {
                    case WKind.File:
                        Node.DataBlocks = SplitContent(Node.Data, BlockSize);
                        Node.Size = (ulong)(Node.Data?.Length ?? 0);
                        break;
                    case WKind.SymLink:
                        Node.DataBlocks = SplitContent(Node.Target, BlockSize);
                        Node.Size = (ulong)Node.Target.Length;
                        break;
                    default:
                        Node.DataBlocks = new List<byte[]>();
                        Node.Size = 0;
                        break;
                }
            }
        }

        // ------------------------------------------------------------ plan / B-tree / palloc geometry
        private static int PallocGroupsPerDesc(int B) => B / 4;

        private static ulong PallocEntriesPerGroup(int B) => (ulong)B * 8UL;

        private static ulong PallocEntriesPerBlock(int B, int EntrySize) => (ulong)(B / EntrySize);

        private static ulong PallocBlocksPerGroup(int B, int EntrySize) =>
            (PallocEntriesPerGroup(B) + PallocEntriesPerBlock(B, EntrySize) - 1) /
            PallocEntriesPerBlock(B, EntrySize) + 1UL;

        private static void PallocLocation(int B, int EntrySize, ulong Nr,
            out ulong BlockOffset, out int EntryOffset)
        {
            ulong Epg = PallocEntriesPerGroup(B);
            ulong Epb = PallocEntriesPerBlock(B, EntrySize);
            ulong Group = Nr / Epg;
            ulong InGroup = Nr % Epg;
            ulong GroupsPerDesc = (ulong)(B / 4);
            ulong BlocksPerGroup = PallocBlocksPerGroup(B, EntrySize);
            ulong DescBlock = (Group / GroupsPerDesc) * (GroupsPerDesc * BlocksPerGroup + 1UL);
            ulong BitmapBlock = DescBlock + 1UL + (Group % GroupsPerDesc) * BlocksPerGroup;
            ulong EntryBlock = BitmapBlock + 1UL + InGroup / Epb;
            BlockOffset = EntryBlock;
            EntryOffset = (int)(InGroup % Epb) * EntrySize;
        }

        private static int PallocBlocksFor(int B, int EntrySize, ulong MaxEntry)
        {
            PallocLocation(B, EntrySize, MaxEntry, out ulong BlockOff, out _);
            return checked((int)BlockOff + 1);
        }

        private FilePlan CreatePlan(ulong Ino, string Tag, bool IsDat, bool IsMetadata, int DataCount, WNode Node)
        {
            var Plan = new FilePlan
            {
                Ino = Ino,
                Tag = Tag,
                IsDat = IsDat,
                IsMetadata = IsMetadata,
                Node = Node
            };
            for (int I = 0; I < DataCount; I++)
            {
                var B = new PBlock { Plan = Plan, DataKey = I, IsNode = false };
                if ((Node != null) && (I < Node.DataBlocks.Count))
                    B.Content = Node.DataBlocks[I];
                Plan.DataBlocks.Add(B);
            }
            BuildTreeNodes(Plan);
            return Plan;
        }

        private void BuildTreeNodes(FilePlan Plan)
        {
            Plan.RootChildren = null;
            Plan.RootLevel = 0;
            if (Plan.DataBlocks.Count <= 6)
                return;
            var Current = new List<ChildRef>(Plan.DataBlocks.Count);
            foreach (PBlock B in Plan.DataBlocks)
                Current.Add(new ChildRef { Key = (ulong)B.DataKey, Block = B });
            int Level = 1;
            while (true)
            {
                if (Current.Count <= BtreeMaxRootChildren)
                {
                    Plan.RootChildren = Current;
                    Plan.RootLevel = Level;
                    return;
                }
                var Next = new List<ChildRef>();
                int Pos = 0;
                while (Pos < Current.Count)
                {
                    int Count = Math.Min(NcmaxNonRoot, Current.Count - Pos);
                    var Node = new PBlock
                    {
                        Plan = Plan,
                        IsNode = true,
                        Level = Level,
                        Children = Current.GetRange(Pos, Count)
                    };
                    Plan.NodeBlocks.Add(Node);
                    Next.Add(new ChildRef { Key = Node.Children[0].Key, Block = Node });
                    Pos += Count;
                }
                Current = Next;
                Level++;
                if (Level >= 15)
                    throw new InvalidOperationException("NILFS2: file is too large for the B-tree");
            }
        }

        private int CalcCpDataBlocks()
        {
            int CpSize = Nilfs2Format.CheckpointSize;
            int FirstOffset = (CpFileHeaderSize + CpSize - 1) / CpSize;
            ulong EntriesPerBlock = (ulong)(BlockSize / CpSize);
            ulong Index = 1UL + (ulong)FirstOffset - 1UL;
            return checked((int)(Index / EntriesPerBlock) + 1);
        }

        private int CalcSuDataBlocks(int NSegments)
        {
            int SuSize = Nilfs2Format.SegmentUsageSize;
            int FirstOffset = (SuFileHeaderSize + SuSize - 1) / SuSize;
            ulong EntriesPerBlock = (ulong)(BlockSize / SuSize);
            ulong Total = (ulong)NSegments + (ulong)FirstOffset;
            return checked((int)((Total + EntriesPerBlock - 1) / EntriesPerBlock));
        }

        private List<FilePlan> BuildPlans(int NSegments, out int Vnon, out FilePlan DatPlan)
        {
            var Plans = new List<FilePlan>();
            FilePlan RootPlan = CreatePlan(Nilfs2Format.RootInode, "root", false, false,
                Root.DataBlocks.Count, Root);
            Plans.Add(RootPlan);
            foreach (WNode Node in Canonicals.OrderBy(N => N.Ino))
            {
                FilePlan Plan = CreatePlan(Node.Ino, "user", false, false, Node.DataBlocks.Count, Node);
                Plans.Add(Plan);
            }
            int IfileBlocks = PallocBlocksFor(BlockSize, Nilfs2Format.InodeSize, MaxIno);
            FilePlan IfilePlan = CreatePlan(Nilfs2Format.IFilInode, "ifile", false, true, IfileBlocks, null);
            FilePlan CpPlan = CreatePlan(Nilfs2Format.CpFileInode, "cpfile", false, true, CalcCpDataBlocks(), null);
            FilePlan SuPlan = CreatePlan(Nilfs2Format.SuFileInode, "sufile", false, true,
                CalcSuDataBlocks(NSegments), null);
            Plans.Add(IfilePlan);
            Plans.Add(CpPlan);
            Plans.Add(SuPlan);
            long VNonLong = 0;
            foreach (FilePlan P in Plans)
                VNonLong += P.TotalBlocks;
            if (VNonLong > Int32.MaxValue - 16)
                throw new InvalidOperationException("NILFS2: too many virtual blocks");
            Vnon = (int)VNonLong;
            int DatBlocks = PallocBlocksFor(BlockSize, Nilfs2Format.DatEntrySize, (ulong)Vnon);
            DatPlan = CreatePlan(Nilfs2Format.DatInode, "dat", true, true, DatBlocks, null);
            Plans.Add(DatPlan);
            return Plans;
        }

        private static int ChooseAutoBps(long PayloadBlocks)
        {
            long Target = Math.Max(32L, Math.Min(2048L, PayloadBlocks / 4L + 1L));
            int Bps = 32;
            while ((Bps < 2048) && (Bps * 2L <= Target))
                Bps *= 2;
            return Bps;
        }

        private static int ChooseBpsForVolume(long UsableBlocks)
        {
            long MaxBps = UsableBlocks / 16L;
            if (MaxBps < 16L)
                return 16;
            int Bps = 16;
            while ((Bps < 2048) && (Bps * 2L <= MaxBps))
                Bps *= 2;
            return Bps;
        }

        private List<PsegPlan> SplitPayload(List<FilePlan> Plans, int Bps, out int PayloadCount)
        {
            var Payload = new List<PBlock>();
            foreach (FilePlan Plan in Plans)
            {
                Payload.AddRange(Plan.DataBlocks);
                Payload.AddRange(Plan.NodeBlocks);
            }
            PayloadCount = Payload.Count;
            var Psegs = new List<PsegPlan>();
            int FirstData = (4096 + BlockSize - 1) / BlockSize;
            int PsegIndex = 0;
            int Capacity = Bps - FirstData;
            var Cur = new PsegPlan { Index = PsegIndex };
            int NSum = 1;
            int Off = 64;
            int NInfo = 0;
            int CurCount = 0;
            bool FinfoActive = false;
            FilePlan GroupPlan = null;

            void FinishCurrent()
            {
                Cur.NSumBlocks = NSum;
                Cur.SumBytes = CurCount > 0 ? Off + BlockSize * (NSum - 1) : 64;
                Cur.NFinfo = NInfo;
                Psegs.Add(Cur);
            }
            void StartNew()
            {
                PsegIndex++;
                Capacity = Bps;
                Cur = new PsegPlan { Index = PsegIndex };
                NSum = 1;
                Off = 64;
                NInfo = 0;
                CurCount = 0;
                FinfoActive = false;
                GroupPlan = null;
            }

            foreach (PBlock Block in Payload)
            {
                bool NewFinfo = !FinfoActive || !ReferenceEquals(GroupPlan, Block.Plan);
                int BinfoSize = Block.Plan.IsDat ? (Block.IsNode ? 16 : 8) : (Block.IsNode ? 8 : 16);
                int TrySum = NSum;
                int TryOff = Off;
                if (NewFinfo)
                {
                    if (TryOff + Nilfs2Format.FinfoSize > BlockSize)
                    {
                        TrySum++;
                        TryOff = 0;
                    }
                    TryOff += Nilfs2Format.FinfoSize;
                }
                if (TryOff + BinfoSize > BlockSize)
                {
                    TrySum++;
                    TryOff = 0;
                }
                TryOff += BinfoSize;

                if ((TrySum + (CurCount + 1) + 1) > Capacity)
                {
                    if (CurCount == 0)
                        throw new InvalidOperationException("NILFS2: segment size is too small for the summary");
                    FinishCurrent();
                    StartNew();
                    if ((NSum + 1 + 1) > Capacity)
                        throw new InvalidOperationException("NILFS2: segment size is too small for data blocks");
                    NewFinfo = true;
                    TrySum = NSum;
                    TryOff = Off + Nilfs2Format.FinfoSize;
                    if (TryOff + BinfoSize > BlockSize)
                    {
                        TrySum++;
                        TryOff = BinfoSize;
                    }
                    else
                    {
                        TryOff += BinfoSize;
                    }
                }
                if (NewFinfo)
                {
                    NInfo++;
                    FinfoActive = true;
                    GroupPlan = Block.Plan;
                }
                Cur.Blocks.Add(Block);
                CurCount++;
                NSum = TrySum;
                Off = TryOff;
            }
            if (CurCount > 0 || Psegs.Count == 0)
                FinishCurrent();
            return Psegs;
        }

        private LayoutResult ResolveLayout(long FsSize)
        {
            int B = BlockSize;
            int FirstData = (4096 + B - 1) / B;
            bool ExplicitSize = FsSize > 0;
            long UsableBlocks = 0;
            int Nseg = 16;
            int Bps = BpsOption;
            if (ExplicitSize)
            {
                if ((FsSize % 4096) != 0)
                    throw new InvalidOperationException("NILFS2: FsSize must be a multiple of 4096 bytes");
                if (FsSize > Int32.MaxValue)
                    throw new InvalidOperationException("NILFS2: image exceeds the 2 GiB in-memory limit");
                if ((FsSize % B) != 0)
                    throw new InvalidOperationException("NILFS2: FsSize must be a multiple of the block size");
                UsableBlocks = (FsSize - 4096) / B;
                if (UsableBlocks <= 0)
                    throw new InvalidOperationException("NILFS2: filesystem is too small");
                if (Bps == 0)
                    Bps = ChooseBpsForVolume(UsableBlocks);
                Nseg = (int)((ulong)UsableBlocks / (ulong)Bps);
            }
            else
            {
                if (Bps == 0)
                    Bps = 32;
            }

            for (int Iter = 0; Iter < 96; Iter++)
            {
                if (ExplicitSize)
                {
                    Nseg = (int)((ulong)UsableBlocks / (ulong)Bps);
                    if (Nseg < 1)
                        throw new InvalidOperationException("NILFS2: filesystem is too small");
                }
                List<FilePlan> Plans = BuildPlans(Nseg, out int Vnon, out _);
                long TotalPayload = 0;
                foreach (FilePlan P in Plans)
                    TotalPayload += P.TotalBlocks;
                if (!ExplicitSize && (BpsOption == 0))
                {
                    int NewBps = ChooseAutoBps(TotalPayload);
                    if (NewBps != Bps)
                    {
                        Bps = NewBps;
                        continue;
                    }
                }
                List<PsegPlan> Psegs = SplitPayload(Plans, Bps, out _);
                int K = Psegs.Count;
                int Need = Math.Max(16, K + 1);
                if (ExplicitSize)
                {
                    if (Nseg < Need)
                    {
                        if ((BpsOption != 0) || (Bps <= 16))
                            throw new InvalidOperationException("NILFS2: filesystem is too small for the data");
                        Bps /= 2;
                        continue;
                    }
                    if (Nseg < 16)
                        throw new InvalidOperationException("NILFS2: filesystem is too small");
                    return new LayoutResult
                    {
                        BlockSize = B,
                        FirstDataBlock = FirstData,
                        BlocksPerSegment = Bps,
                        NSegments = Nseg,
                        Plans = Plans,
                        Psegs = Psegs,
                        Vnon = Vnon
                    };
                }
                else
                {
                    if (Nseg != Need)
                    {
                        Nseg = Need;
                        continue;
                    }
                    return new LayoutResult
                    {
                        BlockSize = B,
                        FirstDataBlock = FirstData,
                        BlocksPerSegment = Bps,
                        NSegments = Nseg,
                        Plans = Plans,
                        Psegs = Psegs,
                        Vnon = Vnon
                    };
                }
            }
            throw new InvalidOperationException("NILFS2: layout did not converge");
        }

        // ------------------------------------------------------------ bmaps / inodes / summary
        private ulong PtrValue(FilePlan Plan, PBlock Block) =>
            Plan.IsDat ? (ulong)Block.PhysBlock : Block.VBlock;

        private void BuildBmapsAndNodes(LayoutResult Layout)
        {
            int B = Layout.BlockSize;
            foreach (FilePlan Plan in Layout.Plans)
            {
                Array.Clear(Plan.Bmap, 0, Plan.Bmap.Length);
                if (Plan.RootChildren == null)
                {
                    for (int I = 0; I < Plan.DataBlocks.Count; I++)
                        Nilfs2Format.WriteLe64(Plan.Bmap, 8 + I * 8, PtrValue(Plan, Plan.DataBlocks[I]));
                }
                else
                {
                    Plan.Bmap[0] = Nilfs2Format.BmapLarge;
                    Plan.Bmap[1] = (byte)Plan.RootLevel;
                    Nilfs2Format.WriteLe16(Plan.Bmap, 2, (uint)Plan.RootChildren.Count);
                    for (int I = 0; I < Plan.RootChildren.Count; I++)
                    {
                        ChildRef C = Plan.RootChildren[I];
                        Nilfs2Format.WriteLe64(Plan.Bmap, 8 + I * 8, C.Key);
                        Nilfs2Format.WriteLe64(Plan.Bmap, 32 + I * 8, PtrValue(Plan, C.Block));
                    }
                }
                foreach (PBlock Node in Plan.NodeBlocks)
                {
                    byte[] Raw = new byte[B];
                    Raw[0] = 0; // non-root node
                    Raw[1] = (byte)Node.Level;
                    Nilfs2Format.WriteLe16(Raw, 2, (uint)Node.Children.Count);
                    int PtrsOff = 16 + NcmaxNonRoot * 8;
                    for (int I = 0; I < Node.Children.Count; I++)
                    {
                        ChildRef C = Node.Children[I];
                        Nilfs2Format.WriteLe64(Raw, 16 + I * 8, C.Key);
                        Nilfs2Format.WriteLe64(Raw, PtrsOff + I * 8, PtrValue(Plan, C.Block));
                    }
                    Node.Content = Raw;
                }
            }
        }

        private byte[] MakeInodeRecord(FilePlan Plan, WKind Kind, uint Perm, uint Uid, uint Gid,
            ushort Links, ulong Size, DateTime Ctime, DateTime Mtime, bool IsDevice, ulong DeviceCode)
        {
            byte[] Raw = new byte[Nilfs2Format.InodeSize];
            bool HasBmap = (Kind == WKind.File) || (Kind == WKind.Directory) || (Kind == WKind.SymLink);
            Nilfs2Format.WriteLe64(Raw, 0, HasBmap ? (ulong)Plan.TotalBlocks : 0UL);
            Nilfs2Format.WriteLe64(Raw, 8, Size);
            ToUnix(Ctime, out ulong CS, out uint CN);
            ToUnix(Mtime, out ulong MS, out uint MN);
            Nilfs2Format.WriteLe64(Raw, 16, CS);
            Nilfs2Format.WriteLe64(Raw, 24, MS);
            Nilfs2Format.WriteLe32(Raw, 32, CN);
            Nilfs2Format.WriteLe32(Raw, 36, MN);
            Nilfs2Format.WriteLe32(Raw, 40, Uid);
            Nilfs2Format.WriteLe32(Raw, 44, Gid);
            Nilfs2Format.WriteLe16(Raw, 48, TypeBits(Kind) | (Perm & Nilfs2Format.ModeMask));
            Nilfs2Format.WriteLe16(Raw, 50, Links);
            Nilfs2Format.WriteLe32(Raw, 52, 0);
            if (HasBmap)
                Buffer.BlockCopy(Plan.Bmap, 0, Raw, 56, 56);
            else if (IsDevice)
                Nilfs2Format.WriteLe64(Raw, 56, DeviceCode);
            return Raw;
        }

        private byte[] MakeMetadataInode(FilePlan Plan)
        {
            return MakeInodeRecord(Plan, WKind.File, 0, 0, 0, 1, 0,
                FromUnix(FsCtime), FromUnix(FsCtime), false, 0);
        }

        private static DateTime FromUnix(ulong Sec)
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(Sec, 253402300799UL)).UtcDateTime;
            }
            catch
            {
                return UnixEpoch;
            }
        }

        private static byte[] MakePlaceholderInode(ulong Ctime)
        {
            byte[] Raw = new byte[Nilfs2Format.InodeSize];
            Nilfs2Format.WriteLe64(Raw, 16, Ctime);
            Nilfs2Format.WriteLe64(Raw, 24, Ctime);
            Nilfs2Format.WriteLe16(Raw, 48, Nilfs2Format.ModeFile);
            Nilfs2Format.WriteLe16(Raw, 50, 1);
            return Raw;
        }

        private List<byte[]> BuildPallocData(int B, int EntrySize, int DataBlocks,
            IEnumerable<ulong> Allocated, Dictionary<ulong, byte[]> Entries)
        {
            var Blocks = new List<byte[]>(DataBlocks);
            for (int I = 0; I < DataBlocks; I++)
                Blocks.Add(new byte[B]);
            ulong Epg = PallocEntriesPerGroup(B);
            ulong GroupsPerDesc = (ulong)(B / 4);
            var UsedGroups = new HashSet<ulong>();
            var InitializedDesc = new HashSet<ulong>();
            ulong MaxGroup = 0;
            foreach (ulong Nr in Allocated)
            {
                ulong G = Nr / Epg;
                if (G > MaxGroup)
                    MaxGroup = G;
                UsedGroups.Add(G);
            }
            if (Entries.Count > 0)
            {
                foreach (ulong Nr in Entries.Keys)
                    UsedGroups.Add(Nr / Epg);
            }
            foreach (ulong G in UsedGroups.OrderBy(G => G))
            {
                PallocLocation(B, EntrySize, G * Epg, out ulong BmpEntryOff, out _);
                ulong BmpOff = BmpEntryOff - 1;
                ulong DescBlock = (G / GroupsPerDesc) * (GroupsPerDesc * PallocBlocksPerGroup(B, EntrySize) + 1UL);
                if ((DescBlock >= (ulong)DataBlocks) || (BmpOff >= (ulong)DataBlocks))
                    throw new InvalidOperationException("NILFS2: palloc geometry overflow");
                if (InitializedDesc.Add(DescBlock))
                {
                    byte[] DBlock = Blocks[checked((int)DescBlock)];
                    for (int I = 0; I < B / 4; I++)
                        Nilfs2Format.WriteLe32(DBlock, I * 4, (uint)Epg);
                }
            }
            foreach (ulong Nr in Allocated)
            {
                ulong G = Nr / Epg;
                ulong Local = Nr % Epg;
                PallocLocation(B, EntrySize, Nr, out ulong EntryOff, out int EntryOffInBlock);
                PallocLocation(B, EntrySize, G * Epg, out ulong BmpEntryOff, out _);
                ulong BmpOff = BmpEntryOff - 1;
                ulong DescBlock = (G / GroupsPerDesc) * (GroupsPerDesc * PallocBlocksPerGroup(B, EntrySize) + 1UL);
                int DescIndex = (int)(G % GroupsPerDesc);
                byte[] DBlock = Blocks[checked((int)DescBlock)];
                uint Free = Nilfs2Format.ReadLe32(DBlock, DescIndex * 4);
                if (Free == 0)
                    throw new InvalidOperationException("NILFS2: palloc group is full");
                Nilfs2Format.WriteLe32(DBlock, DescIndex * 4, Free - 1);
                byte[] Bitmap = Blocks[checked((int)BmpOff)];
                Bitmap[checked((int)(Local >> 3))] |= (byte)(1 << (int)(Local & 7));
                if (Entries.TryGetValue(Nr, out byte[] Data) && (Data != null))
                {
                    byte[] EntryBlock = Blocks[checked((int)EntryOff)];
                    Buffer.BlockCopy(Data, 0, EntryBlock, EntryOffInBlock, EntrySize);
                }
            }
            return Blocks;
        }

        private void BuildMetadataContents(LayoutResult Layout, byte[] Image, out byte[] SuperRootBlock)
        {
            int B = Layout.BlockSize;
            FilePlan RootPlan = Layout.Plans[0];
            var PlanByIno = new Dictionary<ulong, FilePlan>();
            foreach (FilePlan P in Layout.Plans)
                PlanByIno[P.Ino] = P;

            // Build all user raw inodes (root directory, files, directories, symlinks and special files).
            foreach (FilePlan Plan in Layout.Plans)
            {
                if (Plan.IsMetadata)
                    continue;
                WNode N = Plan.Node;
                if (N.Kind == WKind.Directory)
                    Plan.RawInode = MakeInodeRecord(Plan, WKind.Directory, N.Perm, N.Uid, N.Gid,
                        N.Links, N.Size, N.Ctime, N.Mtime, false, 0);
                else if (N.Kind == WKind.SymLink)
                    Plan.RawInode = MakeInodeRecord(Plan, WKind.SymLink, N.Perm, N.Uid, N.Gid,
                        N.Links, N.Size, N.Ctime, N.Mtime, false, 0);
                else if (N.Kind == WKind.File)
                    Plan.RawInode = MakeInodeRecord(Plan, WKind.File, N.Perm, N.Uid, N.Gid,
                        N.Links, N.Size, N.Ctime, N.Mtime, false, 0);
                else if ((N.Kind == WKind.Char) || (N.Kind == WKind.Block))
                    Plan.RawInode = MakeInodeRecord(Plan, N.Kind, N.Perm, N.Uid, N.Gid,
                        N.Links, 0, N.Ctime, N.Mtime, true,
                        Nilfs2Format.EncodeDevice(N.Major, N.Minor));
                else
                    Plan.RawInode = MakeInodeRecord(Plan, N.Kind, N.Perm, N.Uid, N.Gid,
                        N.Links, 0, N.Ctime, N.Mtime, false, 0);
            }

            // Metadata plans are after user plans; find them by inode.
            FilePlan IfilePlan = PlanByIno[Nilfs2Format.IFilInode];
            FilePlan CpPlan = PlanByIno[Nilfs2Format.CpFileInode];
            FilePlan SuPlan = PlanByIno[Nilfs2Format.SuFileInode];
            FilePlan DatPlan = PlanByIno[Nilfs2Format.DatInode];

            // Metadata bmaps are already built; fill raw inodes.
            IfilePlan.RawInode = MakeMetadataInode(IfilePlan);
            CpPlan.RawInode = MakeMetadataInode(CpPlan);
            SuPlan.RawInode = MakeMetadataInode(SuPlan);
            DatPlan.RawInode = MakeMetadataInode(DatPlan);

            // ifile content.
            var IfileEntries = new Dictionary<ulong, byte[]>();
            var AllocatedInos = new HashSet<ulong>();
            for (ulong I = 0; I <= 10; I++)
                AllocatedInos.Add(I);
            foreach (ulong Ino in new ulong[] { 1, 7, 8, 9, 10 })
                IfileEntries[Ino] = MakePlaceholderInode(FsCtime);
            foreach (FilePlan Plan in Layout.Plans)
            {
                if (!Plan.IsMetadata)
                {
                    AllocatedInos.Add(Plan.Ino);
                    IfileEntries[Plan.Ino] = Plan.RawInode;
                }
            }
            List<byte[]> IfileBlocks = BuildPallocData(B, Nilfs2Format.InodeSize, IfilePlan.DataBlocks.Count,
                AllocatedInos, IfileEntries);
            for (int I = 0; I < IfilePlan.DataBlocks.Count; I++)
                IfilePlan.DataBlocks[I].Content = IfileBlocks[I];

            // cpfile content.
            foreach (PBlock P in CpPlan.DataBlocks)
                P.Content = new byte[B];
            byte[] CpRaw = CpPlan.DataBlocks[0].Content;
            Nilfs2Format.WriteLe64(CpRaw, 0, 1); // ch_ncheckpoints
            Nilfs2Format.WriteLe64(CpRaw, 8, 0); // ch_nsnapshots
            int CpSize = Nilfs2Format.CheckpointSize;
            int CpFirst = (CpFileHeaderSize + CpSize - 1) / CpSize;
            ulong CpEntryIndex = 1UL + (ulong)CpFirst - 1UL;
            int CpPos = checked((int)CpEntryIndex * CpSize);
            // cp_flags = 0 (valid); cp_checkpoints_count = 0; snapshot list zero.
            Nilfs2Format.WriteLe64(CpRaw, CpPos + 24, 1); // cp_cno
            Nilfs2Format.WriteLe64(CpRaw, CpPos + 32, FsCtime); // cp_create
            ulong TotalLogBlocks = 0;
            foreach (PsegPlan S in Layout.Psegs)
                TotalLogBlocks += (ulong)S.NBlocks;
            Nilfs2Format.WriteLe64(CpRaw, CpPos + 40, TotalLogBlocks); // cp_nblk_inc
            ulong InodesCount = 1UL + (ulong)Canonicals.Count;
            Nilfs2Format.WriteLe64(CpRaw, CpPos + 48, InodesCount);
            ulong BlocksCount = (ulong)RootPlan.TotalBlocks + (ulong)IfilePlan.TotalBlocks;
            foreach (WNode Node in Canonicals)
                BlocksCount += (ulong)PlanByIno[Node.Ino].TotalBlocks;
            Nilfs2Format.WriteLe64(CpRaw, CpPos + 56, BlocksCount);
            Buffer.BlockCopy(IfilePlan.RawInode, 0, CpRaw, CpPos + 64, Nilfs2Format.InodeSize);

            // sufile content.
            int K = Layout.Psegs.Count;
            int SuSize = Nilfs2Format.SegmentUsageSize;
            int SuFirst = (SuFileHeaderSize + SuSize - 1) / SuSize;
            int SuEntriesPerBlock = B / SuSize;
            foreach (PBlock P in SuPlan.DataBlocks)
                P.Content = new byte[B];
            byte[] SuRaw = SuPlan.DataBlocks[0].Content;
            Nilfs2Format.WriteLe64(SuRaw, 0, (ulong)(Layout.NSegments - (K + 1))); // ncleansegs
            Nilfs2Format.WriteLe64(SuRaw, 8, (ulong)(K + 1)); // ndirtysegs
            Nilfs2Format.WriteLe64(SuRaw, 16, (ulong)(Layout.NSegments - 1)); // last_alloc
            for (int Seg = 0; Seg < Layout.NSegments; Seg++)
            {
                ulong Idx = (ulong)Seg + (ulong)SuFirst;
                int Blk = checked((int)(Idx / (ulong)SuEntriesPerBlock));
                int Off = checked((int)(Idx % (ulong)SuEntriesPerBlock) * SuSize);
                byte[] Block = SuPlan.DataBlocks[Blk].Content;
                if (Seg < K)
                {
                    Nilfs2Format.WriteLe64(Block, Off, FsCtime);
                    Nilfs2Format.WriteLe32(Block, Off + 8, (uint)Layout.Psegs[Seg].NBlocks);
                    Nilfs2Format.WriteLe32(Block, Off + 12,
                        Nilfs2Format.SegmentUsageActive | Nilfs2Format.SegmentUsageDirty);
                }
                else if (Seg == K)
                {
                    Nilfs2Format.WriteLe64(Block, Off, 0);
                    Nilfs2Format.WriteLe32(Block, Off + 8, 0);
                    Nilfs2Format.WriteLe32(Block, Off + 12,
                        Nilfs2Format.SegmentUsageActive | Nilfs2Format.SegmentUsageDirty);
                }
                else
                {
                    Nilfs2Format.WriteLe64(Block, Off, 0);
                    Nilfs2Format.WriteLe32(Block, Off + 8, 0);
                    Nilfs2Format.WriteLe32(Block, Off + 12, 0);
                }
            }

            // DAT content.
            var DatEntries = new Dictionary<ulong, byte[]>();
            var VBlockToPhys = new Dictionary<ulong, ulong>();
            foreach (FilePlan Plan in Layout.Plans)
            {
                if (Plan.IsDat)
                    continue;
                foreach (PBlock Blk in Plan.DataBlocks)
                    VBlockToPhys[Blk.VBlock] = (ulong)Blk.PhysBlock;
                foreach (PBlock Blk in Plan.NodeBlocks)
                    VBlockToPhys[Blk.VBlock] = (ulong)Blk.PhysBlock;
            }
            var DatAlloc = new List<ulong>();
            for (ulong V = 0; V <= (ulong)Layout.Vnon; V++)
                DatAlloc.Add(V);
            for (ulong V = 1; V <= (ulong)Layout.Vnon; V++)
            {
                byte[] E = new byte[Nilfs2Format.DatEntrySize];
                Nilfs2Format.WriteLe64(E, 0, VBlockToPhys[V]);
                Nilfs2Format.WriteLe64(E, 8, 1);
                Nilfs2Format.WriteLe64(E, 16, ulong.MaxValue);
                DatEntries[V] = E;
            }
            List<byte[]> DatBlocks = BuildPallocData(B, Nilfs2Format.DatEntrySize, DatPlan.DataBlocks.Count,
                DatAlloc, DatEntries);
            for (int I = 0; I < DatPlan.DataBlocks.Count; I++)
                DatPlan.DataBlocks[I].Content = DatBlocks[I];

            // Super root block.
            SuperRootBlock = new byte[B];
            Nilfs2Format.WriteLe16(SuperRootBlock, 4, (uint)Nilfs2Format.SuperRootSize);
            Nilfs2Format.WriteLe16(SuperRootBlock, 6, 0);
            Nilfs2Format.WriteLe64(SuperRootBlock, 8, FsCtime);
            Buffer.BlockCopy(DatPlan.RawInode, 0, SuperRootBlock, 16, Nilfs2Format.InodeSize);
            Buffer.BlockCopy(CpPlan.RawInode, 0, SuperRootBlock, 16 + Nilfs2Format.InodeSize, Nilfs2Format.InodeSize);
            Buffer.BlockCopy(SuPlan.RawInode, 0, SuperRootBlock, 16 + 2 * Nilfs2Format.InodeSize, Nilfs2Format.InodeSize);
            uint SrSum = Nilfs2Format.Crc32Le(CrcSeed, SuperRootBlock, 4, Nilfs2Format.SuperRootSize - 4);
            Nilfs2Format.WriteLe32(SuperRootBlock, 0, SrSum);
        }

        private byte[] BuildSummary(PsegPlan Pseg, LayoutResult Layout)
        {
            int B = Layout.BlockSize;
            int MaxSummaryBlocks = Pseg.NSumBlocks;
            byte[] Buf = new byte[MaxSummaryBlocks * B];
            int NSum = 1;
            int Off = 64;
            int NFinfo = 0;
            int Pos = 0;
            void Put(byte[] Item)
            {
                if (Off + Item.Length > B)
                {
                    NSum++;
                    Off = 0;
                    if (NSum > MaxSummaryBlocks)
                        throw new InvalidOperationException("NILFS2: internal summary block overflow");
                }
                Buffer.BlockCopy(Item, 0, Buf, (NSum - 1) * B + Off, Item.Length);
                Off += Item.Length;
            }
            while (Pos < Pseg.Blocks.Count)
            {
                FilePlan Plan = Pseg.Blocks[Pos].Plan;
                int End = Pos + 1;
                while ((End < Pseg.Blocks.Count) && ReferenceEquals(Pseg.Blocks[End].Plan, Plan))
                    End++;
                int NB = End - Pos;
                int NData = 0;
                for (int I = Pos; I < End; I++)
                {
                    if (!Pseg.Blocks[I].IsNode)
                        NData++;
                }
                byte[] Finfo = new byte[Nilfs2Format.FinfoSize];
                Nilfs2Format.WriteLe64(Finfo, 0, Plan.Ino);
                Nilfs2Format.WriteLe64(Finfo, 8,
                    (Plan.Ino >= 3) && (Plan.Ino <= 5) ? 0UL : 1UL);
                Nilfs2Format.WriteLe32(Finfo, 16, (uint)NB);
                Nilfs2Format.WriteLe32(Finfo, 20, (uint)NData);
                Put(Finfo);
                NFinfo++;
                for (int I = Pos; I < End; I++)
                {
                    PBlock Blk = Pseg.Blocks[I];
                    if (Plan.IsDat)
                    {
                        if (!Blk.IsNode)
                        {
                            byte[] Info = new byte[8];
                            Nilfs2Format.WriteLe64(Info, 0, (ulong)Blk.DataKey);
                            Put(Info);
                        }
                        else
                        {
                            byte[] Info = new byte[16];
                            ulong FirstKey = (Blk.Children != null && Blk.Children.Count > 0)
                                ? Blk.Children[0].Key : 0;
                            Nilfs2Format.WriteLe64(Info, 0, FirstKey);
                            Info[8] = (byte)Blk.Level;
                            Put(Info);
                        }
                    }
                    else
                    {
                        if (!Blk.IsNode)
                        {
                            byte[] Info = new byte[16];
                            Nilfs2Format.WriteLe64(Info, 0, Blk.VBlock);
                            Nilfs2Format.WriteLe64(Info, 8, (ulong)Blk.DataKey);
                            Put(Info);
                        }
                        else
                        {
                            byte[] Info = new byte[8];
                            Nilfs2Format.WriteLe64(Info, 0, Blk.VBlock);
                            Put(Info);
                        }
                    }
                }
                Pos = End;
            }
            int SumBytes = Off + B * (NSum - 1);
            if ((NSum != Pseg.NSumBlocks) || (SumBytes != Pseg.SumBytes) || (NFinfo != Pseg.NFinfo))
                throw new InvalidOperationException("NILFS2: internal segment summary layout mismatch");
            Nilfs2Format.WriteLe32(Buf, 0, 0); // ss_datasum filled later
            Nilfs2Format.WriteLe32(Buf, 8, Nilfs2Format.SegmentSummaryMagic);
            Nilfs2Format.WriteLe16(Buf, 12, Nilfs2Format.SegmentSummarySize);
            int K = Layout.Psegs.Count;
            ushort Flags = 0;
            if (K == 1)
                Flags = Nilfs2Format.SsLogBgn | Nilfs2Format.SsLogEnd | Nilfs2Format.SsSuperRoot;
            else if (Pseg.Index == 0)
                Flags = Nilfs2Format.SsLogBgn;
            else if (Pseg.Index == K - 1)
                Flags = Nilfs2Format.SsLogEnd | Nilfs2Format.SsSuperRoot;
            Nilfs2Format.WriteLe16(Buf, 14, Flags);
            Nilfs2Format.WriteLe64(Buf, 16, (ulong)Pseg.Index); // ss_seq
            Nilfs2Format.WriteLe64(Buf, 24, FsCtime);
            Nilfs2Format.WriteLe64(Buf, 32, (ulong)(Pseg.Index + 1) * (ulong)Layout.BlocksPerSegment); // ss_next
            Nilfs2Format.WriteLe32(Buf, 40, (uint)Pseg.NBlocks);
            Nilfs2Format.WriteLe32(Buf, 44, (uint)NFinfo);
            Nilfs2Format.WriteLe32(Buf, 48, (uint)SumBytes);
            Nilfs2Format.WriteLe32(Buf, 52, 0);
            Nilfs2Format.WriteLe64(Buf, 56, 1); // ss_cno
            uint SumSum = Nilfs2Format.Crc32Le(CrcSeed, Buf, 8, SumBytes - 8);
            Nilfs2Format.WriteLe32(Buf, 4, SumSum);
            return Buf;
        }

        private byte[] BuildSuperblock(LayoutResult Layout, long DevSize, int LastPseg, int LastSeq)
        {
            byte[] Sb = new byte[1024];
            Nilfs2Format.WriteLe32(Sb, 0, Nilfs2Format.CurrentRevision);
            Nilfs2Format.WriteLe16(Sb, 4, 0);
            Nilfs2Format.WriteLe16(Sb, 6, Nilfs2Format.Magic);
            Nilfs2Format.WriteLe16(Sb, 8, Nilfs2Format.SuperblockBytes);
            Nilfs2Format.WriteLe16(Sb, 10, 0);
            Nilfs2Format.WriteLe32(Sb, 12, CrcSeed);
            Nilfs2Format.WriteLe32(Sb, 16, 0);
            Nilfs2Format.WriteLe32(Sb, 20, (uint)(Nilfs2Format.Log2Pow2(BlockSize) - 10));
            Nilfs2Format.WriteLe64(Sb, 24, (ulong)Layout.NSegments);
            Nilfs2Format.WriteLe64(Sb, 32, (ulong)DevSize);
            Nilfs2Format.WriteLe64(Sb, 40, Layout.FirstDataBlock == 0 ? 0UL : (ulong)Layout.FirstDataBlock);
            Nilfs2Format.WriteLe32(Sb, 48, (uint)Layout.BlocksPerSegment);
            Nilfs2Format.WriteLe32(Sb, 52, FsCreationDefaultPercentage);
            Nilfs2Format.WriteLe64(Sb, 56, 1); // last_cno
            Nilfs2Format.WriteLe64(Sb, 64, (ulong)LastPseg);
            Nilfs2Format.WriteLe64(Sb, 72, (ulong)LastSeq);
            int K = Layout.Psegs.Count;
            Nilfs2Format.WriteLe64(Sb, 80, (ulong)Layout.BlocksPerSegment * (ulong)(Layout.NSegments - K));
            Nilfs2Format.WriteLe64(Sb, 88, FsCtime);
            Nilfs2Format.WriteLe64(Sb, 96, 0);
            Nilfs2Format.WriteLe64(Sb, 104, FsCtime);
            Nilfs2Format.WriteLe16(Sb, 112, 0);
            Nilfs2Format.WriteLe16(Sb, 114, 50);
            Nilfs2Format.WriteLe16(Sb, 116, Nilfs2Format.ValidFs);
            Nilfs2Format.WriteLe16(Sb, 118, 1);
            Nilfs2Format.WriteLe64(Sb, 120, FsCtime);
            Nilfs2Format.WriteLe32(Sb, 128, 15552000);
            Nilfs2Format.WriteLe32(Sb, 132, 0);
            Nilfs2Format.WriteLe16(Sb, 136, 0);
            Nilfs2Format.WriteLe16(Sb, 138, 0);
            Nilfs2Format.WriteLe32(Sb, 140, Nilfs2Format.FirstUserInode);
            Nilfs2Format.WriteLe16(Sb, 144, Nilfs2Format.InodeSize);
            Nilfs2Format.WriteLe16(Sb, 146, Nilfs2Format.DatEntrySize);
            Nilfs2Format.WriteLe16(Sb, 148, Nilfs2Format.CheckpointSize);
            Nilfs2Format.WriteLe16(Sb, 150, Nilfs2Format.SegmentUsageSize);
            Buffer.BlockCopy(UuidBytes, 0, Sb, 0x98, 16);
            Array.Clear(Sb, 0xA8, 80);
            Buffer.BlockCopy(LabelBytes, 0, Sb, 0xA8, LabelBytes.Length);
            Nilfs2Format.WriteLe32(Sb, 0xF8, 0);
            Nilfs2Format.WriteLe32(Sb, 0xFC, 0);
            Nilfs2Format.WriteLe64(Sb, 0x100, 0);
            Nilfs2Format.WriteLe64(Sb, 0x108, 0);
            Nilfs2Format.WriteLe64(Sb, 0x110, 0);
            uint Sum = Nilfs2Format.Crc32Le(CrcSeed, Sb, 0, Nilfs2Format.SuperblockBytes);
            Nilfs2Format.WriteLe32(Sb, 16, Sum);
            return Sb;
        }

        // ------------------------------------------------------------ assembly
        private byte[] BuildImage(LinuxFilesystem Fs)
        {
            Reset();
            ParseOptions(Fs);
            BuildTree(Fs);
            AssignInodes();
            CountLinks();
            PrepareUserData();
            long FsSize = Fs.FsSize > 0 ? Fs.FsSize : 0;
            LayoutResult Layout = ResolveLayout(FsSize);
            int B = Layout.BlockSize;
            int K = Layout.Psegs.Count;
            long DevSize = FsSize > 0 ? FsSize : checked((long)Layout.NSegments * Layout.BlocksPerSegment * B + 4096L);
            if (DevSize > Int32.MaxValue)
                throw new InvalidOperationException("NILFS2: image exceeds the 2 GiB in-memory limit");
            int TotalBlocks = checked((int)(DevSize / B));

            // Assign per-pseg physical blocks and virtual block numbers.
            int NextVBlock = 1;
            foreach (PsegPlan S in Layout.Psegs)
            {
                S.PsegStart = S.Index == 0 ? Layout.FirstDataBlock : S.Index * Layout.BlocksPerSegment;
                S.NBlocks = S.NSumBlocks + S.Blocks.Count + (S.Index == K - 1 ? 1 : 0);
                int Pos = S.PsegStart;
                S.SRBlock = 0;
                // Summary blocks occupy Pos..Pos+NSumBlocks-1.
                Pos += S.NSumBlocks;
                foreach (PBlock Blk in S.Blocks)
                {
                    Blk.PsegIndex = S.Index;
                    Blk.PhysBlock = Pos++;
                    if (!Blk.Plan.IsDat)
                        Blk.VBlock = (ulong)NextVBlock++;
                }
                if (S.Index == K - 1)
                    S.SRBlock = Pos++;
                ulong SegStart = S.Index == 0 ? (ulong)Layout.FirstDataBlock :
                    (ulong)(S.Index * Layout.BlocksPerSegment);
                ulong SegEnd = (ulong)(S.Index * Layout.BlocksPerSegment + Layout.BlocksPerSegment - 1);
                if ((ulong)S.PsegStart < SegStart || (ulong)Pos - 1 > SegEnd)
                    throw new InvalidOperationException("NILFS2: internal segment overflow");
            }
            if (NextVBlock - 1 != Layout.Vnon)
                throw new InvalidOperationException("NILFS2: internal virtual block count mismatch");

            BuildBmapsAndNodes(Layout);
            // Ensure all user data blocks carry content.
            foreach (FilePlan Plan in Layout.Plans)
            {
                if (Plan.IsMetadata || Plan.Node == null)
                    continue;
                for (int I = 0; I < Plan.DataBlocks.Count; I++)
                {
                    if ((I >= Plan.Node.DataBlocks.Count) || (Plan.Node.DataBlocks[I] == null))
                        throw new InvalidOperationException("NILFS2: missing user data block");
                    Plan.DataBlocks[I].Content = Plan.Node.DataBlocks[I];
                }
            }
            byte[] Image = new byte[checked((int)DevSize)];
            BuildMetadataContents(Layout, Image, out byte[] SuperRoot);

            // Place all payload blocks.
            foreach (PsegPlan S in Layout.Psegs)
            {
                foreach (PBlock Blk in S.Blocks)
                {
                    if ((Blk.Content == null) || (Blk.Content.Length != B))
                        throw new InvalidOperationException("NILFS2: missing block content");
                    int Off = checked(Blk.PhysBlock * B);
                    Buffer.BlockCopy(Blk.Content, 0, Image, Off, B);
                }
            }
            // Place super root in final partial segment.
            PsegPlan Last = Layout.Psegs[K - 1];
            Buffer.BlockCopy(SuperRoot, 0, Image, checked(Last.SRBlock * B), B);
            // Place segment summaries (sumsum) then compute datasums over complete psegs.
            var SummaryBuffers = new byte[K][];
            for (int I = 0; I < K; I++)
            {
                PsegPlan S = Layout.Psegs[I];
                SummaryBuffers[I] = BuildSummary(S, Layout);
                Buffer.BlockCopy(SummaryBuffers[I], 0, Image,
                    checked(S.PsegStart * B), SummaryBuffers[I].Length);
            }
            for (int I = 0; I < K; I++)
            {
                PsegPlan S = Layout.Psegs[I];
                int Off = checked(S.PsegStart * B);
                int Len = checked(S.NBlocks * B);
                uint DataSum = Nilfs2Format.Crc32Le(CrcSeed, Image, Off + 4, Len - 4);
                Nilfs2Format.WriteLe32(Image, Off, DataSum);
            }

            // Superblock copies.
            int LastPsegStart = Last.PsegStart;
            int LastSeq = K - 1;
            byte[] Sb = BuildSuperblock(Layout, DevSize, LastPsegStart, LastSeq);
            Buffer.BlockCopy(Sb, 0, Image, Nilfs2Format.SuperblockOffset, Sb.Length);
            int Sb2Off = (((int)DevSize >> 12) - 1) << 12;
            if (Sb2Off > 0)
                Buffer.BlockCopy(Sb, 0, Image, Sb2Off, Sb.Length);
            return Image;
        }

        private void Reset()
        {
            Root = null;
            Canonicals.Clear();
            Hardlinks.Clear();
            PlaceholderInodes.Clear();
            FsData = null;
            BlockSize = 4096;
            BpsOption = 0;
            LabelOption = "";
            UuidOption = "";
            LabelBytes = Array.Empty<byte>();
            UuidBytes = new byte[16];
            MaxIno = 10;
            FsCtime = 0;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            try
            {
                new Nilfs2Writer().BuildImage(Fs);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            try
            {
                FsData = new Nilfs2Writer().BuildImage(Fs);
            }
            catch (Exception E)
            {
                throw new InvalidOperationException(
                    "NILFS2 writer cannot build the filesystem (check names, types, size or options): " +
                    E.Message, E);
            }
        }
    }
}
