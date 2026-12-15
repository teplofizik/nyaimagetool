using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// MjolnFS — a small EEPROM filesystem for AT24C04..AT24C512 chips
    /// (Arduino/ESP), from styropyr0/MjolnFS.
    ///
    ///   0x00  boot sector (20 bytes):
    ///           char signature[8] = "MjolnFS\0"
    ///           u8   version (2)
    ///           u8   lastDataAddr[3] (little-endian)
    ///           u8   pageSize
    ///           u16  fileCount (little-endian)
    ///           u8   deleted
    ///           u32  bytesInUse (little-endian)
    ///         FAT entry 0 (unused), then entries 1..fileCount, 16 bytes each:
    ///           u8 startAddr[3], u8 size[3], char name[8], u8 status, u8 pad
    ///         file data starts at a chip-specific reserved offset and is
    ///         stored contiguously, in FAT order. status 1 = used, 0 = free.
    ///
    /// No directories, no timestamps, names up to 8 bytes.
    /// </summary>
    public sealed class MjolnFsImage
    {
        public const int BootSize = 20;
        public const int FatEntrySize = 16;
        public const int NameLength = 8;
        public const int MaxFiles = 16;
        public const int MaxSize = 64 * 1024;

        private const string Signature = "MjolnFS";
        private const byte Version = 2;

        /// <summary>Reserved area start for each supported AT24C size.</summary>
        private static readonly int[][] Chips =
        {
            new[] { 512, 136 },     // AT24C04
            new[] { 1024, 256 },    // AT24C08
            new[] { 2048, 496 },    // AT24C16
            new[] { 4096, 916 },    // AT24C32
            new[] { 8192, 1816 },   // AT24C64
            new[] { 16384, 3016 },  // AT24C128
            new[] { 32768, 4216 },  // AT24C256
            new[] { 65536, 6016 }   // AT24C512
        };

        public sealed class FileEntry
        {
            public string Name;
            public byte[] Content;
            public int Index;
            public int Offset;
            public int Start;
        }

        public readonly byte[] Data;
        public readonly int VersionNumber;
        public readonly int PageSize;
        public readonly int FileCount;
        public readonly int Deleted;
        public readonly long BytesInUse;
        public readonly int LastDataAddress;
        public readonly int? ReservedStart;
        public readonly FileEntry[] Files;
        public readonly bool Complete;

        private MjolnFsImage(byte[] Data, int VersionNumber, int PageSize, int FileCount, int Deleted,
            long BytesInUse, int LastDataAddress, int? ReservedStart, FileEntry[] Files, bool Complete)
        {
            this.Data = Data;
            this.VersionNumber = VersionNumber;
            this.PageSize = PageSize;
            this.FileCount = FileCount;
            this.Deleted = Deleted;
            this.BytesInUse = BytesInUse;
            this.LastDataAddress = LastDataAddress;
            this.ReservedStart = ReservedStart;
            this.Files = Files;
            this.Complete = Complete;
        }

        public long TotalSize => Data.Length;
        public int ActiveFiles => Files.Length;

        public static int? ReservedForSize(int Size)
        {
            foreach (var Chip in Chips)
                if (Chip[0] == Size)
                    return Chip[1];
            return null;
        }

        public static bool IsSupportedSize(int Size) => ReservedForSize(Size) != null;

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static MjolnFsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < BootSize + FatEntrySize) || (Data.Length > MaxSize))
                return null;

            for (var I = 0; I < Signature.Length; I++)
                if (Data[I] != (byte)Signature[I])
                    return null;
            if (Data[Signature.Length] != 0)
                return null;

            var VersionNumber = Data[8];
            if ((VersionNumber < 2) || (VersionNumber > 0x0F))
                return null;

            var LastDataAddress = Data[9] | (Data[10] << 8) | (Data[11] << 16);
            var PageSize = Data[12];
            if ((PageSize != 16) && (PageSize != 32) && (PageSize != 64) && (PageSize != 128))
                return null;

            var FileCount = Data[13] | (Data[14] << 8);
            var Deleted = Data[15];
            var BytesInUse = (uint)(Data[16] | (Data[17] << 8) | (Data[18] << 16) | (Data[19] << 24));
            var Reserved = ReservedForSize(Data.Length);
            var MaxEntries = (Data.Length - BootSize) / FatEntrySize;
            var Complete = true;

            if (FileCount > MaxEntries)
            {
                FileCount = MaxEntries;
                Complete = false;
            }

            var Files = new List<FileEntry>();
            var Names = new Dictionary<string, int>(StringComparer.Ordinal);

            for (var Index = 1; Index <= FileCount; Index++)
            {
                var Offset = BootSize + (Index * FatEntrySize);
                var Status = Data[Offset + 14];
                if (Status != 1)
                    continue;

                var Start = Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16);
                var Size = Data[Offset + 3] | (Data[Offset + 4] << 8) | (Data[Offset + 5] << 16);
                var Name = ReadName(Data, Offset + 6);

                if ((Name == null) || (Start < 0) || (Size < 0) || ((long)Start + Size > Data.Length) || (Start < BootSize))
                {
                    Complete = false;
                    continue;
                }

                // A later entry replaces an earlier one with the same name
                // (updateFile leaves the old entry with status 0; be tolerant).
                if (Names.TryGetValue(Name, out var Existing))
                {
                    Complete = false;
                    Files[Existing] = new FileEntry
                    {
                        Name = Name,
                        Content = Slice(Data, Start, Size),
                        Index = Index,
                        Offset = Offset,
                        Start = Start
                    };
                    continue;
                }

                Names[Name] = Files.Count;
                Files.Add(new FileEntry
                {
                    Name = Name,
                    Content = Slice(Data, Start, Size),
                    Index = Index,
                    Offset = Offset,
                    Start = Start
                });
            }

            return new MjolnFsImage(Data, VersionNumber, PageSize, FileCount, Deleted, BytesInUse,
                LastDataAddress, Reserved, Files.ToArray(), Complete);
        }

        public static byte[] Slice(byte[] Data, int Start, int Size)
        {
            var Result = new byte[Size];
            if (Size > 0)
                Buffer.BlockCopy(Data, Start, Result, 0, Size);
            return Result;
        }

        private static string ReadName(byte[] Data, int Offset)
        {
            var End = Offset;
            var Limit = Offset + NameLength;
            while ((End < Limit) && (Data[End] != 0))
            {
                if ((Data[End] < 0x20) || (Data[End] > 0x7E))
                    return null;
                End++;
            }

            if (End == Offset)
                return null;

            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        public static void WriteU24(byte[] Data, int Offset, int Value)
        {
            Data[Offset] = (byte)(Value & 0xFF);
            Data[Offset + 1] = (byte)((Value >> 8) & 0xFF);
            Data[Offset + 2] = (byte)((Value >> 16) & 0xFF);
        }
    }
}
