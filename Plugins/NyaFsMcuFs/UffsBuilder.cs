using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;

namespace NyaFsMcuFs
{
    /// <summary>
    /// RT-Thread UFFS builder. Produces a fresh clean UFFS NAND image:
    /// all blocks erased (0xFF), one DIR/FILE block per tree node and DATA
    /// blocks for file continuations. Pages contain the 4-byte mini header
    /// (status 0, reserved 0xFF, CRC16), payload bytes (FF padded), UFFS
    /// soft ECC, split spare tag (status offset 5 by default, ECC at spare
    /// offset 9) and seal byte 0. Timestamps and writable/read-only attrs are
    /// stored in the 152-byte FileInfo on page 0.
    /// </summary>
    public sealed class UffsBuilder : IFilesystemBuilder, IFilesystemTimeBuilder
    {
        public const int DefaultPageDataSize = 512;
        public const int DefaultPagesPerBlock = 32;
        public const int DefaultBlocks = 64;
        public const int DefaultStatusOffset = 5;
        public const int ReservedFreeBlocks = 4;
        public const int MaxObjects = 1022; // serials 1..1022 (MAX_UFFS_FSN = 0x3ff)
        public const int MaxNameBytes = 127;

        private static readonly byte[] ColBasis = { 0x55, 0x59, 0x65, 0x69, 0x95, 0x99, 0xA5, 0xA9 };
        private static readonly byte[] LineParity = {
            0x00, 0x02, 0x08, 0x0A, 0x20, 0x22, 0x28, 0x2A,
            0x80, 0x82, 0x88, 0x8A, 0xA0, 0xA2, 0xA8, 0xAA
        };
        private static readonly byte[] LineParityPrime = {
            0x00, 0x01, 0x04, 0x05, 0x10, 0x11, 0x14, 0x15,
            0x40, 0x41, 0x44, 0x45, 0x50, 0x51, 0x54, 0x55
        };
        private static readonly ushort[] Crc16Table = MakeCrc16Table();

        private sealed class Node
        {
            public string Name;
            public byte[] NameBytes;
            public bool IsDirectory;
            public Node Parent;
            public List<Node> Children = new List<Node>();
            public byte[] Content = Array.Empty<byte>();
            public uint Perms;
            public uint CreateTime;
            public uint ModifyTime;
            public int Serial;
            public int BlockIndex;
        }

        private readonly long TargetSize;
        private readonly int RequestedPageDataSize;
        private readonly int RequestedSpareSize;
        private readonly int RequestedPagesPerBlock;
        private readonly int RequestedBlocks;
        private readonly int RequestedStatusOffset;
        private readonly bool HasEcc;
        private readonly Node Root = new Node
        {
            Name = "",
            NameBytes = Array.Empty<byte>(),
            IsDirectory = true,
            Perms = UffsImage.RootMode
        };
        private string Error;

        public UffsBuilder(long Size = 0, int PageDataSize = DefaultPageDataSize,
            int SpareSize = 16, int PagesPerBlock = DefaultPagesPerBlock,
            int Blocks = 0, int StatusOffset = DefaultStatusOffset, bool HasEcc = true)
        {
            TargetSize = Size;
            RequestedPageDataSize = PageDataSize;
            RequestedSpareSize = SpareSize;
            RequestedPagesPerBlock = PagesPerBlock;
            RequestedBlocks = Blocks;
            RequestedStatusOffset = StatusOffset;
            this.HasEcc = HasEcc;
        }

        private void Fail(string Message)
        {
            if (Error == null)
                Error = Message;
        }

        public static bool ValidateName(string Name, out byte[] Bytes, out string Error)
        {
            Bytes = null;
            Error = null;
            if (string.IsNullOrEmpty(Name))
            {
                Error = "empty UFFS name";
                return false;
            }
            if ((Name == ".") || (Name == ".."))
            {
                Error = $"invalid UFFS name '{Name}'";
                return false;
            }
            if ((Name.IndexOf('/') >= 0) || (Name.IndexOf('\\') >= 0) || (Name.IndexOf('\0') >= 0))
            {
                Error = $"invalid UFFS name '{Name}'";
                return false;
            }
            byte[] Raw;
            try
            {
                Raw = new UTF8Encoding(false, true).GetBytes(Name);
            }
            catch
            {
                Error = $"invalid UTF-8 UFFS name '{Name}'";
                return false;
            }
            if ((Raw.Length == 0) || (Raw.Length > MaxNameBytes))
            {
                Error = $"UFFS name '{Name}' is too long ({Raw.Length} bytes, max {MaxNameBytes} UTF-8 bytes)";
                return false;
            }
            Bytes = Raw;
            return true;
        }

        public static bool ValidateGeometry(long TargetSize, int PageDataSize,
            int SpareSize, int PagesPerBlock, int Blocks, int StatusOffset,
            out int TotalBlocks, out string Error) =>
            ValidateGeometry(TargetSize, PageDataSize, SpareSize, PagesPerBlock,
                Blocks, StatusOffset, true, out TotalBlocks, out Error);

        public static bool ValidateGeometry(long TargetSize, int PageDataSize,
            int SpareSize, int PagesPerBlock, int Blocks, int StatusOffset,
            bool HasEcc, out int TotalBlocks, out string Error)
        {
            TotalBlocks = 0;
            Error = null;
            if ((PageDataSize != 256) && (PageDataSize != 512) &&
                (PageDataSize != 1024) && (PageDataSize != 2048) &&
                (PageDataSize != 4096))
            {
                Error = $"uffs.page-size must be 256/512/1024/2048/4096 (got {PageDataSize})";
                return false;
            }
            if (!UffsImage.ValidateGeometry(PageDataSize, SpareSize, PagesPerBlock,
                StatusOffset, HasEcc, out string GeoError))
            {
                Error = GeoError;
                return false;
            }
            if ((TargetSize < 0) || (TargetSize > UffsImage.MaxSize))
            {
                Error = $"UFFS image size is out of range (max {UffsImage.MaxSize} bytes)";
                return false;
            }
            if (Blocks < 0)
            {
                Error = "uffs.blocks must be 0 (auto) or positive";
                return false;
            }
            long BlockBytes = (long)PagesPerBlock * (PageDataSize + SpareSize);
            if (TargetSize > 0)
            {
                if ((TargetSize % BlockBytes) != 0)
                {
                    Error = $"UFFS size {TargetSize} is not a multiple of erase-size {BlockBytes}";
                    return false;
                }
                long Count = TargetSize / BlockBytes;
                if ((Count < 2) || (Count > 65535))
                {
                    Error = $"UFFS block count {Count} is out of range (2..65535)";
                    return false;
                }
                TotalBlocks = (int)Count;
                if ((Blocks > 0) && (Blocks != TotalBlocks))
                {
                    Error = $"uffs.blocks ({Blocks}) conflicts with FsSize ({TotalBlocks} erase blocks)";
                    return false;
                }
            }
            else
            {
                TotalBlocks = (Blocks > 0) ? Blocks : DefaultBlocks;
                if ((TotalBlocks < 2) || (TotalBlocks > 65535))
                {
                    Error = $"uffs.blocks must be in 2..65535 (got {TotalBlocks})";
                    return false;
                }
                if ((long)TotalBlocks * BlockBytes > UffsImage.MaxSize)
                {
                    Error = $"UFFS image size ({(long)TotalBlocks * BlockBytes} bytes) exceeds max {UffsImage.MaxSize}";
                    return false;
                }
            }
            if ((long)TotalBlocks * BlockBytes > Int32.MaxValue)
            {
                Error = "UFFS image is too large";
                return false;
            }
            return true;
        }

        private static string Normalize(string Path) => UffsImage.NormalizePath(Path);

        private static string[] Split(string Path)
        {
            string P = Normalize(Path);
            if (P.Length == 0)
                return Array.Empty<string>();
            return P.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static Node FindChild(Node Dir, string Name)
        {
            foreach (var C in Dir.Children)
                if (C.Name == Name)
                    return C;
            return null;
        }

        private Node EnsureDirectories(string[] Parts, int Count, out string Error)
        {
            Error = null;
            Node Cur = Root;
            for (int I = 0; I < Count; I++)
            {
                string Part = Parts[I];
                if (!ValidateName(Part, out byte[] Bytes, out Error))
                    return null;
                Node Child = FindChild(Cur, Part);
                if (Child == null)
                {
                    Child = new Node
                    {
                        Name = Part,
                        NameBytes = Bytes,
                        IsDirectory = true,
                        Parent = Cur,
                        Perms = UffsImage.ModeDirWritable
                    };
                    Cur.Children.Add(Child);
                }
                else if (!Child.IsDirectory)
                {
                    Error = $"UFFS path component '{Part}' is not a directory";
                    return null;
                }
                Cur = Child;
            }
            return Cur;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            if (Error != null)
                return;
            string[] Parts = Split(Path);
            Node Dir = EnsureDirectories(Parts, Parts.Length, out string DirError);
            if (Dir == null)
            {
                Fail(DirError);
                return;
            }
            if (Dir != Root)
                Dir.Perms = Mode & 0xFFFu;
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            if (Error != null)
                return;
            string[] Parts = Split(Path);
            if (Parts.Length == 0)
            {
                Fail("UFFS file path is empty");
                return;
            }
            Node Parent = EnsureDirectories(Parts, Parts.Length - 1, out string DirError);
            if (Parent == null)
            {
                Fail(DirError);
                return;
            }
            string Name = Parts[Parts.Length - 1];
            if (!ValidateName(Name, out byte[] Bytes, out string NameError))
            {
                Fail(NameError);
                return;
            }
            if (FindChild(Parent, Name) != null)
            {
                Fail($"duplicate UFFS path '{Normalize(Path)}'");
                return;
            }
            Parent.Children.Add(new Node
            {
                Name = Name,
                NameBytes = Bytes,
                IsDirectory = false,
                Parent = Parent,
                Perms = Mode & 0xFFFu,
                Content = Content ?? Array.Empty<byte>()
            });
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Fail("UFFS does not support symlinks");
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("UFFS does not support block devices");
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Fail("UFFS does not support character devices");
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Fail("UFFS does not support fifos");
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Fail("UFFS does not support sockets");

        public void SetItemTimes(string Path, DateTime Created, DateTime Modified)
        {
            if (Error != null)
                return;
            string[] Parts = Split(Path);
            if (Parts.Length == 0)
                return;
            Node Cur = Root;
            foreach (string Part in Parts)
            {
                Node Child = FindChild(Cur, Part);
                if (Child == null)
                    return;
                Cur = Child;
            }
            if (Cur == Root)
                return;
            Cur.CreateTime = ToUnix(Created);
            Cur.ModifyTime = ToUnix(Modified);
        }

        private static uint ToUnix(DateTime T)
        {
            if (T == DateTime.MinValue)
                return 0;
            try
            {
                long Sec = new DateTimeOffset(DateTime.SpecifyKind(T, DateTimeKind.Utc))
                    .ToUnixTimeSeconds();
                if (Sec <= 0)
                    return 0;
                if (Sec > UInt32.MaxValue)
                    return UInt32.MaxValue;
                return (uint)Sec;
            }
            catch
            {
                return 0;
            }
        }

        private static int CompareBytes(byte[] A, byte[] B)
        {
            int Len = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Len; I++)
                if (A[I] != B[I])
                    return A[I] < B[I] ? -1 : 1;
            return A.Length.CompareTo(B.Length);
        }

        private void SortTree(Node Dir)
        {
            Dir.Children.Sort((A, B) => CompareBytes(A.NameBytes, B.NameBytes));
            foreach (var C in Dir.Children)
                if (C.IsDirectory)
                    SortTree(C);
        }

        private void Collect(Node Dir, List<Node> Nodes)
        {
            foreach (var C in Dir.Children)
            {
                Nodes.Add(C);
                if (C.IsDirectory)
                    Collect(C, Nodes);
            }
        }

        // ------------------------------------------------------------------
        // UFFS CRC16 and ECC (ufffs_crc.c / uffs_ecc.c algorithms)
        // ------------------------------------------------------------------

        private static ushort[] MakeCrc16Table()
        {
            ushort[] Table = new ushort[256];
            for (int I = 0; I < 256; I++)
            {
                ushort Crc = (ushort)I;
                for (int Bit = 0; Bit < 8; Bit++)
                    Crc = ((Crc & 1) != 0) ? (ushort)((Crc >> 1) ^ 0x8408) : (ushort)(Crc >> 1);
                Table[I] = Crc;
            }
            return Table;
        }

        public static ushort Crc16(byte[] Data, int Offset, int Length)
        {
            ushort Crc = 0xFFFF;
            for (int I = 0; I < Length; I++)
                Crc = (ushort)((Crc >> 8) ^ Crc16Table[(Crc ^ Data[Offset + I]) & 0xFF]);
            return Crc;
        }

        private static byte ColumnParity(byte B)
        {
            byte R = 0;
            for (int I = 0; I < 8; I++)
                if ((B & (1 << I)) != 0)
                    R ^= ColBasis[I];
            return R;
        }

        private static void EccMakeChunk256(byte[] Data, int Offset, int Length, byte[] Ecc, int EccOffset)
        {
            byte ColParity = 0;
            byte Line = 0;
            byte LinePrime = 0;
            for (int I = 0; I < Length; I++)
            {
                byte B = ColumnParity(Data[Offset + I]);
                ColParity ^= B;
                if ((B & 1) != 0)
                {
                    Line ^= (byte)I;
                    LinePrime ^= (byte)(~I);
                }
            }
            Ecc[EccOffset] = (byte)~(LineParity[Line & 0x0F] | LineParityPrime[LinePrime & 0x0F]);
            Ecc[EccOffset + 1] = (byte)~(LineParity[Line >> 4] | LineParityPrime[LinePrime >> 4]);
            Ecc[EccOffset + 2] = (byte)(((~ColParity) & 0xFF) | 0x03);
        }

        public static byte[] EccMake(byte[] Data, int Offset, int Length)
        {
            int Chunks = (Length + 255) / 256;
            byte[] Ecc = new byte[Chunks * 3];
            int Done = 0;
            for (int I = 0; I < Chunks; I++)
            {
                int Take = Math.Min(256, Length - Done);
                EccMakeChunk256(Data, Offset + Done, Take, Ecc, I * 3);
                Done += Take;
            }
            return Ecc;
        }

        public static ushort EccMake8(byte[] Data)
        {
            int Len = Math.Min(8, Data.Length);
            byte ColParity = 0;
            byte Line = 0;
            byte LinePrime = 0;
            for (int I = 0; I < Len; I++)
            {
                byte B = ColumnParity(Data[I]);
                ColParity ^= B;
                if ((B & 1) != 0)
                {
                    Line ^= (byte)I;
                    LinePrime ^= (byte)(~I);
                }
            }
            uint Ecc = (uint)((~(LineParity[Line & 0x0F] | LineParityPrime[LinePrime & 0x0F])) & 0xFF) << 6;
            Ecc |= (uint)((((~ColParity) & 0xFF) >> 2) & 0x3F);
            return (ushort)(Ecc & 0xFFF);
        }

        // ------------------------------------------------------------------
        // Page encoding
        // ------------------------------------------------------------------

        internal static void WriteTag(byte[] TagBytes, int Type, int BlockTs, int DataLen,
            int Serial, int Parent, int PageId, bool HasEcc = true)
        {
            // Build tag with tag_ecc = 0xFFF first (also the final value when
            // UFFS_ECC_NONE: uffs_FlashWritePageCombine leaves TAG_ECC_DEFAULT).
            uint A = ((uint)Type << 2) | ((uint)(BlockTs & 3) << 4) |
                     ((uint)(DataLen & 0xFFF) << 6) | ((uint)(Serial & 0x3FFF) << 18);
            // dirty=0, valid=0 already.
            uint C = (uint)(Parent & 0x3FF) | ((uint)(PageId & 0x3F) << 10) |
                     (0xFu << 16) | (0xFFFu << 20);
            UffsImage.WriteU32(TagBytes, 0, A);
            UffsImage.WriteU32(TagBytes, 4, C);
            if (HasEcc)
            {
                ushort Ecc = EccMake8(TagBytes);
                C = (C & 0x000FFFFFu) | ((uint)Ecc << 20);
                UffsImage.WriteU32(TagBytes, 4, C);
            }
        }

        internal static void EncodePage(byte[] Raw, UffsImage.Geometry Geo, int BlockIndex,
            int PageIndex, byte[] Payload, int PayloadLength, int Type, int Parent,
            int Serial, int PageId, int BlockTs = 1)
        {
            int PageDataSize = Geo.PageDataSize;
            int SpareSize = Geo.SpareSize;
            long PageOff = (long)(BlockIndex * Geo.PagesPerBlock + PageIndex) * Geo.PageStride;
            byte[] Page = new byte[PageDataSize];
            for (int I = 0; I < Page.Length; I++)
                Page[I] = 0xFF;
            int Take = Math.Max(0, Math.Min(PayloadLength, Geo.PageDataCapacity));
            if ((Take > 0) && (Payload != null))
                Buffer.BlockCopy(Payload, 0, Page, UffsImage.MiniHeaderSize, Take);
            Page[0] = 0;       // mini header status (used)
            Page[1] = 0xFF;    // reserved
            ushort Crc = Crc16(Page, UffsImage.MiniHeaderSize, PageDataSize - UffsImage.MiniHeaderSize);
            UffsImage.WriteU16(Page, 2, Crc);
            byte[] DataEcc = Geo.HasEcc ? EccMake(Page, 0, PageDataSize) : Array.Empty<byte>();

            byte[] Spare = new byte[SpareSize];
            for (int I = 0; I < Spare.Length; I++)
                Spare[I] = 0xFF;
            byte[] Tag = new byte[UffsImage.TagSize];
            WriteTag(Tag, Type, BlockTs, Take, Serial, Parent, PageId, Geo.HasEcc);
            int S = Geo.StatusOffset;
            if (S < 8)
            {
                for (int I = 0; I < S; I++)
                    Spare[I] = Tag[I];
                Spare[S] = 0xFF;
                for (int I = S; I < 8; I++)
                    Spare[I + 1] = Tag[I];
            }
            else
            {
                for (int I = 0; I < 8; I++)
                    Spare[I] = Tag[I];
                Spare[S] = 0xFF;
            }
            if (Geo.HasEcc && (DataEcc.Length > 0))
            {
                int EccLen = DataEcc.Length;
                if (S < 8)
                {
                    Buffer.BlockCopy(DataEcc, 0, Spare, 9, EccLen);
                }
                else if (S == 8)
                {
                    Buffer.BlockCopy(DataEcc, 0, Spare, 9, EccLen);
                }
                else if (S < 8 + EccLen)
                {
                    int First = S - 8;
                    Buffer.BlockCopy(DataEcc, 0, Spare, 8, First);
                    Buffer.BlockCopy(DataEcc, First, Spare, S + 1, EccLen - First);
                }
                else
                {
                    Buffer.BlockCopy(DataEcc, 0, Spare, 8, EccLen);
                }
            }
            int SealIndex = Geo.SpareDataSize - 1;
            Spare[SealIndex] = 0;

            Buffer.BlockCopy(Page, 0, Raw, (int)PageOff, PageDataSize);
            Buffer.BlockCopy(Spare, 0, Raw, (int)PageOff + PageDataSize, SpareSize);
        }

        private static void EncodeFileInfo(byte[] Raw, UffsImage.Geometry Geo, int BlockIndex,
            Node Node, bool IsDirectory)
        {
            byte[] Info = new byte[UffsImage.FileInfoSize];
            uint Attr = 0;
            if (IsDirectory)
                Attr |= UffsImage.FileAttrDir;
            // Node.Perms is permission bits (e.g. 0644 / 0755); UFFS only
            // stores a single writable flag (owner/group/other write bits).
            if ((Node.Perms & 0x92u) != 0) // 0222
                Attr |= UffsImage.FileAttrWrite;
            UffsImage.WriteU32(Info, 0, Attr);
            UffsImage.WriteU32(Info, 4, Node.CreateTime);
            UffsImage.WriteU32(Info, 8, Node.ModifyTime);
            UffsImage.WriteU32(Info, 12, 0);
            UffsImage.WriteU32(Info, 16, 0);
            UffsImage.WriteU32(Info, 20, (uint)Node.NameBytes.Length);
            Buffer.BlockCopy(Node.NameBytes, 0, Info, 24, Node.NameBytes.Length);
            EncodePage(Raw, Geo, BlockIndex, 0, Info, UffsImage.FileInfoSize,
                IsDirectory ? UffsImage.TypeDir : UffsImage.TypeFile,
                Node.Parent.Serial, Node.Serial, 0);
        }

        public byte[] GetFilesystemImage()
        {
            if (Error != null)
                throw new InvalidOperationException(Error);
            int PageData = RequestedPageDataSize;
            int Spare = RequestedSpareSize;
            int PPB = RequestedPagesPerBlock;
            int Status = RequestedStatusOffset;
            if (!ValidateGeometry(TargetSize, PageData, Spare, PPB, RequestedBlocks,
                Status, HasEcc, out int TotalBlocks, out string GeoError))
                throw new InvalidOperationException(GeoError);

            SortTree(Root);
            var Nodes = new List<Node>();
            Collect(Root, Nodes);
            if (Nodes.Count > MaxObjects)
                throw new InvalidOperationException(
                    $"UFFS volume needs {Nodes.Count} objects, max serial range holds {MaxObjects}");
            for (int I = 0; I < Nodes.Count; I++)
                Nodes[I].Serial = I + 1;

            int PageDataCap = PageData - UffsImage.MiniHeaderSize;
            int HeadCap = (PPB - 1) * PageDataCap;
            int DataCap = PPB * PageDataCap;
            long DataBlocksNeeded = 0;
            foreach (var N in Nodes)
            {
                if (N.IsDirectory)
                    continue;
                int Len = N.Content.Length;
                if (Len > HeadCap)
                {
                    long Rem = (long)Len - HeadCap;
                    DataBlocksNeeded += (Rem + DataCap - 1) / DataCap;
                }
            }
            long NeededLong = Nodes.Count + DataBlocksNeeded;
            if ((NeededLong > 65535) || (NeededLong > Int32.MaxValue))
                throw new InvalidOperationException("UFFS contents need too many blocks");
            int NeededBlocks = (int)NeededLong;

            if ((TargetSize == 0) && (RequestedBlocks == 0) && (NeededBlocks > TotalBlocks))
            {
                long Wanted = (long)NeededBlocks + ReservedFreeBlocks;
                if (Wanted > 65535)
                    throw new InvalidOperationException("UFFS contents need too many blocks");
                TotalBlocks = (int)Wanted;
                if (!ValidateGeometry(0, PageData, Spare, PPB, TotalBlocks,
                    Status, HasEcc, out TotalBlocks, out string GrowError))
                    throw new InvalidOperationException(GrowError);
            }
            if (NeededBlocks > TotalBlocks)
                throw new InvalidOperationException(
                    $"UFFS contents need {NeededBlocks} blocks, volume has {TotalBlocks}");

            var Geo = new UffsImage.Geometry(PageData, Spare, PPB, TotalBlocks, Status, HasEcc);
            long TotalSize = Geo.TotalSize;
            if ((TotalSize > UffsImage.MaxSize) || (TotalSize > Int32.MaxValue))
                throw new InvalidOperationException("UFFS image is too large");
            byte[] Raw = new byte[(int)TotalSize];
            for (int I = 0; I < Raw.Length; I++)
                Raw[I] = 0xFF;

            for (int I = 0; I < Nodes.Count; I++)
                Nodes[I].BlockIndex = I;
            int NextDataBlock = Nodes.Count;

            foreach (var N in Nodes)
            {
                EncodeFileInfo(Raw, Geo, N.BlockIndex, N, N.IsDirectory);
                if (N.IsDirectory)
                    continue;
                int Len = N.Content.Length;
                int Offset = 0;
                // Head block pages 1..ppb-1.
                for (int PageId = 1; (PageId < PPB) && (Offset < Len); PageId++)
                {
                    int Take = Math.Min(PageDataCap, Len - Offset);
                    byte[] Part = new byte[Take];
                    Buffer.BlockCopy(N.Content, Offset, Part, 0, Take);
                    EncodePage(Raw, Geo, N.BlockIndex, PageId, Part, Take,
                        UffsImage.TypeFile, N.Parent.Serial, N.Serial, PageId);
                    Offset += Take;
                }
                // Continuation DATA blocks.
                int Fdn = 1;
                while (Offset < Len)
                {
                    if (Fdn > 0x3FFE)
                        throw new InvalidOperationException("UFFS file has too many data blocks");
                    if (NextDataBlock >= TotalBlocks)
                        throw new InvalidOperationException("UFFS block allocation overflow");
                    int BlockIndex = NextDataBlock++;
                    for (int PageId = 0; (PageId < PPB) && (Offset < Len); PageId++)
                    {
                        int Take = Math.Min(PageDataCap, Len - Offset);
                        byte[] Part = new byte[Take];
                        Buffer.BlockCopy(N.Content, Offset, Part, 0, Take);
                        EncodePage(Raw, Geo, BlockIndex, PageId, Part, Take,
                            UffsImage.TypeData, N.Serial, Fdn, PageId);
                        Offset += Take;
                    }
                    Fdn++;
                }
            }
            return Raw;
        }
    }
}
