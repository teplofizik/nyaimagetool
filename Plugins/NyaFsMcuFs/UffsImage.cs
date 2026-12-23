using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// RT-Thread UFFS (Ultra-low-cost Flash File System) raw NAND image parser.
    ///
    /// The format has no superblock. Each physical NAND page is stored as
    /// page_data_size bytes followed by spare_size bytes. The 8-byte tag in
    /// the spare area identifies the owning object/page:
    ///   first word (little-endian): dirty:1, valid:1, type:2, block_ts:2,
    ///     data_len:12, serial:14
    ///   second word: parent:10, page_id:6, reserved:4, tag_ecc:12
    /// Default UFFS spare layout (block_status_offs = 5, soft ECC):
    ///   spare[0..4] = tag[0..4], spare[5] = bad block marker (0xFF good),
    ///   spare[6..8] = tag[5..7], spare[9..9+ecc] = page ECC,
    ///   spare[spare_data_size-1] = seal byte (0 = sealed, 0xFF = erased).
    /// Page data starts with a 4-byte mini header (status, reserved, CRC16).
    ///
    /// Object model:
    ///   DIR  block: page 0 holds a 152-byte uffs_FileInfo (name/attr/time).
    ///   FILE block: page 0 is uffs_FileInfo; pages 1.. hold file bytes.
    ///   DATA block: parent = file serial, serial = fdn (1-based), pages hold
    ///               continuation bytes after the file block's pages.
    ///   Root directory is implicit serial 0; directory entries are DIR/FILE
    ///   blocks whose tag parent equals the directory serial.
    /// Multiple blocks/page copies with the same identity can exist after an
    /// interrupted block recovery. UFFS keeps the block with the OLDER
    /// 2-bit/mod-3 timestamp (the complete copy) and the highest physical
    /// page for a duplicate logical page_id. Bad blocks (spare status byte
    /// != 0xFF) are skipped. Duplicate resolution in this reader mirrors
    /// uffs_tree.c / uffs_buf.c.
    ///
    /// Reference: RT-Thread-packages/uffs (src/uffs/uffs_flash.c,
    /// uffs_tree.c, uffs_buf.c, uffs_public.c, uffs_fs.c).
    /// </summary>
    public sealed class UffsImage
    {
        public const int FileInfoSize = 152;
        public const int MiniHeaderSize = 4;
        public const int TagSize = 8;
        public const int MaxNameLength = 128;
        public const int MaxPageDataSize = 4096;
        public const int MinPageDataSize = 256;
        public const int MaxPagesPerBlock = 64;
        public const int MaxStatusOffset = 127;
        public const long MaxSize = 128L * 1024 * 1024;
        public const int MaxSpareSize = 128;

        public const uint ModeDirWritable = 0x1ED;   // 0755
        public const uint ModeDirReadOnly = 0x16D;   // 0555
        public const uint ModeFileWritable = 0x1A4;  // 0644
        public const uint ModeFileReadOnly = 0x124;  // 0444
        public const uint RootMode = ModeDirWritable;

        public const uint FileAttrWrite = 0x01;
        public const uint FileAttrDir = 0x80;

        public const int TypeDir = 0;
        public const int TypeFile = 1;
        public const int TypeData = 2;

        public sealed class Geometry
        {
            public readonly int PageDataSize;
            public readonly int SpareSize;
            public readonly int PagesPerBlock;
            public readonly int TotalBlocks;
            public readonly int StatusOffset;
            public readonly bool HasEcc;

            public Geometry(int PageDataSize, int SpareSize, int PagesPerBlock,
                int TotalBlocks, int StatusOffset, bool HasEcc = true)
            {
                this.PageDataSize = PageDataSize;
                this.SpareSize = SpareSize;
                this.PagesPerBlock = PagesPerBlock;
                this.TotalBlocks = TotalBlocks;
                this.StatusOffset = StatusOffset;
                this.HasEcc = HasEcc;
            }

            public int PageStride => PageDataSize + SpareSize;
            public int EraseSize => PageStride * PagesPerBlock;
            public int PageDataCapacity => PageDataSize - MiniHeaderSize;
            public int EccSize => HasEcc ? UffsImage.EccSizeFor(PageDataSize) : 0;
            public int SpareDataSize => UffsImage.SpareDataSizeFor(PageDataSize, StatusOffset, HasEcc);
            public long TotalSize => (long)PageStride * PagesPerBlock * TotalBlocks;
        }

        public sealed class Tag
        {
            public bool Good;
            public bool Sealed;
            public bool Present;
            public int DirtyBit;
            public int ValidBit;
            public int Type;
            public int BlockTs;
            public int DataLen;
            public int Serial;
            public int Parent;
            public int PageId;
            public int Reserved;
            public int TagEcc;
        }

        public sealed class BlockInfo
        {
            public int BlockIndex;
            public bool IsBad;
            public bool IsUsed;
            public int Type;
            public int BlockTs;
            public int Parent;
            public int Serial;
            public Tag Page0Tag;
            public uint Attr;
            public uint CreateTime;
            public uint LastModify;
            public uint Access;
            public uint Reserved;
            public string Name;
            public byte[] NameBytes;
            public SortedDictionary<int, int> LogicalPages = new SortedDictionary<int, int>();
            // page_id -> physical page number inside block
        }

        public sealed class Entry
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public byte[] Content;
            public uint Mode;
            public uint Attr;
            public uint Serial;
            public int BlockIndex;
            public DateTime Created;
            public DateTime Modified;
        }

        public readonly byte[] Raw;
        public readonly Geometry Geo;
        public readonly bool Complete;
        public readonly bool HasUsedBlocks;
        public readonly int UsedBlocks;
        public readonly int BadBlocks;
        public readonly Entry[] Entries;
        public readonly uint RootModeValue;

        public long TotalSize => (Raw != null) ? Raw.Length : 0;
        public int PageDataSize => (Geo != null) ? Geo.PageDataSize : 0;
        public int SpareSize => (Geo != null) ? Geo.SpareSize : 0;
        public int PagesPerBlock => (Geo != null) ? Geo.PagesPerBlock : 0;
        public int BlockCount => (Geo != null) ? Geo.TotalBlocks : 0;
        public int StatusOffset => (Geo != null) ? Geo.StatusOffset : 0;
        public int EccSize => (Geo != null) ? Geo.EccSize : 0;

        private UffsImage(byte[] Raw, Geometry Geo, bool Complete, bool HasUsedBlocks,
            int UsedBlocks, int BadBlocks, Entry[] Entries)
        {
            this.Raw = Raw;
            this.Geo = Geo;
            this.Complete = Complete;
            this.HasUsedBlocks = HasUsedBlocks;
            this.UsedBlocks = UsedBlocks;
            this.BadBlocks = BadBlocks;
            this.Entries = Entries;
            RootModeValue = RootMode;
        }

        public static ushort ReadU16(byte[] B, int O) =>
            (ushort)(B[O] | (B[O + 1] << 8));

        public static uint ReadU32(byte[] B, int O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        public static void WriteU16(byte[] B, int O, ushort V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
        }

        public static void WriteU32(byte[] B, int O, uint V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
            B[O + 2] = (byte)(V >> 16);
            B[O + 3] = (byte)(V >> 24);
        }

        public static string NormalizePath(string Path)
        {
            if (string.IsNullOrEmpty(Path))
                return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./"))
                Path = Path.Substring(2);
            while (Path.Contains("//"))
                Path = Path.Replace("//", "/");
            if (Path.StartsWith("/"))
                Path = Path.Substring(1);
            return Path.Trim('/');
        }

        public static string Normalize(string Path) => NormalizePath(Path);

        public static int EccSizeFor(int PageDataSize) =>
            3 * ((PageDataSize + 255) / 256);

        public static int MaxSpareSizeFor(int PageDataSize) => MaxSpareSize;

        public static int AutoSpareSizeFor(int PageDataSize)
        {
            switch (PageDataSize)
            {
                case 256: return 16;
                case 512: return 16;
                case 1024: return 32;
                case 2048: return 64;
                case 4096: return 128;
                default: return Math.Max(16, ((10 + EccSizeFor(PageDataSize) + 3) / 4) * 4);
            }
        }

        public static int SpareDataSizeFor(int PageDataSize, int StatusOffset, bool HasEcc = true)
        {
            int Ecc = HasEcc ? EccSizeFor(PageDataSize) : 0;
            int TagLast = (StatusOffset < 8) ? 9 : 8;
            int EccLast = 0;
            if (HasEcc)
            {
                // InitSpareLayout: ECC starts at 9 for status < 8 or status == 8;
                // for status = 8..7+ecc it starts at 8 and is split around the
                // status byte, ending at 9+ecc; for status >= 8+ecc it starts at 8.
                EccLast = (StatusOffset < 8 + Ecc) ? (9 + Ecc) : (8 + Ecc);
            }
            int Last = Math.Max(Math.Max(TagLast, EccLast), StatusOffset + 1);
            return Last + 1;
        }

        public static bool ValidateGeometry(int PageDataSize, int SpareSize,
            int PagesPerBlock, int StatusOffset, out string Error) =>
            ValidateGeometry(PageDataSize, SpareSize, PagesPerBlock, StatusOffset, true, out Error);

        public static bool ValidateGeometry(int PageDataSize, int SpareSize,
            int PagesPerBlock, int StatusOffset, bool HasEcc, out string Error)
        {
            Error = null;
            if ((PageDataSize != 256) && (PageDataSize != 512) &&
                (PageDataSize != 1024) && (PageDataSize != 2048) &&
                (PageDataSize != 4096))
            {
                Error = $"uffs.page-size must be 256/512/1024/2048/4096 (got {PageDataSize})";
                return false;
            }
            if ((StatusOffset < 0) || (StatusOffset > MaxStatusOffset))
            {
                Error = $"uffs.status-offset must be 0..{MaxStatusOffset} (got {StatusOffset})";
                return false;
            }
            if ((PagesPerBlock < 2) || (PagesPerBlock > MaxPagesPerBlock))
            {
                Error = $"uffs.pages-per-block must be 2..{MaxPagesPerBlock} (got {PagesPerBlock})";
                return false;
            }
            int Needed = SpareDataSizeFor(PageDataSize, StatusOffset, HasEcc);
            int MaxSpare = MaxSpareSizeFor(PageDataSize);
            if ((SpareSize < Needed) || (SpareSize > MaxSpare) || ((SpareSize % 4) != 0))
            {
                Error = $"uffs.spare-size must be a multiple of 4 in {Needed}..{MaxSpare} " +
                        $"for page size {PageDataSize} (got {SpareSize})";
                return false;
            }
            return true;
        }

        public static bool IsSrcNewerThanObj(int Src, int Obj)
        {
            int D = Src - Obj;
            return (D == 1) || (D == -2);
        }

        public static bool TryReadTag(byte[] Raw, Geometry Geo, int PhysicalPage, out Tag Tag)
        {
            Tag = null;
            long Off = (long)PhysicalPage * Geo.PageStride;
            if ((Off < 0) || (Off + Geo.PageStride > Raw.Length))
                return false;
            int SpareOff = (int)Off + Geo.PageDataSize;
            int SealIndex = Geo.SpareDataSize - 1;
            if ((SealIndex < 0) || (SealIndex >= Geo.SpareSize))
                return false;
            byte Seal = Raw[SpareOff + SealIndex];
            byte[] Bytes = new byte[TagSize];
            int S = Geo.StatusOffset;
            if (S < 8)
            {
                for (int I = 0; I < S; I++)
                    Bytes[I] = Raw[SpareOff + I];
                for (int I = S; I < 8; I++)
                    Bytes[I] = Raw[SpareOff + I + 1];
            }
            else
            {
                for (int I = 0; I < 8; I++)
                    Bytes[I] = Raw[SpareOff + I];
            }
            uint A = ReadU32(Bytes, 0);
            uint C = ReadU32(Bytes, 4);
            Tag T = new Tag
            {
                DirtyBit = (int)(A & 1),
                ValidBit = (int)((A >> 1) & 1),
                Type = (int)((A >> 2) & 3),
                BlockTs = (int)((A >> 4) & 3),
                DataLen = (int)((A >> 6) & 0xFFF),
                Serial = (int)((A >> 18) & 0x3FFF),
                Parent = (int)(C & 0x3FF),
                PageId = (int)((C >> 10) & 0x3F),
                Reserved = (int)((C >> 16) & 0xF),
                TagEcc = (int)((C >> 20) & 0xFFF),
                Sealed = Seal != 0xFF,
                Present = A != 0xFFFFFFFFu
            };
            T.Good = T.Present && T.Sealed && (T.ValidBit == 0);
            Tag = T;
            return true;
        }

        public static bool IsBadBlock(byte[] Raw, Geometry Geo, int BlockIndex)
        {
            long Off = (long)BlockIndex * Geo.PagesPerBlock * Geo.PageStride;
            if ((Off < 0) || (Off + Geo.PageStride > Raw.Length))
                return true;
            int SpareOff = (int)Off + Geo.PageDataSize;
            if ((Geo.StatusOffset < 0) || (Geo.StatusOffset >= Geo.SpareSize))
                return true;
            return Raw[SpareOff + Geo.StatusOffset] != 0xFF;
        }

        private static bool IsAllFF(byte[] Data)
        {
            for (int I = 0; I < Data.Length; I++)
                if (Data[I] != 0xFF)
                    return false;
            return true;
        }

        private static DateTime FromUnixSeconds(uint Seconds)
        {
            if (Seconds == 0)
                return DateTime.MinValue;
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(Seconds).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        public static bool Detect(byte[] Data)
        {
            var Image = TryParse(Data);
            return (Image != null) && Image.HasUsedBlocks && Image.Complete;
        }

        public static UffsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 1024) || (Data.Length > MaxSize))
                return null;
            if (IsAllFF(Data))
            {
                // A freshly formatted empty UFFS volume contains no metadata.
                // Accept it only with the default geometry and no used blocks;
                // Detect() still rejects it because HasUsedBlocks is false.
                int Stride = 512 + 16;
                int Pages = 32;
                if ((Data.Length % (Stride * Pages)) == 0)
                {
                    int Blocks = Data.Length / (Stride * Pages);
                    if ((Blocks >= 1) && (Blocks <= 65535))
                        return new UffsImage(Data,
                            new Geometry(512, 16, Pages, Blocks, 5),
                            true, false, 0, 0, Array.Empty<Entry>());
                }
                return null;
            }

            int[] PageCandidates = { 512, 2048, 1024, 4096, 256 };
            int[] PagesPerBlockCandidates = { 32, 64, 16, 8, 4, 2 };
            int[] StatusCandidates = { 5, 0, 1, 2, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 32, 64 };

            // First pass: standard physical spare sizes only (fast path).
            foreach (int PageSize in PageCandidates)
            {
                int Ecc = EccSizeFor(PageSize);
                int Needed = 10 + Ecc;
                int MaxSpare = MaxSpareSizeFor(PageSize);
                var Spares = new List<int>();
                int Auto = AutoSpareSizeFor(PageSize);
                if ((Auto >= Needed) && (Auto <= MaxSpare) && ((Auto % 4) == 0))
                    Spares.Add(Auto);
                foreach (int S in new[] { 16, 32, 64, 128 })
                    if ((S >= Needed) && (S <= MaxSpare) && ((S % 4) == 0) && !Spares.Contains(S))
                        Spares.Add(S);
                foreach (int Spare in Spares)
                {
                    long Stride = PageSize + Spare;
                    if ((Data.Length % Stride) != 0)
                        continue;
                    long TotalPages = Data.Length / Stride;
                    foreach (int PPB in PagesPerBlockCandidates)
                    {
                        if ((TotalPages % PPB) != 0)
                            continue;
                        long BlocksLong = TotalPages / PPB;
                        if ((BlocksLong < 2) || (BlocksLong > 65535))
                            continue;
                        foreach (bool HasEcc in new[] { true, false })
                        {
                            foreach (int Status in StatusCandidates)
                            {
                                if (SpareDataSizeFor(PageSize, Status, HasEcc) > Spare)
                                    continue;
                                var Geo = new Geometry(PageSize, Spare, PPB, (int)BlocksLong, Status, HasEcc);
                                var Img = TryParseGeometry(Data, Geo);
                                if ((Img != null) && Img.HasUsedBlocks && Img.Complete)
                                    return Img;
                            }
                        }
                    }
                }
            }

            // Second pass: any legal physical spare size (multiple of 4).
            foreach (int PageSize in PageCandidates)
            {
                int MinNeeded = SpareDataSizeFor(PageSize, 0, false);
                int MaxSpare = MaxSpareSizeFor(PageSize);
                for (int Spare = ((MinNeeded + 3) / 4) * 4; Spare <= MaxSpare; Spare += 4)
                {
                    long Stride = PageSize + Spare;
                    if ((Data.Length % Stride) != 0)
                        continue;
                    long TotalPages = Data.Length / Stride;
                    foreach (int PPB in PagesPerBlockCandidates)
                    {
                        if ((TotalPages % PPB) != 0)
                            continue;
                        long BlocksLong = TotalPages / PPB;
                        if ((BlocksLong < 2) || (BlocksLong > 65535))
                            continue;
                        foreach (bool HasEcc in new[] { true, false })
                        {
                            foreach (int Status in StatusCandidates)
                            {
                                if (SpareDataSizeFor(PageSize, Status, HasEcc) > Spare)
                                    continue;
                                var Geo = new Geometry(PageSize, Spare, PPB, (int)BlocksLong, Status, HasEcc);
                                var Img = TryParseGeometry(Data, Geo);
                                if ((Img != null) && Img.HasUsedBlocks && Img.Complete)
                                    return Img;
                            }
                        }
                    }
                }
            }

            return null;
        }

        public static UffsImage TryParseWithGeometry(byte[] Data, int PageSize, int SpareSize,
            int PagesPerBlock, int StatusOffset, int BlocksOverride = 0, bool HasEcc = true)
        {
            if ((Data == null) || (Data.Length < 1024) || (Data.Length > MaxSize))
                return null;
            if (!ValidateGeometry(PageSize, SpareSize, PagesPerBlock, StatusOffset, HasEcc, out _))
                return null;
            int Stride = PageSize + SpareSize;
            if ((Data.Length % (Stride * PagesPerBlock)) != 0)
                return null;
            int Blocks = Data.Length / (Stride * PagesPerBlock);
            if ((Blocks < 2) || (Blocks > 65535))
                return null;
            if ((BlocksOverride > 0) && (BlocksOverride != Blocks))
                return null;
            var Geo = new Geometry(PageSize, SpareSize, PagesPerBlock, Blocks, StatusOffset, HasEcc);
            return TryParseGeometry(Data, Geo);
        }

        private static bool ParseFileInfo(byte[] Raw, Geometry Geo, int PhysicalPage,
            out uint Attr, out uint CreateTime, out uint LastModify, out uint Access,
            out uint Reserved, out string Name, out byte[] NameBytes)
        {
            Attr = CreateTime = LastModify = Access = Reserved = 0;
            Name = null;
            NameBytes = null;
            long PayloadOff = (long)PhysicalPage * Geo.PageStride + MiniHeaderSize;
            if ((PayloadOff < 0) || (PayloadOff + FileInfoSize > Raw.Length))
                return false;
            int O = (int)PayloadOff;
            Attr = ReadU32(Raw, O);
            CreateTime = ReadU32(Raw, O + 4);
            LastModify = ReadU32(Raw, O + 8);
            Access = ReadU32(Raw, O + 12);
            Reserved = ReadU32(Raw, O + 16);
            uint NameLen = ReadU32(Raw, O + 20);
            if ((NameLen == 0) || (NameLen > MaxNameLength))
                return false;
            byte[] Bytes = new byte[NameLen];
            Buffer.BlockCopy(Raw, O + 24, Bytes, 0, (int)NameLen);
            string N;
            try
            {
                N = new UTF8Encoding(false, true).GetString(Bytes);
            }
            catch
            {
                return false;
            }
            if ((N.Length == 0) || (N == ".") || (N == "..") ||
                (N.IndexOf('/') >= 0) || (N.IndexOf('\\') >= 0) || (N.IndexOf('\0') >= 0))
                return false;
            Name = N;
            NameBytes = Bytes;
            return true;
        }

        private static UffsImage TryParseGeometry(byte[] Data, Geometry Geo)
        {
            int PageDataCap = Geo.PageDataCapacity;
            int TotalPages = Geo.PagesPerBlock * Geo.TotalBlocks;
            if ((long)TotalPages * Geo.PageStride != Data.Length)
                return null;

            var Blocks = new List<BlockInfo>();
            int BadCount = 0;

            for (int B = 0; B < Geo.TotalBlocks; B++)
            {
                int BasePhysical = B * Geo.PagesPerBlock;
                if (IsBadBlock(Data, Geo, B))
                {
                    BadCount++;
                    continue;
                }

                Tag Page0Tag = null;
                bool HasAnyGood = false;
                bool HasPage0 = false;
                var GoodPages = new List<KeyValuePair<int, Tag>>();
                bool BlockInvalid = false;

                for (int P = 0; P < Geo.PagesPerBlock; P++)
                {
                    if (!TryReadTag(Data, Geo, BasePhysical + P, out Tag T))
                        return null;
                    if (!T.Good)
                        continue;
                    if ((T.Type < TypeDir) || (T.Type > TypeData) ||
                        (T.PageId >= Geo.PagesPerBlock) ||
                        (T.DataLen <= 0) || (T.DataLen > PageDataCap))
                    {
                        BlockInvalid = true;
                        break;
                    }
                    HasAnyGood = true;
                    if (P == 0)
                    {
                        if (T.PageId != 0)
                        {
                            BlockInvalid = true;
                            break;
                        }
                        Page0Tag = T;
                        HasPage0 = true;
                    }
                    GoodPages.Add(new KeyValuePair<int, Tag>(P, T));
                }

                if (BlockInvalid)
                    return null;
                if (!HasAnyGood)
                    continue; // erased block
                if (!HasPage0 || (Page0Tag == null))
                    return null; // good page(s) without good page 0: unclean or wrong geometry

                int Type = Page0Tag.Type;
                int Parent = Page0Tag.Parent;
                int Serial = Page0Tag.Serial;
                if ((Type == TypeDir) || (Type == TypeFile))
                {
                    if (Page0Tag.DataLen != FileInfoSize)
                        return null;
                }

                // All good pages in a block must belong to the same node/type.
                // For duplicate logical page_id entries UFFS picks the highest
                // physical page in the block (newest append).
                var Pages = new Dictionary<int, int>();
                foreach (var Kp in GoodPages)
                {
                    Tag T = Kp.Value;
                    if ((T.Type != Type) || (T.Parent != Parent) || (T.Serial != Serial))
                        return null;
                    if (T.DataLen > PageDataCap)
                        return null;
                    if (!Pages.TryGetValue(T.PageId, out int ExistingPage) || (Kp.Key > ExistingPage))
                        Pages[T.PageId] = Kp.Key;
                }

                var Info = new BlockInfo
                {
                    BlockIndex = B,
                    IsBad = false,
                    IsUsed = true,
                    Type = Type,
                    BlockTs = Page0Tag.BlockTs,
                    Parent = Parent,
                    Serial = Serial,
                    Page0Tag = Page0Tag
                };
                foreach (var Kp in Pages)
                    Info.LogicalPages[Kp.Key] = Kp.Value;

                if ((Type == TypeDir) || (Type == TypeFile))
                {
                    if (!Info.LogicalPages.TryGetValue(0, out int Page0Physical))
                        return null;
                    if (!ParseFileInfo(Data, Geo, B * Geo.PagesPerBlock + Page0Physical,
                        out uint Attr, out uint CreateTime, out uint LastModify,
                        out uint Access, out uint Reserved, out string Name, out byte[] NameBytes))
                        return null;
                    bool IsDir = AttrHasDir(Attr);
                    if (IsDir != (Type == TypeDir))
                        return null;
                    Info.Attr = Attr;
                    Info.CreateTime = CreateTime;
                    Info.LastModify = LastModify;
                    Info.Access = Access;
                    Info.Reserved = Reserved;
                    Info.Name = Name;
                    Info.NameBytes = NameBytes;
                }

                Blocks.Add(Info);
            }

            var UsedBlocks = Blocks.Count;
            var DirFile = new Dictionary<long, BlockInfo>();
            var DataBlocks = new Dictionary<long, BlockInfo>();

            foreach (var Blk in Blocks)
            {
                if (Blk.Type == TypeData)
                {
                    long Key = ((long)Blk.Parent << 32) | (uint)Blk.Serial;
                    if (DataBlocks.TryGetValue(Key, out BlockInfo Existing))
                    {
                        if (IsSrcNewerThanObj(Blk.BlockTs, Existing.BlockTs))
                        {
                            // Current block is a newer (possibly incomplete) copy;
                            // UFFS keeps the older complete block.
                        }
                        else
                        {
                            DataBlocks[Key] = Blk;
                        }
                    }
                    else
                    {
                        DataBlocks[Key] = Blk;
                    }
                }
                else
                {
                    long Key = ((long)Blk.Type << 32) | (uint)Blk.Serial;
                    if (DirFile.TryGetValue(Key, out BlockInfo Existing))
                    {
                        if (IsSrcNewerThanObj(Blk.BlockTs, Existing.BlockTs))
                        {
                        }
                        else
                        {
                            DirFile[Key] = Blk;
                        }
                    }
                    else
                    {
                        DirFile[Key] = Blk;
                    }
                }
            }

            bool Complete = true;
            var Entries = new List<Entry>();
            var Children = new Dictionary<int, List<BlockInfo>>();
            foreach (var Blk in DirFile.Values)
            {
                if (!Children.TryGetValue(Blk.Parent, out List<BlockInfo> Lst))
                {
                    Lst = new List<BlockInfo>();
                    Children[Blk.Parent] = Lst;
                }
                Lst.Add(Blk);
            }
            foreach (var Lst in Children.Values)
                Lst.Sort((A, C) =>
                {
                    int Cmp = string.CompareOrdinal(A.Name, C.Name);
                    return (Cmp != 0) ? Cmp : A.Serial.CompareTo(C.Serial);
                });

            // Data blocks grouped by parent file serial.
            var DataByParent = new Dictionary<int, List<BlockInfo>>();
            foreach (var Blk in DataBlocks.Values)
            {
                if (!DataByParent.TryGetValue(Blk.Parent, out List<BlockInfo> Lst))
                {
                    Lst = new List<BlockInfo>();
                    DataByParent[Blk.Parent] = Lst;
                }
                Lst.Add(Blk);
            }
            foreach (var Lst in DataByParent.Values)
                Lst.Sort((A, C) => A.Serial.CompareTo(C.Serial));

            var ActiveDirs = new HashSet<int>();
            var SeenPaths = new HashSet<string>(StringComparer.Ordinal);

            void WalkDirectory(int DirSerial, string ParentPath, int Depth)
            {
                if (Depth > 64)
                {
                    Complete = false;
                    return;
                }
                if (!ActiveDirs.Add(DirSerial))
                {
                    Complete = false;
                    return;
                }
                if (Children.TryGetValue(DirSerial, out List<BlockInfo> Lst))
                {
                    foreach (var Blk in Lst)
                    {
                        string Path = (ParentPath.Length == 0) ? Blk.Name : ParentPath + "/" + Blk.Name;
                        if (!SeenPaths.Add(Path))
                        {
                            Complete = false;
                            continue;
                        }
                        bool Writable = (Blk.Attr & FileAttrWrite) != 0;
                        var E = new Entry
                        {
                            Name = Blk.Name,
                            Path = Path,
                            IsDirectory = Blk.Type == TypeDir,
                            Attr = Blk.Attr,
                            Serial = (uint)Blk.Serial,
                            BlockIndex = Blk.BlockIndex,
                            Created = FromUnixSeconds(Blk.CreateTime),
                            Modified = FromUnixSeconds(Blk.LastModify)
                        };
                        if (E.IsDirectory)
                        {
                            E.Content = Array.Empty<byte>();
                            E.Mode = Writable ? ModeDirWritable : ModeDirReadOnly;
                            Entries.Add(E);
                            WalkDirectory(Blk.Serial, Path, Depth + 1);
                        }
                        else
                        {
                            E.Content = BuildFileContent(Data, Geo, Blk,
                                DataByParent.TryGetValue(Blk.Serial, out List<BlockInfo> DLst) ? DLst : null,
                                ref Complete);
                            E.Mode = Writable ? ModeFileWritable : ModeFileReadOnly;
                            Entries.Add(E);
                        }
                    }
                }
                ActiveDirs.Remove(DirSerial);
            }

            WalkDirectory(0, "", 0);

            // Unreferenced data blocks are normally erased by UFFS on mount;
            // ignore them without failing completeness.

            return new UffsImage(Data, Geo, Complete, UsedBlocks > 0,
                UsedBlocks, BadCount, Entries.ToArray());
        }

        private static bool AttrHasDir(uint Attr) => (Attr & FileAttrDir) != 0;

        private static byte[] BuildFileContent(byte[] Raw, Geometry Geo, BlockInfo FileBlock,
            List<BlockInfo> DataBlocks, ref bool Complete)
        {
            using var Out = new System.IO.MemoryStream();
            int PPB = Geo.PagesPerBlock;
            int PageDataCap = Geo.PageDataCapacity;
            int Stride = Geo.PageStride;

            // Head block: pages 1..ppb-1.
            int Expected = 1;
            while (Expected < PPB)
            {
                if (!FileBlock.LogicalPages.TryGetValue(Expected, out int RelPage))
                {
                    // If later pages exist, the block has a hole.
                    foreach (int Id in FileBlock.LogicalPages.Keys)
                        if (Id > Expected)
                            Complete = false;
                    break;
                }
                Tag T = ReadBestPageTag(Raw, Geo, FileBlock, RelPage);
                if ((T == null) || !T.Good || (T.DataLen > PageDataCap))
                {
                    Complete = false;
                    break;
                }
                long Off = (long)(FileBlock.BlockIndex * PPB + RelPage) * Stride + MiniHeaderSize;
                Out.Write(Raw, (int)Off, T.DataLen);
                Expected++;
            }

            if (DataBlocks != null)
            {
                int ExpectedSerial = 1;
                foreach (var DB in DataBlocks)
                {
                    if (DB.Serial != ExpectedSerial)
                        Complete = false;
                    ExpectedSerial = DB.Serial + 1;
                    int Pid = 0;
                    while (Pid < PPB)
                    {
                        if (!DB.LogicalPages.TryGetValue(Pid, out int RelPage))
                        {
                            foreach (int Id in DB.LogicalPages.Keys)
                                if (Id > Pid)
                                    Complete = false;
                            break;
                        }
                        Tag T = ReadBestPageTag(Raw, Geo, DB, RelPage);
                        if ((T == null) || !T.Good || (T.DataLen > PageDataCap))
                        {
                            Complete = false;
                            break;
                        }
                        long Off = (long)(DB.BlockIndex * PPB + RelPage) * Stride + MiniHeaderSize;
                        Out.Write(Raw, (int)Off, T.DataLen);
                        Pid++;
                    }
                }
            }

            return Out.ToArray();
        }

        private static Tag ReadBestPageTag(byte[] Raw, Geometry Geo, BlockInfo Blk, int RelPage)
        {
            int Physical = Blk.BlockIndex * Geo.PagesPerBlock + RelPage;
            if (TryReadTag(Raw, Geo, Physical, out Tag T))
                return T;
            return null;
        }
    }
}
