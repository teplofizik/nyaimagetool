using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX MNEMOFS (NAND flash file system) image parser.
    ///
    /// On-media layout (little-endian):
    ///   block 0 page 0: 26-byte superblock (magic 0x704B8E4D, npages,
    ///     pagesize, pagesperblock, nblocks, rootdir block, version)
    ///   root directory block (usually block 1): page 0 dirmeta (6 bytes:
    ///     magic 197, parent block, checksum), remaining pages hold 64-byte
    ///     direntry records (packed legacy or one per erased page).
    ///   Each directory is one erase block. Directories and regular files
    ///   are represented by direntries with oldloc/newloc history chains:
    ///     head oldloc == 0; a newer record references oldloc == previous
    ///     newloc; newloc == 0 is a tombstone. oldloc/newloc is the child
    ///     directory block for directories or the CTZ head page for files.
    ///
    /// Direntry (64 bytes): magic 131 @0, mode u16 @1, oldloc u32 @3,
    /// newloc u32 @7, namehash u16 @11, name[30] @13, ctime u64 @43,
    /// mtime u64 @51, size u32 @59, checksum @63. Checksum is the folded
    /// deterministic 8-bit hash over the first 63 bytes (mnemofs_dirent.c).
    ///
    /// File data is stored in CTZ pages: each logical unit index i holds
    /// pagesize - 4*nptrs(i) payload bytes, where nptrs(0)=0 and nptrs(i)=
    /// 1+v2(i) for i>0; backward page pointers (u32 LE) are stored at the
    /// end of the page: slot pow points to unit i - 2^pow. The direntry
    /// newloc is the head page at index finalidx (derived from file size).
    ///
    /// Root dirmeta checksum uses NuttX crc8 (Koopman polynomial, table
    /// 0xB2); non-root dirmeta uses the folded hash because the two NuttX
    /// sources use their own local checksum helpers.
    ///
    /// Reference: apache/nuttx fs/mnemofs/{mnemofs.h,mnemofs.c,
    /// mnemofs_dirent.c,mnemofs_file.c,mnemofs_ctz.c,mnemofs_alloc.c,
    /// mnemofs_rw.c} (Apache-2.0 or BSD-3-Clause, Copyright Saurav Pal).
    /// </summary>
    public sealed class MnemoFsImage
    {
        public const int SuperblockSize = 26;
        public const int DirmetaSize = 6;
        public const int DirentSize = 64;
        public const int NameFieldSize = 30;
        public const int MaxNameLength = 30;
        public const int FormatVersion = 1;
        public const uint Magic = 0x704B8E4Du;
        public const byte DirentMagic = 131;
        public const byte DirMagic = 197;
        public const uint LocationInvalid = 0;
        public const int MinPagesPerBlock = 2;
        public const int MaxPageSize = 65536;
        public const long MaxSize = 128L * 1024 * 1024;
        public const uint ModeMask = 0xF000;
        public const uint ModeDir = 0x4000;
        public const uint ModeReg = 0x8000;
        public const uint DefaultRootMode = 0x1ED; // 0755

        public sealed class Entry
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public byte[] Content;
            public uint Mode;
            public uint RawMode;
            public uint Location;
            public uint StoredSize;
            public DateTime Created;
            public DateTime Modified;
        }

        private sealed class RawDirent
        {
            public string Name;
            public byte[] NameBytes;
            public uint Mode;
            public uint OldLoc;
            public uint NewLoc;
            public ushort NameHash;
            public ulong CTime;
            public ulong MTime;
            public uint Size;
            public int Order;
        }

        public readonly byte[] Raw;
        public readonly int PageSize;
        public readonly int PagesPerBlock;
        public readonly int BlockCount;
        public readonly int TotalPages;
        public readonly int EraseSize;
        public readonly int EntriesPerPage;
        public readonly uint RootDirBlock;
        public readonly ushort Version;
        public readonly bool Complete;
        public readonly Entry[] Entries;
        public readonly uint RootMode;

        public long TotalSize => Raw.Length;

        private MnemoFsImage(byte[] Raw, int PageSize, int PagesPerBlock, int BlockCount,
            uint RootDirBlock, ushort Version, bool Complete, Entry[] Entries)
        {
            this.Raw = Raw;
            this.PageSize = PageSize;
            this.PagesPerBlock = PagesPerBlock;
            this.BlockCount = BlockCount;
            TotalPages = PageSize == 0 ? 0 : (BlockCount * PagesPerBlock);
            EraseSize = PageSize * PagesPerBlock;
            EntriesPerPage = PageSize / DirentSize;
            this.RootDirBlock = RootDirBlock;
            this.Version = Version;
            this.Complete = Complete;
            this.Entries = Entries;
            RootMode = DefaultRootMode;
        }

        public static ushort ReadU16(byte[] B, int O) =>
            (ushort)(B[O] | (B[O + 1] << 8));

        public static uint ReadU32(byte[] B, int O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        public static ulong ReadU64(byte[] B, int O) =>
            (ulong)ReadU32(B, O) | ((ulong)ReadU32(B, O + 4) << 32);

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

        public static void WriteU64(byte[] B, int O, ulong V)
        {
            WriteU32(B, O, (uint)V);
            WriteU32(B, O + 4, (uint)(V >> 32));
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

        /// <summary>NuttX crc8 (Koopman/0xB2 reflected polynomial).</summary>
        public static byte Crc8(byte[] Data, int Offset, int Length)
        {
            // NuttX crc8table() starts with 0xFF and inverts the result.
            int Crc = 0xFF;
            for (int I = 0; I < Length; I++)
            {
                Crc ^= Data[Offset + I];
                for (int K = 0; K < 8; K++)
                    Crc = ((Crc & 1) != 0) ? ((Crc >> 1) ^ 0xB2) : (Crc >> 1);
            }
            return (byte)(Crc ^ 0xFF);
        }

        /// <summary>mnemofs deterministic hash folded to one byte.</summary>
        public static byte FoldedHash8(byte[] Data, int Offset, int Length)
        {
            int Midpoint = Length / 2;
            uint Hash = 0;
            for (int I = 0; I < Length; I++)
            {
                uint Term1 = unchecked((uint)(Data[Offset + I] + (uint)I));
                uint Reverse = Data[Offset + Length - I - 1];
                int ReverseShift = Length - I - 1;
                uint Term2 = (ReverseShift >= 32) ? 0u : (Reverse >> ReverseShift);
                uint Product = unchecked(Term1 * Term2);
                uint Distance = (uint)((Midpoint > I) ? (Midpoint - I) : (I - Midpoint));
                int Shift = I % 32;
                Hash = unchecked(Hash + ((Product ^ Distance) << Shift));
            }
            return (byte)(Hash % 256);
        }

        public static ushort NameHash(byte[] Name, int Length)
        {
            uint Ret = 0;
            for (int I = 0; I < Length; I++)
            {
                uint IdxMult = unchecked((uint)(I + 1) % UInt16.MaxValue) + 1;
                uint Elem = unchecked((uint)(Name[I] + 1) % (UInt16.MaxValue + 1u));
                Elem = unchecked((uint)(((ulong)Elem * IdxMult * IdxMult) % (UInt16.MaxValue + 1u)));
                Ret = unchecked((Ret + Elem) % (UInt16.MaxValue + 1u));
            }
            return (ushort)Ret;
        }

        public static ushort NameHash(string Name)
        {
            byte[] Bytes = new UTF8Encoding(false, true).GetBytes(Name);
            return NameHash(Bytes, Bytes.Length);
        }

        public static byte DirentChecksum(byte[] EntryBuffer, int Offset) =>
            FoldedHash8(EntryBuffer, Offset, DirentSize - 1);

        public static byte RootDirmetaChecksum(byte[] Buffer, int Offset) =>
            Crc8(Buffer, Offset, DirmetaSize - 1);

        public static byte SubdirDirmetaChecksum(byte[] Buffer, int Offset) =>
            FoldedHash8(Buffer, Offset, DirmetaSize - 1);

        public static int Nptrs(uint Index)
        {
            if (Index == 0)
                return 0;
            int Count = 1;
            while ((Index & 1u) == 0)
            {
                Count++;
                Index >>= 1;
            }
            return Count;
        }

        public static int UnitDataArea(uint Index, int PageSize) =>
            PageSize - Nptrs(Index) * 4;

        public static bool IndexFromOffset(int PageSize, uint Offset, out uint Index,
            out uint PageOffset)
        {
            Index = 0;
            uint Off = Offset;
            for (int Guard = 0; Guard < 1_000_000; Guard++)
            {
                int Area = UnitDataArea(Index, PageSize);
                if (Area <= 0)
                {
                    PageOffset = 0;
                    return false;
                }
                if (Off < (uint)Area)
                {
                    PageOffset = Off;
                    return true;
                }
                Off -= (uint)Area;
                if (Index == UInt32.MaxValue)
                {
                    PageOffset = 0;
                    return false;
                }
                Index++;
            }
            PageOffset = 0;
            return false;
        }

        public static bool FinalIndexFromSize(int PageSize, uint FileSize, out uint FinalIndex)
        {
            FinalIndex = 0;
            if (!IndexFromOffset(PageSize, FileSize, out uint EofIndex, out uint EofOff))
                return false;
            if ((FileSize == 0) || (EofOff != 0))
                FinalIndex = EofIndex;
            else
            {
                if (EofIndex == 0)
                    return false;
                FinalIndex = EofIndex - 1;
            }
            return true;
        }

        private bool ResolvePage(uint HeadPage, uint HeadIndex, uint TargetIndex,
            out uint TargetPage)
        {
            TargetPage = 0;
            if ((HeadPage == LocationInvalid) || (HeadPage >= (uint)TotalPages) ||
                (TargetIndex > HeadIndex))
                return false;
            uint Page = HeadPage;
            uint Index = HeadIndex;
            int Guard = 0;
            while (Index > TargetIndex)
            {
                if (++Guard > 128)
                    return false;
                uint Diff = Index - TargetIndex;
                int Pow = 0;
                uint T = Diff;
                while (T > 1u)
                {
                    T >>= 1;
                    Pow++;
                }
                int MaxPow = 0;
                uint I = Index;
                while ((I & 1u) == 0)
                {
                    MaxPow++;
                    I >>= 1;
                }
                if (Pow > MaxPow)
                    Pow = MaxPow;
                if ((Pow + 1) * 4 > PageSize)
                    return false;
                int Off = (int)Page * PageSize + PageSize - (Pow + 1) * 4;
                if ((Off < 0) || (Off + 4 > Raw.Length))
                    return false;
                uint Ptr = ReadU32(Raw, Off);
                if ((Ptr == LocationInvalid) || (Ptr >= (uint)TotalPages))
                    return false;
                Page = Ptr;
                Index -= (1u << Pow);
            }
            TargetPage = Page;
            return true;
        }

        private bool ReadPage(uint Page, byte[] PageBuf)
        {
            if (Page >= (uint)TotalPages)
                return false;
            long Off = (long)Page * PageSize;
            if ((Off < 0) || (Off + PageSize > Raw.Length))
                return false;
            Buffer.BlockCopy(Raw, (int)Off, PageBuf, 0, PageSize);
            return true;
        }

        private bool ReadFileContent(uint HeadPage, uint FileSize, List<uint> UsedPages,
            HashSet<uint> GlobalUsedPages, ref bool Complete)
        {
            if (HeadPage == LocationInvalid || HeadPage >= (uint)TotalPages ||
                HeadPage / (uint)PagesPerBlock == 0)
            {
                Complete = false;
                return false;
            }
            if (!FinalIndexFromSize(PageSize, FileSize, out uint FinalIndex))
            {
                Complete = false;
                return false;
            }
            if ((ulong)FinalIndex + 1 > (ulong)TotalPages)
            {
                Complete = false;
                return false;
            }
            if (FileSize == 0)
            {
                if (!GlobalUsedPages.Add(HeadPage))
                    Complete = false;
                UsedPages?.Add(HeadPage);
                return true;
            }
            byte[] Page = new byte[PageSize];
            using var Out = new MemoryStream((int)Math.Min(FileSize, 16 * 1024 * 1024));
            uint Remaining = FileSize;
            for (uint Idx = 0; Idx <= FinalIndex && Remaining > 0; Idx++)
            {
                if (!ResolvePage(HeadPage, FinalIndex, Idx, out uint Pg))
                {
                    Complete = false;
                    return false;
                }
                if (Pg / (uint)PagesPerBlock == 0)
                {
                    Complete = false;
                    return false;
                }
                if (!GlobalUsedPages.Add(Pg))
                    Complete = false;
                UsedPages?.Add(Pg);
                if (!ReadPage(Pg, Page))
                {
                    Complete = false;
                    return false;
                }
                int Area = UnitDataArea(Idx, PageSize);
                int Take = (int)Math.Min((uint)Area, Remaining);
                Out.Write(Page, 0, Take);
                Remaining -= (uint)Take;
            }
            if (Remaining != 0)
            {
                Complete = false;
                return false;
            }
            FileContentResult = Out.ToArray();
            return true;
        }

        private byte[] FileContentResult;

        private static DateTime FromUnixSeconds(ulong Seconds)
        {
            if ((Seconds == 0) || (Seconds > 253402300799UL))
                return DateTime.MinValue;
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds((long)Seconds).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private bool ParseDirent(byte[] Buf, int Offset, int Order, out RawDirent Entry,
            ref bool Complete)
        {
            Entry = null;
            if (Buf[Offset] != DirentMagic)
                return false;
            if (DirentChecksum(Buf, Offset) != Buf[Offset + DirentSize - 1])
            {
                Complete = false;
                return false;
            }
            uint RawMode = ReadU16(Buf, Offset + 1);
            uint Type = RawMode & ModeMask;
            if ((Type != ModeDir) && (Type != ModeReg))
            {
                Complete = false;
                return false;
            }
            int NameLen = 0;
            while ((NameLen < NameFieldSize) && (Buf[Offset + 13 + NameLen] != 0))
                NameLen++;
            if (NameLen <= 0)
            {
                Complete = false;
                return false;
            }
            byte[] NameBytes = new byte[NameLen];
            Buffer.BlockCopy(Buf, Offset + 13, NameBytes, 0, NameLen);
            ushort StoredHash = ReadU16(Buf, Offset + 11);
            if (StoredHash != NameHash(NameBytes, NameLen))
            {
                Complete = false;
                return false;
            }
            string Name;
            try
            {
                Name = new UTF8Encoding(false, true).GetString(NameBytes);
            }
            catch
            {
                Complete = false;
                return false;
            }
            if ((Name.Length == 0) || (Name == ".") || (Name == "..") ||
                (Name.IndexOf('/') >= 0) || (Name.IndexOf('\\') >= 0))
            {
                Complete = false;
                return false;
            }
            Entry = new RawDirent
            {
                Name = Name,
                NameBytes = NameBytes,
                Mode = RawMode,
                OldLoc = ReadU32(Buf, Offset + 3),
                NewLoc = ReadU32(Buf, Offset + 7),
                NameHash = StoredHash,
                CTime = ReadU64(Buf, Offset + 43),
                MTime = ReadU64(Buf, Offset + 51),
                Size = ReadU32(Buf, Offset + 59),
                Order = Order
            };
            return true;
        }

        private List<RawDirent> ReadDirectorySlots(int Block, ref bool Complete)
        {
            var Valid = new List<RawDirent>();
            if ((Block <= 0) || (Block >= BlockCount))
            {
                Complete = false;
                return Valid;
            }
            byte[] Buf = new byte[PageSize];
            int Order = 0;
            long BlockBase = (long)Block * EraseSize;
            for (int P = 1; P < PagesPerBlock; P++)
            {
                long PageOff = BlockBase + (long)P * PageSize;
                if (PageOff + PageSize > Raw.Length)
                {
                    Complete = false;
                    break;
                }
                Buffer.BlockCopy(Raw, (int)PageOff, Buf, 0, PageSize);
                for (int Slot = 0; Slot < EntriesPerPage; Slot++, Order++)
                {
                    int Off = Slot * DirentSize;
                    if (Buf[Off] != DirentMagic)
                        continue;
                    if (ParseDirent(Buf, Off, Order, out RawDirent D, ref Complete))
                        Valid.Add(D);
                }
            }
            return Valid;
        }

        private List<RawDirent> FollowChains(List<RawDirent> Valid, ref bool Complete)
        {
            var Live = new List<RawDirent>();
            var SeenNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Head in Valid)
            {
                if (Head.OldLoc != LocationInvalid)
                    continue;
                RawDirent Current = Head;
                if (Current.NewLoc == LocationInvalid)
                    continue;
                bool Dead = false;
                foreach (var Cand in Valid)
                {
                    if (Cand.Order <= Head.Order)
                        continue;
                    if (Cand.OldLoc == Current.NewLoc)
                    {
                        Current = Cand;
                        if (Current.NewLoc == LocationInvalid)
                        {
                            Dead = true;
                            break;
                        }
                    }
                }
                if (Dead)
                    continue;
                if (!SeenNames.Add(Current.Name))
                {
                    Complete = false;
                    continue;
                }
                Live.Add(Current);
            }
            return Live;
        }

        private bool CheckDirmeta(int Block, bool IsRoot, int ExpectedParent)
        {
            long Off = (long)Block * EraseSize;
            if ((Off < 0) || (Off + DirmetaSize > Raw.Length))
                return false;
            if (Raw[Off] != DirMagic)
                return false;
            if (ReadU32(Raw, (int)Off + 1) != (uint)ExpectedParent)
                return false;
            byte Calc = IsRoot ? RootDirmetaChecksum(Raw, (int)Off)
                               : SubdirDirmetaChecksum(Raw, (int)Off);
            return Calc == Raw[Off + 5];
        }

        private void WalkDirectory(int Block, bool IsRoot, int ExpectedParent, string ParentPath,
            HashSet<int> ActiveDirs, HashSet<int> DirectoryBlocks, HashSet<uint> UsedFilePages,
            int Depth, ref bool Complete, List<Entry> Entries)
        {
            if (Depth > 64)
            {
                Complete = false;
                return;
            }
            if (!CheckDirmeta(Block, IsRoot, ExpectedParent))
            {
                Complete = false;
                return;
            }
            if (!DirectoryBlocks.Add(Block))
            {
                Complete = false;
                return;
            }
            ActiveDirs.Add(Block);
            var Valid = ReadDirectorySlots(Block, ref Complete);
            var Live = FollowChains(Valid, ref Complete);
            foreach (var D in Live)
            {
                if (!DirectoryBlocks.Contains(Block))
                    DirectoryBlocks.Add(Block);
                string Path = (ParentPath.Length == 0) ? D.Name : ParentPath + "/" + D.Name;
                bool IsDir = (D.Mode & ModeMask) == ModeDir;
                uint Perms = D.Mode & 0xFFFu;
                DateTime Created = FromUnixSeconds(D.CTime);
                DateTime Modified = FromUnixSeconds(D.MTime);
                var E = new Entry
                {
                    Name = D.Name,
                    Path = Path,
                    IsDirectory = IsDir,
                    Content = Array.Empty<byte>(),
                    Mode = Perms,
                    RawMode = D.Mode,
                    Location = D.NewLoc,
                    StoredSize = D.Size,
                    Created = Created,
                    Modified = Modified
                };
                Entries.Add(E);
                if (IsDir)
                {
                    if ((D.NewLoc >= (uint)BlockCount) || ActiveDirs.Contains((int)D.NewLoc))
                    {
                        Complete = false;
                        continue;
                    }
                    WalkDirectory((int)D.NewLoc, false, Block, Path, ActiveDirs,
                        DirectoryBlocks, UsedFilePages, Depth + 1, ref Complete, Entries);
                }
                else
                {
                    FileContentResult = Array.Empty<byte>();
                    ReadFileContent(D.NewLoc, D.Size, null, UsedFilePages, ref Complete);
                    E.Content = FileContentResult ?? Array.Empty<byte>();
                }
            }
            ActiveDirs.Remove(Block);
        }

        public static bool Detect(byte[] Raw) => TryParse(Raw) != null;

        public static MnemoFsImage TryParse(byte[] Raw)
        {
            if ((Raw == null) || (Raw.Length < SuperblockSize * 2) ||
                (Raw.Length > MaxSize))
                return null;
            if (ReadU32(Raw, 0) != Magic)
                return null;
            uint NPages = ReadU32(Raw, 4);
            uint PageSizeU = ReadU32(Raw, 8);
            uint PagesPerBlockU = ReadU32(Raw, 12);
            uint BlocksU = ReadU32(Raw, 16);
            uint RootDirU = ReadU32(Raw, 20);
            ushort Version = ReadU16(Raw, 24);
            if (Version > FormatVersion)
                return null;
            if ((PageSizeU < DirentSize) || (PageSizeU > MaxPageSize) ||
                ((PageSizeU % DirentSize) != 0))
                return null;
            if ((PagesPerBlockU < MinPagesPerBlock) || (PagesPerBlockU > 65536u))
                return null;
            if ((BlocksU < 2u) || (BlocksU > 0x7FFFFFFFu))
                return null;
            if ((ulong)BlocksU * PagesPerBlockU != NPages)
                return null;
            if ((ulong)NPages * PageSizeU != (ulong)Raw.Length)
                return null;
            if ((RootDirU == 0u) || (RootDirU >= BlocksU))
                return null;

            int PageSize = (int)PageSizeU;
            int PagesPerBlock = (int)PagesPerBlockU;
            int Blocks = (int)BlocksU;
            uint RootDir = RootDirU;

            // Validate root directory metadata with NuttX crc8.
            long RootOff = (long)RootDir * PageSize * PagesPerBlock;
            if ((RootOff < 0) || (RootOff + DirmetaSize > Raw.Length))
                return null;
            if (Raw[RootOff] != DirMagic)
                return null;
            if (ReadU32(Raw, (int)RootOff + 1) != RootDir)
                return null;
            if (RootDirmetaChecksum(Raw, (int)RootOff) != Raw[RootOff + 5])
                return null;

            bool Complete = true;
            var Entries = new List<Entry>();
            var ActiveDirs = new HashSet<int>();
            var DirectoryBlocks = new HashSet<int>();
            var UsedFilePages = new HashSet<uint>();
            // Create a temporary instance to use its Raw/PageSize helpers.
            var Temp = new MnemoFsImage(Raw, PageSize, PagesPerBlock, Blocks, RootDir,
                Version, true, Array.Empty<Entry>());
            Temp.WalkDirectory((int)RootDir, true, (int)RootDir, "", ActiveDirs,
                DirectoryBlocks, UsedFilePages, 0, ref Complete, Entries);

            foreach (uint Page in UsedFilePages)
            {
                int Blk = (int)(Page / (uint)PagesPerBlock);
                if (DirectoryBlocks.Contains(Blk))
                {
                    Complete = false;
                    break;
                }
            }
            return new MnemoFsImage(Raw, PageSize, PagesPerBlock, Blocks, RootDir,
                Version, Complete, Entries.ToArray());
        }
    }
}
