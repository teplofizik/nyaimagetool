using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAvm
{
    /// <summary>
    /// AVM uimg firmware container (magic "VER3", used in FRITZ!Box firmware
    /// images, e.g. FRITZ!Box 6591/6660 Cable update files).
    ///
    /// 252-byte big-endian header:
    ///   0x00  magic "VER3" (0x56455233)
    ///   0x04  name[20], creation date/time, version (3), total size,
    ///         partition count, header CRC32, data CRC32,
    ///         per-partition CRC32[20], size[20], device[20], data[20]
    /// Then the partition payloads in order. Header CRC is computed with the
    /// header CRC field zeroed; data CRC covers all partition data.
    ///
    /// Known device ids: 2 ATOM_KERNEL, 3 ATOM_ROOTFS, 8 ARM_KERNEL,
    /// 9 ARM_ROOTFS, 10 GWFS. Read-only.
    /// </summary>
    public sealed class AvmUimgImage
    {
        public const uint Magic = 0x56455233;
        public const int HeaderSize = 252;
        public const int MaxPartitions = 20;
        public const int MaxImageSize = 1024 * 1024 * 1024;

        private static readonly uint[] CrcTable = BuildCrcTable();

        public sealed class Partition
        {
            public readonly string Name;
            public readonly int Device;
            public readonly long Offset;
            public readonly long Size;
            public readonly uint Crc;
            public readonly string Description;

            public Partition(string Name, int Device, long Offset, long Size, uint Crc, string Description)
            {
                this.Name = Name;
                this.Device = Device;
                this.Offset = Offset;
                this.Size = Size;
                this.Crc = Crc;
                this.Description = Description;
            }
        }

        public readonly bool Correct;
        public readonly string Name;
        public readonly DateTime CreatedUtc;
        public readonly uint Version;
        public readonly long Size;
        public readonly int PartitionCount;
        public readonly bool HeaderCrcValid;
        public readonly bool DataCrcValid;
        public readonly Partition[] Partitions;

        private AvmUimgImage(string Name, DateTime CreatedUtc, uint Version, long Size,
            int PartitionCount, bool HeaderCrcValid, bool DataCrcValid, Partition[] Partitions)
        {
            this.Name = Name;
            this.CreatedUtc = CreatedUtc;
            this.Version = Version;
            this.Size = Size;
            this.PartitionCount = PartitionCount;
            this.HeaderCrcValid = HeaderCrcValid;
            this.DataCrcValid = DataCrcValid;
            this.Partitions = Partitions;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static AvmUimgImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + 1) || (Data.Length > MaxImageSize))
                return null;

            var Head = Data.ReadArray(0, HeaderSize);
            if (ReadBe32(Head, 0) != Magic)
                return null;

            var Name = ReadAscii(Head, 4, 20);
            var Created = new DateTime(
                1900 + Head[24], Math.Min(12, Math.Max(1, (int)Head[25])), Math.Min(28, Math.Max(1, (int)Head[26])),
                Math.Min(23, (int)Head[28]), Math.Min(59, (int)Head[29]), Math.Min(59, (int)Head[30]), DateTimeKind.Utc);
            var Version = ReadBe32(Head, 32);
            var TotalSize = ReadBe32(Head, 36);
            var Count = (int)ReadBe32(Head, 40);
            var StoredHeadCrc = ReadBe32(Head, 44);
            var StoredDataCrc = ReadBe32(Head, 48);

            if (Version != 3)
                return null;
            if ((Count < 1) || (Count > MaxPartitions))
                return null;
            if ((TotalSize != (uint)Data.Length) || (Data.Length < HeaderSize))
                return null;

            var HeadForCrc = (byte[])Head.Clone();
            HeadForCrc[44] = 0;
            HeadForCrc[45] = 0;
            HeadForCrc[46] = 0;
            HeadForCrc[47] = 0;
            if (Crc32(HeadForCrc, 0, HeaderSize) != StoredHeadCrc)
                return null;

            var Parts = new List<Partition>();
            long Offset = HeaderSize;
            var UsedNames = new HashSet<string>();
            for (var I = 0; I < Count; I++)
            {
                var PartSize = ReadBe32(Head, 132 + I * 4);
                var PartCrc = ReadBe32(Head, 52 + I * 4);
                var Dev = Head[212 + I];
                if ((PartSize == 0) || (Offset + PartSize > Data.Length))
                    return null;

                var BaseName = DeviceName(Dev);
                var NamePart = BaseName;
                var Suffix = 2;
                while (!UsedNames.Add(NamePart))
                    NamePart = BaseName + "_" + (Suffix++);

                Parts.Add(new Partition(NamePart, Dev, Offset, PartSize, PartCrc,
                    $"{BaseName} (device {Dev})"));
                Offset += PartSize;
            }

            if (Offset != TotalSize)
                return null;

            var DataCrc = Crc32(Data, HeaderSize, (int)(TotalSize - HeaderSize));
            if (DataCrc != StoredDataCrc)
                return null;

            return new AvmUimgImage(Name, Created, Version, TotalSize,
                Count, true, true, Parts.ToArray());
        }

        private static string DeviceName(int Dev)
        {
            switch (Dev)
            {
                case 2: return "atom-kernel";
                case 3: return "atom-rootfs";
                case 8: return "arm-kernel";
                case 9: return "arm-rootfs";
                case 10: return "gwfs";
                default: return $"part_{Dev}";
            }
        }

        private static string ReadAscii(byte[] Data, int Offset, int Length)
        {
            var End = Math.Min(Data.Length, Offset + Length);
            var Builder = new StringBuilder();
            for (var I = Offset; I < End; I++)
            {
                var Value = Data[I];
                if (Value == 0)
                    break;
                Builder.Append((Value >= 0x20 && Value <= 0x7E) ? (char)Value : '?');
            }
            return Builder.ToString();
        }

        private static uint[] BuildCrcTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                var C = I;
                for (var J = 0; J < 8; J++)
                    C = ((C & 1) != 0) ? (0xEDB88320u ^ (C >> 1)) : (C >> 1);
                Table[I] = C;
            }
            return Table;
        }

        private static uint Crc32(ImageData Data, long Offset, int Length)
        {
            var Crc = 0xFFFFFFFFu;
            long Pos = Offset;
            var Remaining = Length;
            var Chunk = new byte[64 * 1024];
            while (Remaining > 0)
            {
                var Count = Math.Min(Chunk.Length, Remaining);
                var Block = Data.ReadArray(Pos, Count);
                for (var I = 0; I < Count; I++)
                    Crc = CrcTable[(Crc ^ Block[I]) & 0xFF] ^ (Crc >> 8);
                Pos += Count;
                Remaining -= Count;
            }
            return Crc ^ 0xFFFFFFFFu;
        }

        private static uint Crc32(byte[] Data, int Offset, int Length)
        {
            var Crc = 0xFFFFFFFFu;
            for (var I = Offset; I < Offset + Length; I++)
                Crc = CrcTable[(Crc ^ Data[I]) & 0xFF] ^ (Crc >> 8);
            return Crc ^ 0xFFFFFFFFu;
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
