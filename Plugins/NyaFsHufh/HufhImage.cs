using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsHufh
{
    public sealed class HufhPartition
    {
        public readonly int Index;
        public readonly string Name;
        public readonly string MtdDevice;
        public readonly uint FlashOffset;
        public readonly uint Size;
        public readonly uint Version;
        public readonly bool Valid;
        public readonly long DataOffset;

        public HufhPartition(int Index, string Name, string MtdDevice, uint FlashOffset, uint Size,
            uint Version, bool Valid, long DataOffset)
        {
            this.Index = Index;
            this.Name = Name;
            this.MtdDevice = MtdDevice;
            this.FlashOffset = FlashOffset;
            this.Size = Size;
            this.Version = Version;
            this.Valid = Valid;
            this.DataOffset = DataOffset;
        }
    }

    /// <summary>
    /// Fullhan recovery ROM created by the camera on an SD card
    /// (`&lt;product&gt;_recovery.rom`, e.g. `P05H_recovery.rom`).
    ///
    /// Layout (little-endian):
    ///   0x000  "HUFH" magic (u32 0x48465548)
    ///   0x004  u32 version (0xA0000001)
    ///   0x008  u32 header CRC32 over the first 0x220 bytes (this field zeroed)
    ///   0x00C  build date string
    ///   0x018  u32 firmware version
    ///   0x01C  u32 partition count hint
    ///   0x020  product name (16 bytes)
    ///   0x030  flash type string ("flash")
    ///   0x220  partition table: 8 entries x 0x38 bytes
    ///            +0x00 name[8], +0x08 mtd[32], +0x28 u32 flash offset,
    ///            +0x2C u32 size, +0x30 u32 version, +0x34 u32 valid
    ///   0x3E0  raw MTD copies concatenated in table order (often padded to 0x400)
    ///   EOF-4  u32 CRC32 over the data area
    ///
    /// The table offset is fixed; the data start is detected from the file size
    /// (0x400 when padded, 0x3E0 otherwise). Read-only: the CRC32 values are
    /// exposed but not regenerated.
    /// </summary>
    public sealed class HufhImage
    {
        public const int HeaderSize = 0x220;
        public const int MaxPartitions = 8;
        public const int PartitionEntrySize = 0x38;
        public const int TableOffset = 0x220;
        public const int TableSize = MaxPartitions * PartitionEntrySize;
        public const long PaddedDataOffset = 0x400;
        public const long TightDataOffset = TableOffset + TableSize;

        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("HUFH");
        private static readonly uint[] CrcTable = BuildCrcTable();

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly uint Version;
        public readonly uint HeaderCrc;
        public readonly uint CalculatedHeaderCrc;
        public readonly bool HeaderCrcValid;
        public readonly string BuildDate = "";
        public readonly uint FirmwareVersion;
        public readonly uint PartitionCountHint;
        public readonly string ProductName = "";
        public readonly string FlashType = "";
        public readonly HufhPartition[] Partitions = Array.Empty<HufhPartition>();
        public readonly long DataOffset;
        public readonly long DataLength;
        public readonly uint DataCrc;
        public readonly uint CalculatedDataCrc;
        public readonly bool DataCrcValid;

        private HufhImage(ImageData Raw, uint Version, uint HeaderCrc, uint CalculatedHeaderCrc,
            string BuildDate, uint FirmwareVersion, uint PartitionCountHint, string ProductName,
            string FlashType, HufhPartition[] Partitions, long DataOffset, long DataLength,
            uint DataCrc, uint CalculatedDataCrc)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.HeaderCrc = HeaderCrc;
            this.CalculatedHeaderCrc = CalculatedHeaderCrc;
            this.HeaderCrcValid = HeaderCrc == CalculatedHeaderCrc;
            this.BuildDate = BuildDate;
            this.FirmwareVersion = FirmwareVersion;
            this.PartitionCountHint = PartitionCountHint;
            this.ProductName = ProductName;
            this.FlashType = FlashType;
            this.Partitions = Partitions;
            this.DataOffset = DataOffset;
            this.DataLength = DataLength;
            this.DataCrc = DataCrc;
            this.CalculatedDataCrc = CalculatedDataCrc;
            this.DataCrcValid = DataCrc == CalculatedDataCrc;
            Correct = true;
        }

        public static HufhImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < TableOffset + TableSize + 4))
                return null;

            var Header = Data.ReadArray(0, TableOffset);
            if (!StartsWith(Header, 0, Magic))
                return null;

            var Version = ReadLe32(Header, 0x04);
            // 0xA0000001 in the reference image; keep the major nibble to survive
            // minor bumps without accepting arbitrary data.
            if ((Version & 0xFF000000u) != 0xA0000000u)
                return null;

            var HeaderCrc = ReadLe32(Header, 0x08);
            var CalculatedHeaderCrc = Crc32Zeroed(Header, 0x08);
            var BuildDate = CStr(Header, 0x0C, 12);
            var FirmwareVersion = ReadLe32(Header, 0x18);
            var PartitionCountHint = ReadLe32(Header, 0x1C);
            var ProductName = CStr(Header, 0x20, 16);
            var FlashType = CStr(Header, 0x30, 16);

            var Table = Data.ReadArray(TableOffset, TableSize);
            var Partitions = new List<HufhPartition>();
            long Total = 0;
            var StructurallyValid = true;

            for (var I = 0; I < MaxPartitions; I++)
            {
                var Base = I * PartitionEntrySize;
                var Name = CStr(Table, Base + 0x00, 8);
                var Mtd = CStr(Table, Base + 0x08, 32);
                var FlashOffset = ReadLe32(Table, Base + 0x28);
                var Size = ReadLe32(Table, Base + 0x2C);
                var EntryVersion = ReadLe32(Table, Base + 0x30);
                var ValidFlag = ReadLe32(Table, Base + 0x34);

                if ((Name.Length == 0) && (Size == 0) && (ValidFlag == 0))
                    continue;

                if ((ValidFlag > 1) || (Name.Length == 0) || !IsPrintable(Name))
                {
                    StructurallyValid = false;
                    break;
                }

                if (!IsPrintable(Mtd))
                {
                    StructurallyValid = false;
                    break;
                }

                var Valid = ValidFlag == 1;
                Partitions.Add(new HufhPartition(I, Name, Mtd, FlashOffset, Size, EntryVersion,
                    Valid, 0));
                if (Valid)
                    Total += Size;
            }

            if (!StructurallyValid || (Partitions.Count == 0) || (Total <= 0))
                return null;

            if (!TryDataOffset(Data.Length, Total, out var DataOffset))
                return null;

            // Assign the in-ROM offsets only to the valid entries; invalid entries
            // carry no payload.
            long Position = DataOffset;
            for (var I = 0; I < Partitions.Count; I++)
            {
                var P = Partitions[I];
                if (!P.Valid)
                {
                    Partitions[I] = new HufhPartition(P.Index, P.Name, P.MtdDevice, P.FlashOffset,
                        P.Size, P.Version, false, -1);
                    continue;
                }

                Partitions[I] = new HufhPartition(P.Index, P.Name, P.MtdDevice, P.FlashOffset,
                    P.Size, P.Version, true, Position);
                Position += P.Size;
            }

            var DataCrc = ReadLe32(Data.ReadArray(Data.Length - 4, 4), 0);
            var CalculatedDataCrc = Crc32(Data, DataOffset, Data.Length - DataOffset - 4);

            return new HufhImage(Data, Version, HeaderCrc, CalculatedHeaderCrc, BuildDate,
                FirmwareVersion, PartitionCountHint, ProductName, FlashType, Partitions.ToArray(),
                DataOffset, Total, DataCrc, CalculatedDataCrc);
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        private static bool TryDataOffset(long FileLength, long Total, out long DataOffset)
        {
            // Prefer the unpadded layout, then the 0x400-aligned one. Exact size
            // matching decides; a few trailing bytes are tolerated afterwards.
            foreach (var Exact in new[] { true, false })
            {
                foreach (var Candidate in new[] { TightDataOffset, PaddedDataOffset })
                {
                    if (Candidate + Total + 4 == FileLength)
                    {
                        DataOffset = Candidate;
                        return true;
                    }

                    if (!Exact && (DataOffsetCheck(Candidate, Total, FileLength)))
                    {
                        DataOffset = Candidate;
                        return true;
                    }
                }
            }

            DataOffset = -1;
            return false;
        }

        private static bool DataOffsetCheck(long Candidate, long Total, long FileLength) =>
            (Candidate + Total + 4 <= FileLength) && (Candidate >= TightDataOffset);

        private static string CStr(byte[] Data, int Offset, int Size)
        {
            var End = Offset;
            var Limit = Math.Min(Offset + Size, Data.Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset).Trim();
        }

        private static bool IsPrintable(string Value)
        {
            foreach (var C in Value)
                if ((C < 0x20) || (C > 0x7E))
                    return false;
            return true;
        }

        private static bool StartsWith(byte[] Data, int Offset, byte[] Needle)
        {
            if (Offset + Needle.Length > Data.Length)
                return false;
            for (var I = 0; I < Needle.Length; I++)
                if (Data[Offset + I] != Needle[I])
                    return false;
            return true;
        }

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static uint Crc32Zeroed(byte[] Data, int ZeroOffset)
        {
            var Copy = new byte[HeaderSize];
            Buffer.BlockCopy(Data, 0, Copy, 0, Math.Min(Data.Length, HeaderSize));
            for (var I = 0; I < 4; I++)
                Copy[ZeroOffset + I] = 0;
            return Crc32(Copy);
        }

        private static uint Crc32(byte[] Data) => Crc32(Data, 0, Data.Length);

        private static uint Crc32(byte[] Data, int Offset, int Length) =>
            Crc32Update(0xFFFFFFFFu, Data, Offset, Length) ^ 0xFFFFFFFFu;

        private static uint Crc32(ImageData Data, long Offset, long Length)
        {
            const int ChunkSize = 1 << 20;
            var Crc = 0xFFFFFFFFu;
            long Position = 0;

            while (Position < Length)
            {
                var Count = (int)Math.Min(ChunkSize, Length - Position);
                var Chunk = Data.ReadArray(Offset + Position, Count);
                Crc = Crc32Update(Crc, Chunk, 0, Count);
                Position += Count;
            }

            return Crc ^ 0xFFFFFFFFu;
        }

        private static uint Crc32Update(uint Crc, byte[] Data, int Offset, int Length)
        {
            for (var I = 0; I < Length; I++)
                Crc = CrcTable[(Crc ^ Data[Offset + I]) & 0xFF] ^ (Crc >> 8);
            return Crc;
        }

        private static uint[] BuildCrcTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                var Value = I;
                for (var Bit = 0; Bit < 8; Bit++)
                    Value = ((Value & 1) != 0) ? (0xEDB88320u ^ (Value >> 1)) : (Value >> 1);
                Table[I] = Value;
            }
            return Table;
        }
    }
}
