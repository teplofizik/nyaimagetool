using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NuttX XIPFS (contiguous execute-in-place file system) image parser.
    ///
    /// On-media layout (all little-endian, NuttX XIPFS version 2):
    ///   erase block 0: superblock copy A
    ///   erase block 1: superblock copy B
    ///   blocks 2..5: metadata ring (4 erase blocks, one generation per slot)
    ///   blocks 6..: data region, files occupy one contiguous extent of
    ///               whole erase blocks
    ///
    /// Superblock (40 bytes): magic 0x58495046 ("XIPF"), version, erasesize,
    /// blocksize, nblocks, meta_start, meta_nblocks, data_start, data_nblocks,
    /// CRC32 (NuttX crc32: reflected poly 0xEDB88320, init 0, no final xor)
    /// over the first 36 bytes.
    ///
    /// A metadata slot holds a generation header (magic "XGEN" u32
    /// 0x5847454E, seq, nentries, CRC) in the first read/write block and
    /// fixed 64-byte dirents in the following blocks. CRC covers the 12 header
    /// bytes (magic, seq, nentries) followed by every full body block used by
    /// nentries (including 0xFF padding). The active generation is the valid
    /// slot with the highest sequence number.
    ///
    /// Dirent (64 bytes): name[32] (NUL-terminated, max 31 bytes), size,
    /// start_block, nblocks, flags (bit 0 = directory), id (u16, never 0),
    /// parent (u16, 0 = root), reserved[12]. The root directory is implicit
    /// id 0 and has no record.
    ///
    /// Reference: apache/nuttx fs/xipfs/{xipfs.h,xipfs_flash.c,xipfs_meta.c,
    /// xipfs_vfs.c} and include/nuttx/fs/xipfs.h (Apache-2.0).
    /// </summary>
    public sealed class XipfsImage
    {
        public const int SuperblockSize = 40;
        public const int DirentSize = 64;
        public const int GenHeaderSize = 16;
        public const int NameFieldSize = 32;
        public const int MaxNameLength = 31;
        public const int SuperblockA = 0;
        public const int SuperblockB = 1;
        public const int MetaStart = 2;
        public const int MetaBlocks = 4;
        public const int DataStart = 6;
        public const int MinBlocks = DataStart + 1;
        public const int Version = 2;
        public const uint Magic = 0x58495046u;       // "XIPF"
        public const uint GenMagic = 0x5847454Eu;    // "XGEN"
        public const uint FlagDirectory = 1u;
        public const uint ReadOnlyMode = 0x16Du;     // 0555
        public const int MaxBlockSize = 65536;
        public const int MaxEraseSize = 16 * 1024 * 1024;
        public const long MaxSize = 128L * 1024 * 1024;

        public sealed class Entry
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public byte[] Content;
            public uint Mode;
            public uint NodeOffset;
            public uint Size;
            public uint StartBlock;
            public uint BlockCount;
            public ushort Id;
            public ushort Parent;
        }

        private sealed class Superblock
        {
            public uint Magic;
            public uint Version;
            public uint EraseSize;
            public uint BlockSize;
            public uint TotalBlocks;
            public uint MetaStart;
            public uint MetaBlocks;
            public uint DataStart;
            public uint DataBlocks;
            public uint Crc;
        }

        private sealed class RawDirent
        {
            public string Name;
            public byte[] NameBytes;
            public uint Size;
            public uint StartBlock;
            public uint BlockCount;
            public uint Flags;
            public bool IsDirectory;
            public ushort Id;
            public ushort Parent;
            public int Order;
            public Entry Entry;
        }

        public readonly byte[] Raw;
        public readonly int BlockSize;
        public readonly int EraseSize;
        public readonly int TotalBlocks;
        public readonly uint MetaStartOffset;
        public readonly uint MetaBlockCount;
        public readonly int DataStartBlock;
        public readonly int DataBlockCount;
        public readonly int EntriesPerBlock;
        public readonly int MaxEntries;
        public readonly uint SelectedSlot;
        public readonly uint SelectedSequence;
        public readonly uint GenerationCount;
        public readonly bool SuperblockFromCopyB;
        public readonly bool Complete;
        public readonly Entry[] Entries;

        public long TotalSize => Raw.Length;

        private XipfsImage(byte[] Raw, Superblock S, int SelectedSlot, uint SelectedSequence,
            uint GenerationCount, bool CopyB, bool Complete, Entry[] Entries)
        {
            this.Raw = Raw;
            BlockSize = (int)S.BlockSize;
            EraseSize = (int)S.EraseSize;
            TotalBlocks = (int)S.TotalBlocks;
            MetaStartOffset = S.MetaStart;
            MetaBlockCount = S.MetaBlocks;
            DataStartBlock = (int)S.DataStart;
            DataBlockCount = (int)S.DataBlocks;
            EntriesPerBlock = BlockSize / DirentSize;
            MaxEntries = (EraseSize / BlockSize - 1) * EntriesPerBlock;
            this.SelectedSlot = (uint)SelectedSlot;
            this.SelectedSequence = SelectedSequence;
            this.GenerationCount = GenerationCount;
            SuperblockFromCopyB = CopyB;
            this.Complete = Complete;
            this.Entries = Entries;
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

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            uint[] T = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int K = 0; K < 8; K++)
                    C = ((C & 1) != 0) ? ((C >> 1) ^ 0xEDB88320u) : (C >> 1);
                T[I] = C;
            }
            return T;
        }

        /// <summary>NuttX crc32part: init value is supplied, no final xor.</summary>
        public static uint Crc32Part(byte[] Data, int Offset, int Length, uint Crc)
        {
            for (int I = 0; I < Length; I++)
                Crc = CrcTable[(Crc ^ Data[Offset + I]) & 0xFF] ^ (Crc >> 8);
            return Crc;
        }

        public static uint Crc32(byte[] Data, int Offset, int Length) =>
            Crc32Part(Data, Offset, Length, 0);

        private static bool ReadSuperblockAt(byte[] Raw, int Offset, out Superblock S)
        {
            S = null;
            if ((Offset < 0) || ((long)Offset + SuperblockSize > Raw.Length))
                return false;
            uint Magic = ReadU32(Raw, Offset);
            uint Version = ReadU32(Raw, Offset + 4);
            if ((Magic != XipfsImage.Magic) || (Version != XipfsImage.Version))
                return false;
            uint StoredCrc = ReadU32(Raw, Offset + 36);
            if (Crc32(Raw, Offset, 36) != StoredCrc)
                return false;
            S = new Superblock
            {
                Magic = Magic,
                Version = Version,
                EraseSize = ReadU32(Raw, Offset + 8),
                BlockSize = ReadU32(Raw, Offset + 12),
                TotalBlocks = ReadU32(Raw, Offset + 16),
                MetaStart = ReadU32(Raw, Offset + 20),
                MetaBlocks = ReadU32(Raw, Offset + 24),
                DataStart = ReadU32(Raw, Offset + 28),
                DataBlocks = ReadU32(Raw, Offset + 32),
                Crc = StoredCrc
            };
            return true;
        }

        private static bool ValidateGeometry(byte[] Raw, Superblock S)
        {
            if ((S.BlockSize < DirentSize) || (S.BlockSize > MaxBlockSize) ||
                ((S.BlockSize % DirentSize) != 0))
                return false;
            if ((S.EraseSize <= S.BlockSize) || (S.EraseSize > MaxEraseSize) ||
                ((S.EraseSize % S.BlockSize) != 0))
                return false;
            if (S.TotalBlocks < MinBlocks)
                return false;
            if ((ulong)S.TotalBlocks * S.EraseSize != (ulong)Raw.Length)
                return false;
            if (S.MetaStart < (uint)SuperblockB + 1u)
                return false;
            if (S.MetaBlocks < 2u)
                return false;
            if ((ulong)S.MetaStart + S.MetaBlocks > S.DataStart)
                return false;
            if (S.DataBlocks == 0u)
                return false;
            if ((ulong)S.DataStart + S.DataBlocks > S.TotalBlocks)
                return false;
            return true;
        }

        private static Superblock FindSuperblock(byte[] Raw, out bool CopyB)
        {
            CopyB = false;
            if (ReadSuperblockAt(Raw, 0, out Superblock A))
            {
                if (ValidateGeometry(Raw, A))
                    return A;
                if (A.EraseSize > A.BlockSize && A.EraseSize <= MaxEraseSize &&
                    (long)A.EraseSize + SuperblockSize <= Raw.Length)
                {
                    int OffsetB = (int)A.EraseSize;
                    if (ReadSuperblockAt(Raw, OffsetB, out Superblock B) &&
                        ValidateGeometry(Raw, B))
                    {
                        CopyB = true;
                        return B;
                    }
                }
                return null;
            }

            // Copy A is damaged or erased: locate copy B at a plausible erase
            // block boundary (powers of two from 128 bytes through the limit).
            for (long Offset = 128; (Offset + SuperblockSize <= Raw.Length) &&
                                   (Offset <= MaxEraseSize); Offset <<= 1)
            {
                if (ReadSuperblockAt(Raw, (int)Offset, out Superblock B) &&
                    (B.EraseSize == (uint)Offset) && ValidateGeometry(Raw, B))
                {
                    CopyB = true;
                    return B;
                }
            }
            return null;
        }

        private static int BodyBlocks(int Entries, int EntriesPerBlock) =>
            (Entries == 0) ? 0 : ((Entries + EntriesPerBlock - 1) / EntriesPerBlock);

        private static bool VerifyGeneration(byte[] Raw, Superblock S, int Slot,
            out uint Seq, out uint EntryCount)
        {
            Seq = 0;
            EntryCount = 0;
            int BlockSize = (int)S.BlockSize;
            int EraseSize = (int)S.EraseSize;
            long Base = ((long)S.MetaStart + Slot) * EraseSize;
            if ((Base < 0) || (Base + BlockSize > Raw.Length))
                return false;
            int Off = (int)Base;
            if (ReadU32(Raw, Off) != GenMagic)
                return false;
            Seq = ReadU32(Raw, Off + 4);
            EntryCount = ReadU32(Raw, Off + 8);
            uint StoredCrc = ReadU32(Raw, Off + 12);
            int EntriesPerBlock = BlockSize / DirentSize;
            long MaxEntries = (long)(EraseSize / BlockSize - 1) * EntriesPerBlock;
            if (EntryCount > (uint)MaxEntries)
                return false;
            int Body = BodyBlocks((int)EntryCount, EntriesPerBlock);
            if ((long)(Body + 1) * BlockSize > EraseSize)
                return false;
            uint Crc = Crc32Part(Raw, Off, 12, 0);
            for (int I = 0; I < Body; I++)
            {
                long BodyOff = Base + (long)(I + 1) * BlockSize;
                Crc = Crc32Part(Raw, (int)BodyOff, BlockSize, Crc);
            }
            return Crc == StoredCrc;
        }

        private static string DecodeName(byte[] Raw, int Offset, out byte[] NameBytes,
            out bool Valid)
        {
            Valid = false;
            NameBytes = null;
            int Len = 0;
            while ((Len < NameFieldSize) && (Raw[Offset + Len] != 0))
                Len++;
            if ((Len == 0) || (Len >= NameFieldSize))
                return null;
            NameBytes = new byte[Len];
            Buffer.BlockCopy(Raw, Offset, NameBytes, 0, Len);
            try
            {
                string Name = new UTF8Encoding(false, true).GetString(NameBytes);
                Valid = true;
                return Name;
            }
            catch
            {
                return null;
            }
        }

        public static bool Detect(byte[] Raw) => TryParse(Raw) != null;

        public static XipfsImage TryParse(byte[] Raw)
        {
            if ((Raw == null) || (Raw.Length < (long)MinBlocks * 64) || (Raw.Length > MaxSize))
                return null;
            Superblock S = FindSuperblock(Raw, out bool CopyB);
            if (S == null)
                return null;

            int BlockSize = (int)S.BlockSize;
            int EraseSize = (int)S.EraseSize;
            int EntriesPerBlock = BlockSize / DirentSize;

            // Find the valid metadata generation with the highest sequence.
            bool Found = false;
            int BestSlot = 0;
            uint BestSeq = 0;
            uint BestCount = 0;
            uint ValidCount = 0;
            for (int Slot = 0; Slot < (int)S.MetaBlocks; Slot++)
            {
                if (!VerifyGeneration(Raw, S, Slot, out uint Seq, out uint Count))
                    continue;
                ValidCount++;
                if (!Found || Seq > BestSeq)
                {
                    Found = true;
                    BestSlot = Slot;
                    BestSeq = Seq;
                    BestCount = Count;
                }
            }
            if (!Found)
                return null;

            bool Complete = true;
            long Base = ((long)S.MetaStart + BestSlot) * EraseSize;
            int Body = BodyBlocks((int)BestCount, EntriesPerBlock);
            var RawEntries = new List<RawDirent>();
            var Ids = new HashSet<ushort>();
            var NamesByParent = new HashSet<(ushort, string)>();
            uint Index = 0;
            for (int Bi = 0; Bi < Body && Index < BestCount; Bi++)
            {
                long BodyOff = Base + (long)(Bi + 1) * BlockSize;
                for (int J = 0; J < EntriesPerBlock && Index < BestCount; J++, Index++)
                {
                    int Off = (int)(BodyOff + (long)J * DirentSize);
                    uint Size = ReadU32(Raw, Off + 32);
                    uint Start = ReadU32(Raw, Off + 36);
                    uint Blocks = ReadU32(Raw, Off + 40);
                    uint Flags = ReadU32(Raw, Off + 44);
                    ushort Id = ReadU16(Raw, Off + 48);
                    ushort Parent = ReadU16(Raw, Off + 50);
                    bool IsDir = (Flags & FlagDirectory) != 0;
                    string Name = DecodeName(Raw, Off, out byte[] NameBytes, out bool NameValid);
                    if (!NameValid || (Id == 0) || (Name == ".") || (Name == "..") ||
                        (Name.IndexOf('/') >= 0) || (Name.IndexOf('\\') >= 0))
                    {
                        Complete = false;
                        continue;
                    }
                    if (!Ids.Add(Id))
                    {
                        Complete = false;
                        continue;
                    }
                    if (!NamesByParent.Add((Parent, Name)))
                    {
                        Complete = false;
                        continue;
                    }
                    if (IsDir)
                    {
                        if ((Start != 0) || (Blocks != 0) || (Size != 0))
                        {
                            Complete = false;
                            continue;
                        }
                    }
                    else
                    {
                        if ((Start < S.DataStart) || (Blocks == 0) ||
                            ((ulong)Start + Blocks > (ulong)S.DataStart + S.DataBlocks) ||
                            ((ulong)Size > (ulong)Blocks * S.EraseSize))
                        {
                            Complete = false;
                            continue;
                        }
                    }
                    RawEntries.Add(new RawDirent
                    {
                        Name = Name,
                        NameBytes = NameBytes,
                        Size = Size,
                        StartBlock = Start,
                        BlockCount = Blocks,
                        Flags = Flags,
                        IsDirectory = IsDir,
                        Id = Id,
                        Parent = Parent,
                        Order = RawEntries.Count
                    });
                }
            }

            // Validate the directory tree: every parent is an existing
            // directory and following parents reaches root id 0.
            var ById = new Dictionary<ushort, RawDirent>();
            foreach (var R in RawEntries)
                if (!ById.ContainsKey(R.Id))
                    ById[R.Id] = R;
            var Paths = new Dictionary<ushort, string>();
            bool BuildPath(RawDirent R, HashSet<ushort> Visiting, out string Path)
            {
                Path = null;
                if (Visiting.Contains(R.Id))
                {
                    Complete = false;
                    return false;
                }
                Visiting.Add(R.Id);
                if (R.Parent == 0)
                {
                    Path = R.Name;
                }
                else
                {
                    if (!ById.TryGetValue(R.Parent, out RawDirent P) || !P.IsDirectory)
                    {
                        Complete = false;
                        Visiting.Remove(R.Id);
                        return false;
                    }
                    if (!BuildPath(P, Visiting, out string ParentPath))
                    {
                        Visiting.Remove(R.Id);
                        return false;
                    }
                    Path = ParentPath + "/" + R.Name;
                }
                Visiting.Remove(R.Id);
                return true;
            }

            var Entries = new List<Entry>();
            foreach (var R in RawEntries)
            {
                if (!BuildPath(R, new HashSet<ushort>(), out string Path))
                    continue;
                Paths[R.Id] = Path;
                byte[] Content = Array.Empty<byte>();
                if (!R.IsDirectory && (R.Size > 0))
                {
                    long Off = (long)R.StartBlock * S.EraseSize;
                    if ((Off + R.Size) > Raw.Length)
                    {
                        Complete = false;
                    }
                    else
                    {
                        Content = new byte[(int)R.Size];
                        Buffer.BlockCopy(Raw, (int)Off, Content, 0, (int)R.Size);
                    }
                }
                var E = new Entry
                {
                    Name = R.Name,
                    Path = Path,
                    IsDirectory = R.IsDirectory,
                    Content = Content,
                    Mode = ReadOnlyMode,
                    NodeOffset = R.Id,
                    Size = R.Size,
                    StartBlock = R.StartBlock,
                    BlockCount = R.BlockCount,
                    Id = R.Id,
                    Parent = R.Parent
                };
                R.Entry = E;
                Entries.Add(E);
            }

            // Check contiguous extents do not overlap each other.
            var Extents = new List<(long Start, long End)>();
            foreach (var R in RawEntries)
            {
                if (R.IsDirectory || R.Entry == null)
                    continue;
                long Start = R.StartBlock;
                long End = (long)R.StartBlock + R.BlockCount;
                foreach (var E in Extents)
                {
                    if ((Start < E.End) && (E.Start < End))
                    {
                        Complete = false;
                        break;
                    }
                }
                Extents.Add((Start, End));
            }

            return new XipfsImage(Raw, S, BestSlot, BestSeq, ValidCount, CopyB,
                Complete, Entries.ToArray());
        }
    }
}
