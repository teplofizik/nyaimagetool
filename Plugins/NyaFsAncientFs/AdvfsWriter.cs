using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh single-volume AdvFS ODS v4 (Tru64 UNIX 5.x) image from
    /// a universal filesystem tree. Supports regular files, directories and
    /// symlinks (all file data stored through contiguous extents).
    /// </summary>
    public sealed class AdvfsWriter : Writer
    {
        public const int PageSize = 8192;
        public const int BlockSize = 512;
        public const int BlocksPerPage = 16;
        public const uint Magic = 0x11081953u;
        public const int MagicOffset = 1372;
        public const int MagicPage = 1;
        public const int RootPageFirst = 2;
        public const int MaxDirPages = 16384;
        private const uint XtntTerm = 0xFFFFFFFFu;
        private const uint TagSeq = 0x8001u;
        private const uint RootSetTagNum = 0xFFFFFFFEu; // -2
        private const byte TypeXtnTs = 1;
        private const byte TypeXtraXtnTs = 5;
        private const byte TypeBfsAttr = 8;
        private const byte TypeFsStat = 255;
        private const byte TypeFsData = 254;
        private const uint ModeDir = 0x4000u;
        private const uint ModeReg = 0x8000u;
        private const uint ModeLink = 0xA000u;
        private const uint ModeChar = 0x2000u;
        private const uint ModeBlock = 0x6000u;
        private const uint ModeFifo = 0x1000u;
        private const uint ModeSocket = 0xC000u;
        private const int MaxInlineBytes = 256;
        private const int InlinePrimaryMax = 88;
        private const int SbmBitsPerPage = 2046 * 32;
        private const int MaxVolumePages = 262144; // 2 GiB byte[] limit guard

        private sealed class Node
        {
            public string Name;
            public FilesystemItem Item;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public uint TagNum;
            public bool IsDirectory;
            public bool IsSymLink;
            public bool IsChar;
            public bool IsBlock;
            public bool IsFifo;
            public bool IsSocket;
            public uint Major;
            public uint Minor;
            public uint Dev;
            public bool IsAlias;
            public Node Canonical;
            public int HardlinkCount = 1;
            public byte[] Content;
            public readonly List<FileRange> Ranges = new List<FileRange>();
            public FileRangeKind[] Kinds;
            public readonly List<byte[]> Pages = new List<byte[]>();
            public int FullExtentPages;
            public int AllocatedDataPages;
            public int OverflowCells;
            public bool Inline;
            public int InlineExtraCell;
            public uint DataStartPage;
            public bool UseFrag;
            public int FragSlot;
            public int FragType;
            public int TailLen;
            public long TailOffset;
            public int BmtCell;
        }

        private bool IsSpecialNode(Node N) => N.IsChar || N.IsBlock || N.IsFifo || N.IsSocket;

        private sealed class LayoutPlan
        {
            public Node Root;
            public readonly List<Node> Nodes = new List<Node>();
            public uint MaxTagNum;
            public int OdsVersion;
            public int BmtPages;
            public int TagDirPages;
            public int BmtFirstPage = 3;
            public int BfsdirFirstPage;
            public int TagDirFirstPage;
            public int DataFirstPage;
            public int SbmFirstPage;
            public int SbmPages = 1;
            public int FragStartPage;
            public int FragDataPages;
            public byte[] FragBuffer = Array.Empty<byte>();
            public readonly Dictionary<ulong, Node> HardlinkMap = new Dictionary<ulong, Node>();
            public long VolumePages;
            public long DomainSec;
            public int DomainUsec;
            public byte[] DomainUuid = new byte[16];
        }

        public string FilesetName = "default";
        public long VolumeSize = 0; // 0 = auto
        public int OdsVersion = 4; // 3 or 4
        public bool FragTails = true;
        public bool InlineData = true;
        public SparsePolicy SparseFiles = SparsePolicy.Auto;

        private byte[] FsData;
        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public static bool TryParseSize(string Text, out long Bytes)
        {
            Bytes = 0;
            if (String.IsNullOrWhiteSpace(Text))
                return false;
            string S = Text.Trim();
            long Mult = 1;
            char Last = S[S.Length - 1];
            if ((Last == 'k') || (Last == 'K')) { Mult = 1024L; S = S.Substring(0, S.Length - 1); }
            else if ((Last == 'm') || (Last == 'M')) { Mult = 1024L * 1024L; S = S.Substring(0, S.Length - 1); }
            else if ((Last == 'g') || (Last == 'G')) { Mult = 1024L * 1024L * 1024L; S = S.Substring(0, S.Length - 1); }
            if (!Int64.TryParse(S.Trim(), out long Value) || (Value <= 0))
                return false;
            if (Value > Int64.MaxValue / Mult)
                return false;
            Bytes = Value * Mult;
            return Bytes > 0;
        }

        private static void WriteU16(byte[] B, int O, ushort V)
        {
            B[O] = (byte)(V & 0xFF);
            B[O + 1] = (byte)((V >> 8) & 0xFF);
        }

        private static void WriteU32(byte[] B, int O, uint V)
        {
            B[O] = (byte)(V & 0xFF);
            B[O + 1] = (byte)((V >> 8) & 0xFF);
            B[O + 2] = (byte)((V >> 16) & 0xFF);
            B[O + 3] = (byte)((V >> 24) & 0xFF);
        }

        private static void WriteU64(byte[] B, int O, ulong V)
        {
            WriteU32(B, O, (uint)(V & 0xFFFFFFFFu));
            WriteU32(B, O + 4, (uint)(V >> 32));
        }

        private static void WriteI32(byte[] B, int O, int V) => WriteU32(B, O, unchecked((uint)V));

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            try
            {
                BuildPlan(Fs);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            LayoutPlan L = BuildPlan(Fs);
            FsData = Render(L);
        }

        private LayoutPlan BuildPlan(LinuxFilesystem Fs)
        {
            if (Fs == null)
                throw new ArgumentNullException(nameof(Fs));
            if ((Fs.Fs == null) || (Fs.Fs.Root == null))
                throw new InvalidOperationException("AdvFS requires a filesystem tree");
            if (String.IsNullOrEmpty(FilesetName) || (FilesetName.Length > 31))
                throw new InvalidOperationException("AdvFS fileset name must be 1..31 characters");
            foreach (char C in FilesetName)
                if ((C < 0x20) || (C > 0x7E) || (C == '/'))
                    throw new InvalidOperationException("AdvFS fileset name must be printable ASCII");
            if ((VolumeSize != 0) && ((VolumeSize % PageSize) != 0))
                throw new InvalidOperationException("AdvFS volume size must be a multiple of 8192 bytes");
            if ((OdsVersion != 3) && (OdsVersion != 4))
                throw new InvalidOperationException("AdvFS writer supports ODS version 3 or 4");

            var L = new LayoutPlan { OdsVersion = OdsVersion };
            DateTime Now = DateTime.UtcNow;
            long Sec = new DateTimeOffset(Now).ToUnixTimeSeconds();
            L.DomainSec = Sec;
            L.DomainUsec = (int)((Now.Ticks % TimeSpan.TicksPerSecond) / 10);
            for (int I = 0; I < 16; I++)
                L.DomainUuid[I] = (byte)((Sec + I * 37) & 0xFF);

            L.Root = BuildNode(Fs.Fs.Root, "default", null, L);
            L.Nodes.Add(L.Root);
            foreach (Node Child in L.Root.Children)
                AddPreorder(Child, L);

            uint NextTag = 3;
            L.Root.TagNum = 2;
            foreach (Node N in L.Nodes)
            {
                if (N == L.Root)
                    continue;
                if (N.IsAlias)
                {
                    N.TagNum = N.Canonical.TagNum;
                    continue;
                }
                N.TagNum = NextTag++;
            }
            L.MaxTagNum = (NextTag > 3) ? (NextTag - 1) : 2u;

            // Serialize directory pages now that all tags are known.
            foreach (Node N in L.Nodes)
            {
                if (!N.IsDirectory)
                    continue;
                BuildDirectoryPages(N);
                if (N.Pages.Count == 0)
                    throw new InvalidOperationException("AdvFS directory has no pages");
                if (N.Pages.Count > MaxDirPages)
                    throw new InvalidOperationException("AdvFS directory is too large");
            }

            int RootCell = (OdsVersion >= 4) ? 4 : 9;
            int FirstUserCell = RootCell + 1;
            long NextFragSlot = 0;
            foreach (Node N in L.Nodes)
            {
                if (N.IsAlias)
                    continue;
                if (N.IsDirectory)
                {
                    N.FullExtentPages = N.Pages.Count;
                    N.AllocatedDataPages = N.Pages.Count;
                    N.Kinds = null;
                    N.OverflowCells = 0;
                    N.UseFrag = false;
                    continue;
                }
                if (IsSpecialNode(N))
                {
                    N.FullExtentPages = 0;
                    N.AllocatedDataPages = 0;
                    N.Kinds = Array.Empty<FileRangeKind>();
                    N.OverflowCells = 0;
                    N.UseFrag = false;
                    N.Inline = false;
                    N.InlineExtraCell = 0;
                    N.FragSlot = 0;
                    N.FragType = 0;
                    N.TailLen = 0;
                    N.TailOffset = 0;
                    continue;
                }
                long Size = N.Content.Length;
                int LogicalPages = (int)((Size + PageSize - 1) / PageSize);
                int TailLen = (int)(Size % PageSize);
                bool HasSparseRanges = FileRangeUtil.HasSparseRanges(N.Ranges);
                if (InlineData && (Size > 0) && (Size <= MaxInlineBytes) && !HasSparseRanges)
                {
                    N.Inline = true;
                    N.InlineExtraCell = (Size > InlinePrimaryMax) ? 1 : 0;
                    N.UseFrag = false;
                    N.FullExtentPages = 0;
                    N.AllocatedDataPages = 0;
                    N.Kinds = Array.Empty<FileRangeKind>();
                    N.FragSlot = 0;
                    N.FragType = 0;
                    N.TailLen = 0;
                    N.TailOffset = 0;
                    N.OverflowCells = 0;
                    continue;
                }
                N.Inline = false;
                N.InlineExtraCell = 0;
                if (FragTails && (TailLen > 0) && (TailLen <= 7 * 1024))
                {
                    N.UseFrag = true;
                    N.FullExtentPages = LogicalPages - 1;
                    N.FragType = (TailLen + 1023) / 1024;
                    N.FragSlot = (int)NextFragSlot;
                    N.TailLen = TailLen;
                    N.TailOffset = Size - TailLen;
                    NextFragSlot += N.FragType;
                }
                else
                {
                    N.UseFrag = false;
                    N.FullExtentPages = LogicalPages;
                    N.FragSlot = 0;
                    N.FragType = 0;
                    N.TailLen = 0;
                    N.TailOffset = Size;
                }
                long ExtentBytes = (long)N.FullExtentPages * PageSize;
                if (N.FullExtentPages > 0)
                    N.Kinds = FileRangeUtil.BuildBlockKinds(N.Content, ExtentBytes,
                        PageSize, N.Ranges, SparseFiles);
                else
                    N.Kinds = Array.Empty<FileRangeKind>();
                int DataPages = 0;
                for (int I = 0; I < N.FullExtentPages; I++)
                    if (N.Kinds[I] == FileRangeKind.Data)
                        DataPages++;
                N.AllocatedDataPages = DataPages;
                int DescCount = ComputeExtentDescriptorCount(N);
                N.OverflowCells = (DescCount > 2) ? ((DescCount - 2 + 31) / 32) : 0;
            }

            if (NextFragSlot > (Int32.MaxValue / 1024))
                throw new InvalidOperationException("AdvFS frag area is too large");
            L.FragBuffer = new byte[(int)(NextFragSlot * 1024)];
            foreach (Node N in L.Nodes)
            {
                if (!N.UseFrag)
                    continue;
                Buffer.BlockCopy(N.Content, (int)N.TailOffset, L.FragBuffer,
                    N.FragSlot * 1024, N.TailLen);
            }
            L.FragDataPages = (L.FragBuffer.Length + PageSize - 1) / PageSize;

            L.Root.BmtCell = RootCell;
            int NextCell = FirstUserCell;
            foreach (Node N in L.Nodes)
            {
                if ((N == L.Root) || N.IsAlias)
                    continue;
                N.BmtCell = NextCell;
                NextCell += 1 + N.OverflowCells + N.InlineExtraCell;
            }
            int TotalCells = NextCell;
            L.BmtPages = Math.Max(1, (TotalCells + 27) / 28);
            L.TagDirPages = Math.Max(1, (int)(L.MaxTagNum / 1022u) + 1);
            L.BmtFirstPage = (OdsVersion >= 4) ? 3 : 2;
            L.BfsdirFirstPage = L.BmtFirstPage + L.BmtPages;
            L.TagDirFirstPage = L.BfsdirFirstPage + 1;
            L.DataFirstPage = L.TagDirFirstPage + L.TagDirPages;

            long Cursor = L.DataFirstPage;
            if (L.FragDataPages > 0)
            {
                L.FragStartPage = (int)Cursor;
                Cursor += L.FragDataPages;
            }
            else
            {
                L.FragStartPage = 0;
            }
            foreach (Node N in L.Nodes)
            {
                if (N.AllocatedDataPages > 0)
                {
                    N.DataStartPage = (uint)Cursor;
                    Cursor += N.AllocatedDataPages;
                }
                else
                {
                    N.DataStartPage = 0;
                }
            }

            L.SbmFirstPage = (int)Cursor;
            if (L.SbmFirstPage > MaxVolumePages)
                throw new InvalidOperationException("AdvFS content is too large for a byte[] image");
            long RequestedPages = (VolumeSize > 0) ? (VolumeSize / PageSize) : 0;
            if (VolumeSize > 0)
            {
                if ((RequestedPages < 256) || (RequestedPages > MaxVolumePages))
                    throw new InvalidOperationException("AdvFS volume size must be 256..262144 pages (2 MiB..2 GiB)");
                L.VolumePages = RequestedPages;
            }
            else
            {
                long Desired = Math.Max(2048L, Cursor + 64L);
                Desired = (Desired + 15L) & ~15L;
                if (Desired > MaxVolumePages)
                    Desired = MaxVolumePages;
                L.VolumePages = Desired;
            }

            for (int Guard = 0; Guard < 8; Guard++)
            {
                L.SbmPages = Math.Max(1, (int)((L.VolumePages + SbmBitsPerPage - 1) / SbmBitsPerPage));
                long Min = (long)L.SbmFirstPage + L.SbmPages;
                if (L.VolumePages >= Min)
                    break;
                if (VolumeSize > 0)
                    throw new InvalidOperationException("AdvFS volume is too small for the filesystem tree (need at least " +
                        (Min * PageSize) + " bytes)");
                L.VolumePages = Min + 16;
            }
            L.SbmPages = Math.Max(1, (int)((L.VolumePages + SbmBitsPerPage - 1) / SbmBitsPerPage));
            if ((L.SbmFirstPage + L.SbmPages) > L.VolumePages)
                throw new InvalidOperationException("AdvFS volume is too small");
            if ((L.VolumePages * PageSize) > Int32.MaxValue)
                throw new InvalidOperationException("AdvFS image exceeds the byte[] size limit");

            return L;
        }

        private Node BuildNode(FilesystemItem Item, string RootName, Node Parent, LayoutPlan L)
        {
            bool IsRoot = Parent == null;
            if (IsRoot)
            {
                var RootNode = new Node
                {
                    Name = RootName,
                    Item = Item,
                    Parent = null,
                    IsDirectory = true
                };
                var Seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var Child in ((Dir)Item).Items)
                    RootNode.Children.Add(BuildChild(Child, RootNode, Seen, 1, L));
                return RootNode;
            }
            return BuildChild(Item, Parent, null, 0, L);
        }

        private Node BuildChild(FilesystemItem Item, Node Parent, HashSet<string> Seen,
            int Depth, LayoutPlan L)
        {
            string Name = Item.ShortFilename ?? "";
            if ((Name.Length == 0) || (Name == ".") || (Name == "..") || Name.Contains("/") || Name.Contains("\0"))
                throw new InvalidOperationException("Invalid AdvFS name '" + Name + "'");
            byte[] NameBytes = Encoding.UTF8.GetBytes(Name);
            if ((NameBytes.Length == 0) || (NameBytes.Length > 255))
                throw new InvalidOperationException("AdvFS filename must be 1..255 UTF-8 bytes: '" + Name + "'");
            if (Seen != null)
            {
                if (!Seen.Add(Name))
                    throw new InvalidOperationException("Duplicate AdvFS name '" + Name + "'");
            }
            if (Depth > 64)
                throw new InvalidOperationException("AdvFS directory nesting is too deep");

            var N = new Node { Name = Name, Item = Item, Parent = Parent };
            switch (Item.ItemType)
            {
                case FilesystemItemType.Directory:
                    N.IsDirectory = true;
                    var Dir = (Dir)Item;
                    var ChildSeen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var C in Dir.Items)
                        N.Children.Add(BuildChild(C, N, ChildSeen, Depth + 1, L));
                    break;
                case FilesystemItemType.File:
                    var F = (File)Item;
                    if (F.HardlinkId.HasValue &&
                        L.HardlinkMap.TryGetValue(F.HardlinkId.Value, out Node Canon) && (Canon != null))
                    {
                        N.IsAlias = true;
                        N.Canonical = Canon;
                        N.Content = Canon.Content;
                        Canon.HardlinkCount++;
                        return N;
                    }
                    N.Content = F.Content ?? Array.Empty<byte>();
                    if (N.Content.LongLength > Int32.MaxValue)
                        throw new InvalidOperationException("AdvFS file is too large");
                    for (int I = 0; I < F.FileRanges.Count; I++)
                        N.Ranges.Add(F.FileRanges[I]);
                    if (F.HardlinkId.HasValue)
                        L.HardlinkMap[F.HardlinkId.Value] = N;
                    break;
                case FilesystemItemType.SymLink:
                    N.IsSymLink = true;
                    string Target = ((SymLink)Item).Target ?? "";
                    N.Content = Encoding.UTF8.GetBytes(Target);
                    break;
                case FilesystemItemType.Character:
                    N.IsChar = true;
                    var CItem = (NyaFs.Filesystem.Universal.Items.Char)Item;
                    N.Major = CItem.Major;
                    N.Minor = CItem.Minor;
                    ValidateDevice(N);
                    break;
                case FilesystemItemType.Block:
                    N.IsBlock = true;
                    var BItem = (Block)Item;
                    N.Major = BItem.Major;
                    N.Minor = BItem.Minor;
                    ValidateDevice(N);
                    break;
                case FilesystemItemType.Fifo:
                    N.IsFifo = true;
                    break;
                case FilesystemItemType.Socket:
                    N.IsSocket = true;
                    break;
                default:
                    throw new InvalidOperationException(
                        "Unsupported AdvFS filesystem item type " + Item.ItemType);
            }
            return N;
        }

        private static void ValidateDevice(Node N)
        {
            if ((N.Major > 0xFFFFFFu) || (N.Minor > 0xFFu))
                throw new InvalidOperationException(
                    "AdvFS device numbers support major 0..0xFFFFFF and minor 0..255");
            N.Dev = (N.Major << 8) | N.Minor;
        }

        private static void AddPreorder(Node N, LayoutPlan L)
        {
            L.Nodes.Add(N);
            foreach (Node C in N.Children)
                AddPreorder(C, L);
        }

        private static int EncodeDirEntry(byte[] Page, int Pos, string Name, uint TagNum)
        {
            byte[] Nb = Encoding.UTF8.GetBytes(Name);
            if ((Nb.Length == 0) || (Nb.Length > 255))
                throw new InvalidOperationException("Invalid directory entry name");
            int Pad = 4 - (Nb.Length % 4);
            int Size = 8 + Nb.Length + Pad + 8;
            WriteU32(Page, Pos, TagNum);
            WriteU16(Page, Pos + 4, (ushort)Size);
            WriteU16(Page, Pos + 6, (ushort)Nb.Length);
            Buffer.BlockCopy(Nb, 0, Page, Pos + 8, Nb.Length);
            int TagOff = Pos + 8 + Nb.Length + Pad;
            WriteU32(Page, TagOff, TagNum);
            WriteU32(Page, TagOff + 4, TagSeq);
            return Size;
        }

        private static void WriteFreeEntry(byte[] Page, int Pos, int Size)
        {
            if ((Size < 8) || (Pos < 0) || (Pos + 8 > Page.Length))
                return;
            WriteU32(Page, Pos, 0);
            WriteU16(Page, Pos + 4, (ushort)Size);
            WriteU16(Page, Pos + 6, 0);
        }

        private static void FinishDirectoryPage(byte[] Page, int LastEntryStart)
        {
            // The trailer sits at 8180 in block 15. When block 15 is unused or
            // partially used, a free entry starting at block 15 offset 0/Off
            // spans to byte 512 and the parser skips the trailer bytes.
            WriteU32(Page, 8180, (uint)LastEntryStart);
            WriteU32(Page, 8184, 0);
            WriteU32(Page, 8188, 1);
        }

        private void BuildDirectoryPages(Node Dir)
        {
            Dir.Pages.Clear();
            var Entries = new List<(string Name, uint Tag)>
            {
                (".", Dir.TagNum),
                ("..", (Dir.Parent ?? Dir).TagNum)
            };
            foreach (Node C in Dir.Children)
                Entries.Add((C.Name, C.TagNum));

            byte[] Page = new byte[PageSize];
            int Block = 0;
            int Off = 0;
            int LastEntryStart = 0;
            bool HasEntry = false;

            void ClosePage()
            {
                if (HasEntry)
                {
                    if ((Off > 0) && (Off < 512))
                        WriteFreeEntry(Page, Block * BlockSize + Off, 512 - Off);
                    for (int B = Block + 1; B < 16; B++)
                        WriteFreeEntry(Page, B * BlockSize, 512);
                }
                else
                {
                    for (int B = 0; B < 16; B++)
                        WriteFreeEntry(Page, B * BlockSize, 512);
                }
                FinishDirectoryPage(Page, LastEntryStart);
                Dir.Pages.Add(Page);
            }

            foreach (var E in Entries)
            {
                byte[] Nb = Encoding.UTF8.GetBytes(E.Name);
                int Pad = 4 - (Nb.Length % 4);
                int Size = 8 + Nb.Length + Pad + 8;
                while (true)
                {
                    int Limit = (Block == 15) ? (8180 - 15 * BlockSize) : BlockSize;
                    if ((Off + Size) <= Limit)
                        break;
                    if ((Off > 0) && (Off < 512))
                        WriteFreeEntry(Page, Block * BlockSize + Off, 512 - Off);
                    Block++;
                    Off = 0;
                    if (Block >= 16)
                    {
                        ClosePage();
                        Page = new byte[PageSize];
                        Block = 0;
                        Off = 0;
                        LastEntryStart = 0;
                        HasEntry = false;
                    }
                }
                int Pos = Block * BlockSize + Off;
                LastEntryStart = Pos;
                EncodeDirEntry(Page, Pos, E.Name, E.Tag);
                HasEntry = true;
                Off += Size;
                if (Off == 512)
                {
                    // Entry filled the block exactly; advance to the next block
                    // for the next entry.
                    if (Block == 15)
                    {
                        ClosePage();
                        Page = new byte[PageSize];
                        Block = 0;
                        Off = 0;
                        LastEntryStart = 0;
                        HasEntry = false;
                    }
                    else
                    {
                        Block++;
                        Off = 0;
                    }
                }
            }
            ClosePage();
        }

        private static int ComputeExtentDescriptorCount(Node N)
        {
            if (N.IsDirectory)
                return 2;
            if (N.FullExtentPages <= 0)
                return 1;
            int Runs = 0;
            bool Started = false;
            bool PrevData = false;
            for (int I = 0; I < N.FullExtentPages; I++)
            {
                bool IsData = N.Kinds[I] == FileRangeKind.Data;
                if (!Started)
                {
                    Started = true;
                    PrevData = IsData;
                    Runs = 1;
                }
                else if (IsData != PrevData)
                {
                    Runs++;
                    PrevData = IsData;
                }
            }
            return Runs + 1; // + final terminator boundary
        }

        private static List<(uint BsPage, uint VdBlk)> BuildNodeDescriptors(Node N)
        {
            var Desc = new List<(uint, uint)>();
            if (N.IsDirectory)
            {
                Desc.Add((0, N.DataStartPage * BlocksPerPage));
                Desc.Add(((uint)N.Pages.Count, XtntTerm));
                return Desc;
            }
            if (N.FullExtentPages <= 0)
            {
                Desc.Add((0, XtntTerm));
                return Desc;
            }
            int DataOrdinal = 0;
            int I = 0;
            while (I < N.FullExtentPages)
            {
                bool IsData = N.Kinds[I] == FileRangeKind.Data;
                int Start = I;
                while ((I < N.FullExtentPages) && ((N.Kinds[I] == FileRangeKind.Data) == IsData))
                    I++;
                int Len = I - Start;
                uint Blk;
                if (IsData)
                {
                    Blk = (N.DataStartPage + (uint)DataOrdinal) * BlocksPerPage;
                    DataOrdinal += Len;
                }
                else
                {
                    Blk = XtntTerm;
                }
                Desc.Add(((uint)Start, Blk));
            }
            Desc.Add(((uint)N.FullExtentPages, XtntTerm));
            return Desc;
        }

        private static byte[] BuildXtnTsBodyEx(List<(uint BsPage, uint VdBlk)> Desc,
            uint ChainRaw, out List<byte[]> OverflowBodies)
        {
            var B = new byte[76];
            WriteU32(B, 0, 0);
            WriteU32(B, 4, 0);
            WriteU32(B, 8, ChainRaw);
            WriteU32(B, 20, BlocksPerPage);
            WriteU16(B, 56, 1);
            int Primary = Math.Min(2, Desc.Count);
            WriteU16(B, 58, (ushort)Primary);
            for (int I = 0; I < Primary; I++)
            {
                WriteU32(B, 60 + I * 8, Desc[I].BsPage);
                WriteU32(B, 64 + I * 8, Desc[I].VdBlk);
            }
            OverflowBodies = new List<byte[]>();
            int Idx = 2;
            while (Idx < Desc.Count)
            {
                int Chunk = Math.Min(32, Desc.Count - Idx);
                var Body = new byte[260];
                WriteU16(Body, 0, BlocksPerPage);
                WriteU16(Body, 2, (ushort)Chunk);
                for (int I = 0; I < Chunk; I++)
                {
                    WriteU32(Body, 4 + I * 8, Desc[Idx + I].BsPage);
                    WriteU32(Body, 8 + I * 8, Desc[Idx + I].VdBlk);
                }
                OverflowBodies.Add(Body);
                Idx += Chunk;
            }
            return B;
        }

        private static byte[] BuildXtnTsBody(uint DataStartPage, int Pages)
        {
            var B = new byte[76];
            WriteU32(B, 0, 0); // append
            WriteU32(B, 20, BlocksPerPage);
            WriteU16(B, 56, 1);
            if (Pages <= 0)
            {
                WriteU16(B, 58, 1);
                WriteU32(B, 60, 0);
                WriteU32(B, 64, XtntTerm);
            }
            else
            {
                WriteU16(B, 58, 2);
                WriteU32(B, 60, 0);
                WriteU32(B, 64, DataStartPage * BlocksPerPage);
                WriteU32(B, 68, (uint)Pages);
                WriteU32(B, 72, XtntTerm);
            }
            return B;
        }

        private static byte[] BuildBfsAttrBody(string Name, long DomainSec, int DomainUsec)
        {
            var B = new byte[216];
            WriteI32(B, 0, (int)DomainSec);
            WriteI32(B, 4, DomainUsec);
            WriteU32(B, 8, 1); // dirTag.num
            WriteU32(B, 12, TagSeq);
            WriteU32(B, 16, 1); // frag tag num
            WriteU32(B, 20, TagSeq);
            WriteU16(B, 48, 1); // VALID
            WriteU32(B, 76, 0);
            WriteU32(B, 80, 0);
            WriteU32(B, 84, 0755);
            byte[] Nb = Encoding.ASCII.GetBytes(Name);
            int Copy = Math.Min(Nb.Length, 31);
            Buffer.BlockCopy(Nb, 0, B, 88, Copy);
            B[88 + Copy] = 0;
            return B;
        }

        private static (int Sec, int Usec) ToUnix(DateTime When)
        {
            if (When <= new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                return (0, 0);
            DateTime Utc = (When.Kind == DateTimeKind.Local)
                ? When.ToUniversalTime()
                : DateTime.SpecifyKind(When, DateTimeKind.Utc);
            long Sec = new DateTimeOffset(Utc).ToUnixTimeSeconds();
            if (Sec > Int32.MaxValue)
                Sec = Int32.MaxValue;
            int Usec = (int)((Utc.Ticks % TimeSpan.TicksPerSecond) / 10);
            return ((int)Sec, Usec);
        }

        private static byte[] BuildFsStatBody(uint TagNum, uint Mode, uint Uid, uint Gid,
            ulong Size, uint Nlink, uint ParentTagNum, DateTime Modified,
            uint FragSlot = 0, uint FragType = 0, uint FragPageOffset = 0, uint Dev = 0)
        {
            var B = new byte[88];
            WriteU32(B, 0, TagNum);
            WriteU32(B, 4, TagSeq);
            WriteU32(B, 8, Mode);
            WriteU32(B, 12, Dev);
            WriteU32(B, 16, Uid);
            WriteU32(B, 20, Gid);
            WriteU64(B, 24, Size);
            var (Sec, Usec) = ToUnix(Modified);
            WriteI32(B, 32, Sec);
            WriteI32(B, 36, Usec);
            WriteI32(B, 40, Sec);
            WriteI32(B, 44, Usec);
            WriteI32(B, 48, Sec);
            WriteI32(B, 52, Usec);
            WriteU32(B, 56, 0);
            WriteU32(B, 60, ParentTagNum);
            WriteU32(B, 64, TagSeq);
            WriteU32(B, 68, FragSlot);
            WriteU32(B, 72, FragType);
            WriteU32(B, 76, Nlink);
            WriteU32(B, 80, FragPageOffset);
            WriteU32(B, 84, 0);
            return B;
        }

        private static void InitMcellNIL(byte[] Page, int LocalCell)
        {
            int O = 16 + LocalCell * 292 + 24;
            WriteU32(Page, O, 4);
        }

        private static void WriteMcell(byte[] Page, int LocalCell,
            uint TagNum, uint TagSeqNum, uint SetNum, uint SetSeqNum,
            uint NextRaw, params (byte Type, byte[] Body)[] Records)
        {
            int O = 16 + LocalCell * 292;
            Array.Clear(Page, O, 292);
            WriteU32(Page, O, NextRaw);
            WriteU16(Page, O + 4, 0);
            WriteU16(Page, O + 6, 0);
            WriteU32(Page, O + 8, TagNum);
            WriteU32(Page, O + 12, TagSeqNum);
            WriteU32(Page, O + 16, SetNum);
            WriteU32(Page, O + 20, SetSeqNum);
            int P = O + 24;
            int End = O + 292;
            foreach (var R in Records)
            {
                int Bcnt = 4 + R.Body.Length;
                if ((P + Bcnt + 4) > End)
                    throw new InvalidOperationException("AdvFS mcell record area overflow");
                WriteU32(Page, P, ((uint)R.Type << 16) | (uint)Bcnt);
                Buffer.BlockCopy(R.Body, 0, Page, P + 4, R.Body.Length);
                P += (Bcnt + 3) & ~3;
            }
            WriteU32(Page, P, 4); // NIL terminator
        }

        private static void FillOtherCells(byte[] Page)
        {
            for (int C = 0; C < 28; C++)
                InitMcellNIL(Page, C);
        }

        private static void PutPage(byte[] Image, int PageNum, byte[] Page, int SrcOff = 0)
        {
            Buffer.BlockCopy(Page, SrcOff, Image, PageNum * PageSize, PageSize);
        }

        private byte[] Render(LayoutPlan L)
        {
            byte[] Image = new byte[(int)(L.VolumePages * PageSize)];
            uint DomainSecU = unchecked((uint)(int)L.DomainSec);
            uint DomainUsecU = unchecked((uint)L.DomainUsec);
            uint VolBlocks = (uint)(L.VolumePages * BlocksPerPage);

            // Page 1: legacy fake superblock (magic at offset 1372).
            var Fake = new byte[PageSize];
            WriteU32(Fake, MagicOffset, Magic);
            PutPage(Image, MagicPage, Fake);

            int Ver = L.OdsVersion;
            bool V4 = Ver >= 4;
            int FilesetPrimaryCell = V4 ? 1 : 6;
            int FilesetAttrCell = V4 ? 2 : 7;
            int FragCell = V4 ? 3 : 8;
            int RootCell = V4 ? 4 : 9;
            int FirstUserCell = RootCell + 1;

            var Vd = new byte[36];
            WriteI32(Vd, 0, (int)L.DomainSec);
            WriteI32(Vd, 4, L.DomainUsec);
            WriteU32(Vd, 8, 2); // cleanly dismounted
            WriteU16(Vd, 12, 1);
            WriteU32(Vd, 16, VolBlocks);
            WriteU32(Vd, 20, BlocksPerPage);
            WriteU32(Vd, 24, BlocksPerPage);
            WriteU32(Vd, 28, 128);
            WriteU32(Vd, 32, 1);
            var Dmn = new byte[20];
            WriteI32(Dmn, 0, (int)L.DomainSec);
            WriteI32(Dmn, 4, L.DomainUsec);
            WriteU32(Dmn, 8, 256);
            WriteU32(Dmn, 12, RootSetTagNum);
            WriteU32(Dmn, 16, 0);
            var Mattr = new byte[48];
            WriteU32(Mattr, 0, 1);
            WriteU32(Mattr, 12, 0);
            WriteU32(Mattr, 16, 0);
            WriteU32(Mattr, 20, 0755);
            WriteU16(Mattr, 24, 1);
            WriteU16(Mattr, 26, 0);
            WriteU32(Mattr, 28, RootSetTagNum);
            WriteU32(Mattr, 32, 0);
            WriteU32(Mattr, 36, 0xFFFFFFF7u);
            WriteU32(Mattr, 40, 0);
            WriteU32(Mattr, 44, 512);

            // BMT pages.
            var BmtPageBufs = new byte[L.BmtPages][];
            for (int P = 0; P < L.BmtPages; P++)
            {
                BmtPageBufs[P] = new byte[PageSize];
                FillOtherCells(BmtPageBufs[P]);
                WriteU32(BmtPageBufs[P], 12, ((uint)Ver << 27) | (uint)P);
                WriteU32(BmtPageBufs[P], 4, (P + 1 < L.BmtPages) ? (uint)(P + 1) : 0xFFFFFFFFu);
            }
            bool[] UsedCells = new bool[L.BmtPages * 28];
            void PutBmtCell(int GlobalCell, uint TagNum, uint SetNum, uint SetSeq,
                uint NextGlobalCell, params (byte Type, byte[] Body)[] Records)
            {
                int PageIdx = GlobalCell / 28;
                int Local = GlobalCell % 28;
                uint NextRaw = 0;
                if (NextGlobalCell != 0xFFFFFFFFu)
                    NextRaw = ((uint)(NextGlobalCell / 28) << 5) | (uint)(NextGlobalCell % 28);
                WriteMcell(BmtPageBufs[PageIdx], Local, TagNum, TagSeq,
                    SetNum, SetSeq, NextRaw, Records);
                UsedCells[GlobalCell] = true;
            }
            void PutNodeCell(int GlobalCell, Node N, uint TagNum, uint Mode,
                uint Nlink, ulong Size, uint ParentTag, uint FragSlot,
                uint FragType, uint FragPageOffset, uint Dev)
            {
                var Desc = BuildNodeDescriptors(N);
                int OverflowFirst = GlobalCell + 1;
                uint ChainRaw = (N.OverflowCells > 0)
                    ? (((uint)(OverflowFirst / 28) << 5) | (uint)(OverflowFirst % 28))
                    : 0u;
                byte[] XtnBody = BuildXtnTsBodyEx(Desc, ChainRaw, out List<byte[]> OverflowBodies);
                if (OverflowBodies.Count != N.OverflowCells)
                    throw new InvalidOperationException("AdvFS extent overflow cell mismatch");
                int InlineCell = GlobalCell + 1 + N.OverflowCells;
                uint NextCell = (N.InlineExtraCell > 0) ? (uint)InlineCell : 0xFFFFFFFFu;
                var RecList = new List<(byte Type, byte[] Body)>
                {
                    (TypeXtnTs, XtnBody),
                    (TypeFsStat, BuildFsStatBody(TagNum, Mode, N.Item.User, N.Item.Group,
                        Size, Nlink, ParentTag, N.Item.Modified,
                        FragSlot, FragType, FragPageOffset, Dev))
                };
                if (N.Inline && (N.Content.Length <= InlinePrimaryMax))
                    RecList.Add((TypeFsData, N.Content));
                PutBmtCell(GlobalCell, TagNum, 1, TagSeq, NextCell, RecList.ToArray());
                for (int I = 0; I < OverflowBodies.Count; I++)
                {
                    int OCell = OverflowFirst + I;
                    uint NextG = (I + 1 < OverflowBodies.Count)
                        ? (uint)(OCell + 1) : 0xFFFFFFFFu;
                    PutBmtCell(OCell, TagNum, 1, TagSeq, NextG,
                        (TypeXtraXtnTs, OverflowBodies[I]));
                }
                if (N.InlineExtraCell > 0)
                    PutBmtCell(InlineCell, TagNum, 1, TagSeq, 0xFFFFFFFFu,
                        (TypeFsData, N.Content));
            }

            if (V4)
            {
                // Page 2: RBMT page 0 (ODS v4).
                var Rbmt = new byte[PageSize];
                FillOtherCells(Rbmt);
                WriteU32(Rbmt, 12, (4u << 27) | 0u);
                WriteU32(Rbmt, 4, 0);
                WriteU32(Rbmt, 0, (0u << 5) | 7u);
                WriteU32(Rbmt, 8, 20);
                WriteMcell(Rbmt, 0, 0xFFFFFFFFu, 0, RootSetTagNum, 0, 6u,
                    (TypeXtnTs, BuildXtnTsBody((uint)RootPageFirst, 1)));
                WriteMcell(Rbmt, 1, 0xFFFFFFFFu, 1, RootSetTagNum, 0, 0,
                    (TypeXtnTs, BuildXtnTsBody((uint)L.SbmFirstPage, L.SbmPages)));
                WriteMcell(Rbmt, 2, 0xFFFFFFFFu, 2, RootSetTagNum, 0, 0,
                    (TypeXtnTs, BuildXtnTsBody((uint)L.BfsdirFirstPage, 1)));
                WriteMcell(Rbmt, 3, 0xFFFFFFFFu, 3, RootSetTagNum, 0, 0,
                    (TypeXtnTs, BuildXtnTsBody(0, 0)));
                WriteMcell(Rbmt, 4, 0xFFFFFFFFu, 4, RootSetTagNum, 0, 0,
                    (TypeXtnTs, BuildXtnTsBody((uint)L.BmtFirstPage, L.BmtPages)));
                WriteMcell(Rbmt, 5, 0xFFFFFFFFu, 5, RootSetTagNum, 0, 0,
                    (TypeXtnTs, BuildXtnTsBody(0, 2)));
                WriteMcell(Rbmt, 6, 0xFFFFFFFFu, 0, RootSetTagNum, 0, 0,
                    ((byte)3, Vd), ((byte)4, Dmn), ((byte)15, Mattr));
                PutPage(Image, RootPageFirst, Rbmt);
            }
            else
            {
                // ODS v3: page 2 is BMT page 0 and holds the reserved cells.
                PutBmtCell(0, 0xFFFFFFFFu, RootSetTagNum, 0, 0xFFFFFFFFu,
                    (TypeXtnTs, BuildXtnTsBody((uint)L.BmtFirstPage, L.BmtPages)));
                PutBmtCell(1, 0xFFFFFFFFu, RootSetTagNum, 0, 0xFFFFFFFFu,
                    (TypeXtnTs, BuildXtnTsBody((uint)L.SbmFirstPage, L.SbmPages)));
                PutBmtCell(2, 0xFFFFFFFFu, RootSetTagNum, 0, 0xFFFFFFFFu,
                    (TypeXtnTs, BuildXtnTsBody((uint)L.BfsdirFirstPage, 1)));
                PutBmtCell(3, 0xFFFFFFFFu, RootSetTagNum, 0, 0xFFFFFFFFu,
                    (TypeXtnTs, BuildXtnTsBody(0, 0)));
                PutBmtCell(4, 0xFFFFFFFFu, RootSetTagNum, 0, 0xFFFFFFFFu,
                    ((byte)3, Vd), ((byte)4, Dmn), ((byte)15, Mattr));
                PutBmtCell(5, 0xFFFFFFFFu, RootSetTagNum, 0, 0xFFFFFFFFu,
                    (TypeXtnTs, BuildXtnTsBody(0, 2)));
            }

            PutBmtCell(FilesetPrimaryCell, 1, RootSetTagNum, 0, (uint)FilesetAttrCell,
                (TypeXtnTs, BuildXtnTsBody((uint)L.TagDirFirstPage, L.TagDirPages)));
            PutBmtCell(FilesetAttrCell, 1, RootSetTagNum, 0, 0xFFFFFFFFu,
                (TypeBfsAttr, BuildBfsAttrBody(FilesetName, L.DomainSec, L.DomainUsec)));
            // Tag 1: fileset frag file (real 1 KiB slot storage when frag tails are used).
            var FragDesc = new List<(uint BsPage, uint VdBlk)>();
            if (L.FragDataPages > 0)
            {
                FragDesc.Add((0, (uint)L.FragStartPage * BlocksPerPage));
                FragDesc.Add(((uint)L.FragDataPages, XtntTerm));
            }
            else
            {
                FragDesc.Add((0, XtntTerm));
            }
            byte[] FragXtn = BuildXtnTsBodyEx(FragDesc, 0, out List<byte[]> FragOverflow);
            if (FragOverflow.Count != 0)
                throw new InvalidOperationException("AdvFS frag extent overflow");
            PutBmtCell(FragCell, 1, 1, TagSeq, 0xFFFFFFFFu,
                (TypeXtnTs, FragXtn),
                (TypeFsStat, BuildFsStatBody(1, ModeReg | 0644u, 0, 0,
                    (ulong)L.FragBuffer.Length, 1, 2, DateTime.UtcNow)));

            var TagCells = new Dictionary<uint, int>();
            TagCells[1] = FragCell;
            TagCells[2] = RootCell;
            foreach (Node N in L.Nodes)
                if ((N != L.Root) && !N.IsAlias)
                    TagCells[N.TagNum] = N.BmtCell;

            // Root directory tag 2.
            {
                Node R = L.Root;
                uint Perm = R.Item.Mode & 0xFFF;
                if (Perm == 0)
                    Perm = 0755;
                int ChildDirs = 0;
                foreach (Node C in R.Children)
                    if (C.IsDirectory)
                        ChildDirs++;
                PutNodeCell(RootCell, R, 2, ModeDir | Perm, (uint)(2 + ChildDirs),
                    (ulong)R.Pages.Count * PageSize, 2, 0, 0, 0, 0);
            }
            int Cell = FirstUserCell;
            foreach (Node N in L.Nodes)
            {
                if ((N == L.Root) || N.IsAlias)
                    continue;
                uint Perm = N.Item.Mode & 0xFFF;
                uint Mode;
                uint Nlink = 1;
                ulong Size;
                if (N.IsDirectory)
                {
                    int SubDirs = 0;
                    foreach (Node C in N.Children)
                        if (C.IsDirectory)
                            SubDirs++;
                    Mode = ModeDir | Perm;
                    Nlink = (uint)(2 + SubDirs);
                    Size = (ulong)N.Pages.Count * PageSize;
                }
                else if (N.IsChar)
                {
                    Mode = ModeChar | Perm;
                    Size = 0;
                }
                else if (N.IsBlock)
                {
                    Mode = ModeBlock | Perm;
                    Size = 0;
                }
                else if (N.IsFifo)
                {
                    Mode = ModeFifo | Perm;
                    Size = 0;
                }
                else if (N.IsSocket)
                {
                    Mode = ModeSocket | Perm;
                    Size = 0;
                }
                else if (N.IsSymLink)
                {
                    Mode = ModeLink | Perm;
                    Size = (ulong)N.Content.Length;
                }
                else
                {
                    Mode = ModeReg | Perm;
                    Size = (ulong)N.Content.Length;
                    Nlink = (uint)N.HardlinkCount;
                }
                uint ParentTag = (N.Parent == null) ? 2u : N.Parent.TagNum;
                uint FSlot = N.UseFrag ? (uint)N.FragSlot : 0u;
                uint FType = N.UseFrag ? (uint)N.FragType : 0u;
                uint FPage = N.UseFrag ? (uint)N.FullExtentPages : 0u;
                PutNodeCell(Cell, N, N.TagNum, Mode, Nlink, Size, ParentTag,
                    FSlot, FType, FPage, N.Dev);
                N.BmtCell = Cell;
                Cell += 1 + N.OverflowCells + N.InlineExtraCell;
            }
            for (int P = 0; P < L.BmtPages; P++)
            {
                int Used = 0;
                for (int C = 0; C < 28; C++)
                    if (UsedCells[P * 28 + C])
                        Used++;
                WriteU32(BmtPageBufs[P], 8, (uint)(28 - Used));
                WriteU32(BmtPageBufs[P], 0, ((uint)P << 5) | 0u);
                PutPage(Image, L.BmtFirstPage + P, BmtPageBufs[P]);
            }

            // BFSDIR tag directory page.
            {
                var Bfs = new byte[PageSize];
                WriteU32(Bfs, 0, 0);
                WriteU32(Bfs, 4, 0);
                WriteU16(Bfs, 8, 2);
                WriteU16(Bfs, 10, 1);
                WriteU16(Bfs, 12, 0);
                WriteU16(Bfs, 14, 0);
                WriteU32(Bfs, 16, 2); // anchor free list head
                WriteU32(Bfs, 20, 1);
                WriteU16(Bfs, 16 + 1 * 8, 0x8001);
                WriteU16(Bfs, 16 + 1 * 8 + 2, 1);
                uint PrimRaw = ((uint)(FilesetPrimaryCell / 28) << 5) | (uint)(FilesetPrimaryCell % 28);
                WriteU32(Bfs, 16 + 1 * 8 + 4, PrimRaw);
                for (int I = 2; I < 1022; I++)
                {
                    WriteU16(Bfs, 16 + I * 8, 0);
                    WriteU16(Bfs, 16 + I * 8 + 2, 0);
                    WriteU32(Bfs, 16 + I * 8 + 4, (I + 1 < 1022) ? (uint)(I + 1) : 0u);
                }
                PutPage(Image, L.BfsdirFirstPage, Bfs);
            }

            // Fileset tag directory pages.
            var TagPages = new byte[L.TagDirPages][];
            for (int P = 0; P < L.TagDirPages; P++)
            {
                TagPages[P] = new byte[PageSize];
                WriteU32(TagPages[P], 0, (uint)P);
                WriteU32(TagPages[P], 4, 0);
                WriteU16(TagPages[P], 8, 2);
                WriteU16(TagPages[P], 10, 0);
                WriteU16(TagPages[P], 12, 0);
                WriteU16(TagPages[P], 14, 0);
            }
            if (TagPages[0].Length > 0)
            {
                WriteU32(TagPages[0], 16, 0);
                WriteU32(TagPages[0], 20, 1);
            }
            int Alloc0 = 0;
            for (uint T = 1; T <= L.MaxTagNum; T++)
            {
                if (!TagCells.TryGetValue(T, out int BCell))
                    continue;
                int P = (int)(T / 1022u);
                int Idx = (int)(T % 1022u);
                if ((P < 0) || (P >= L.TagDirPages))
                    continue;
                int Off = 16 + Idx * 8;
                WriteU16(TagPages[P], Off, 0x8001);
                WriteU16(TagPages[P], Off + 2, 1);
                uint Raw = ((uint)(BCell / 28) << 5) | (uint)(BCell % 28);
                WriteU32(TagPages[P], Off + 4, Raw);
                if (P == 0)
                    Alloc0++;
                else
                    WriteU16(TagPages[P], 10, (ushort)(ReadU16(TagPages[P], 10) + 1));
            }
            WriteU16(TagPages[0], 10, (ushort)Alloc0);
            for (int P = 0; P < L.TagDirPages; P++)
            {
                // Fill unused slots with a simple free chain (not used by readers,
                // kept tidy for compatibility with inspect tools).
                int Start = (P == 0) ? 1 : 0;
                for (int I = Start; I < 1022; I++)
                {
                    uint T = (uint)(P * 1022 + I);
                    if (TagCells.ContainsKey(T))
                        continue;
                    int Off = 16 + I * 8;
                    if (ReadU16(TagPages[P], Off) != 0)
                        continue;
                    WriteU16(TagPages[P], Off, 0);
                    WriteU32(TagPages[P], Off + 4, 0);
                }
                PutPage(Image, L.TagDirFirstPage + P, TagPages[P]);
            }

            // Frag data pages (1 KiB slot storage).
            if (L.FragDataPages > 0)
                Buffer.BlockCopy(L.FragBuffer, 0, Image, L.FragStartPage * PageSize,
                    L.FragBuffer.Length);

            // Node data pages.
            foreach (Node N in L.Nodes)
            {
                if (N.IsDirectory)
                {
                    int BaseOff = (int)(N.DataStartPage * PageSize);
                    for (int P = 0; P < N.Pages.Count; P++)
                        Buffer.BlockCopy(N.Pages[P], 0, Image,
                            BaseOff + P * PageSize, PageSize);
                }
                else if (N.AllocatedDataPages > 0)
                {
                    int Physical = (int)N.DataStartPage;
                    for (int P = 0; P < N.FullExtentPages; P++)
                    {
                        if (N.Kinds[P] != FileRangeKind.Data)
                            continue;
                        long Src = (long)P * PageSize;
                        int Len = (int)Math.Min(PageSize, Math.Max(0, N.Content.Length - Src));
                        if (Len > 0)
                            Buffer.BlockCopy(N.Content, (int)Src, Image,
                                Physical * PageSize, Len);
                        Physical++;
                    }
                }
            }

            // SBM pages (allocated pages including SBM itself).
            long AllocEnd = (long)L.SbmFirstPage + L.SbmPages;
            for (int SP = 0; SP < L.SbmPages; SP++)
            {
                var Sbm = new byte[PageSize];
                long StartBit = (long)SP * SbmBitsPerPage;
                long EndBit = StartBit + SbmBitsPerPage;
                if (EndBit > AllocEnd)
                    EndBit = AllocEnd;
                if (StartBit < AllocEnd)
                {
                    for (long Bit = StartBit; Bit < EndBit; Bit++)
                    {
                        int Local = (int)(Bit - StartBit);
                        int Word = Local / 32;
                        int B = Local % 32;
                        int Off = 8 + Word * 4;
                        uint WordVal = BitConverter.ToUInt32(Sbm, Off);
                        WordVal |= 1u << B;
                        WriteU32(Sbm, Off, WordVal);
                    }
                }
                uint Xor = 0;
                for (int W = 0; W < 2046; W++)
                    Xor ^= BitConverter.ToUInt32(Sbm, 8 + W * 4);
                WriteU32(Sbm, 4, Xor);
                PutPage(Image, L.SbmFirstPage + SP, Sbm);
            }
            return Image;
        }

        private static ushort ReadU16(byte[] B, int O) =>
            (ushort)(B[O] | (B[O + 1] << 8));
    }
}
