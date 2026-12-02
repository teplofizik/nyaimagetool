using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsBdl
{
    /// <summary>
    /// BDL firmware package (`ibdl` header, `ipkg` packages).
    ///
    /// Packed little-endian header (2345 bytes):
    ///   0x0000  "ibdl"
    ///   0x0004  file version [8]
    ///   0x000C  u32 unknown
    ///   0x0010  u32 package count
    ///   0x0014  unknown [12]
    ///   0x0020  date [256]
    ///   0x0120  manufacturer [256]
    ///   0x0220  model [256]
    ///   0x0320  unknown [9]
    ///   0x0329  version [256]
    ///   0x0429  info [1280]
    ///
    /// Then `pkg_count` × (u64 offset, u64 size) — absolute offsets.
    ///
    /// Package header (1085 bytes):
    ///   0x0000  "ipkg"
    ///   0x0004  unknown [12]
    ///   0x0010  u32 entry count
    ///   0x0014  unknown [12]
    ///   0x0020  version [256]
    ///   0x0120  manufacturer [256]
    ///   0x0220  name [256]
    ///   0x0320  unknown [285]
    ///
    /// Entry (276 bytes):
    ///   0x0000  name [256]
    ///   0x0100  u64 data offset (relative to the package)
    ///   0x0108  u64 data size
    ///   0x0110  u32 CRC32
    ///
    /// Layout source: theubusu/unixtract `src/formats/bdl` (MIT).
    /// </summary>
    public sealed class BdlImage
    {
        public const int HeaderSize = 2345;
        public const int ListEntrySize = 16;
        public const int PackageHeaderSize = 1085;
        public const int EntrySize = 276;
        public const int MaxSize = 512 * 1024 * 1024;

        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("ibdl");
        private static readonly byte[] PackageMagic = Encoding.ASCII.GetBytes("ipkg");

        public sealed class File
        {
            public string Name;
            public long Offset;
            public long Size;
            public uint Crc;
        }

        public sealed class Package
        {
            public long Offset;
            public long Size;
            public string Name;
            public string Version;
            public string Manufacturer;
            public File[] Files;
        }

        public readonly bool Correct;
        public readonly string FileVersion;
        public readonly string Date;
        public readonly string Manufacturer;
        public readonly string Model;
        public readonly string Version;
        public readonly string Info;
        public readonly Package[] Packages;

        private BdlImage(string FileVersion, string Date, string Manufacturer, string Model,
            string Version, string Info, Package[] Packages)
        {
            this.FileVersion = FileVersion;
            this.Date = Date;
            this.Manufacturer = Manufacturer;
            this.Model = Model;
            this.Version = Version;
            this.Info = Info;
            this.Packages = Packages;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static bool HasSignature(byte[] Head) =>
            (Head != null) && (Head.Length >= 4) && (Head[0] == (byte)'i') &&
            (Head[1] == (byte)'b') && (Head[2] == (byte)'d') && (Head[3] == (byte)'l');

        public static BdlImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + ListEntrySize) || (Data.Length > MaxSize))
                return null;
            if (!HasSignature(Data))
                return null;

            var PackageCount = (int)ReadU32(Data, 0x10);
            if ((PackageCount <= 0) || (PackageCount > 64))
                return null;
            if ((long)HeaderSize + (long)PackageCount * ListEntrySize > Data.Length)
                return null;

            var Packages = new List<Package>();
            for (var I = 0; I < PackageCount; I++)
            {
                var Base = HeaderSize + I * ListEntrySize;
                var Offset = (long)ReadU64(Data, Base);
                var Size = (long)ReadU64(Data, Base + 8);
                if ((Offset <= 0) || (Size <= 0) || (Offset + Size > Data.Length))
                    return null;
                if ((Offset + PackageHeaderSize > Data.Length) ||
                    (Data[Offset] != PackageMagic[0]) || (Data[Offset + 1] != PackageMagic[1]) ||
                    (Data[Offset + 2] != PackageMagic[2]) || (Data[Offset + 3] != PackageMagic[3]))
                    return null;

                var EntryCount = (int)ReadU32(Data, (int)Offset + 0x10);
                if ((EntryCount < 0) || (EntryCount > 4096))
                    return null;
                if (Offset + PackageHeaderSize + (long)EntryCount * EntrySize > Offset + Size)
                    return null;

                var Files = new List<File>();
                for (var K = 0; K < EntryCount; K++)
                {
                    var Position = (int)(Offset + PackageHeaderSize + K * EntrySize);
                    var Name = ReadAscii(Data, Position, 256);
                    var DataOffset = (long)ReadU64(Data, Position + 0x100);
                    var DataSize = (long)ReadU64(Data, Position + 0x108);
                    var Crc = ReadU32(Data, Position + 0x110);

                    if ((DataOffset < 0) || (DataSize < 0) ||
                        (Offset + DataOffset + DataSize > Data.Length))
                        continue;

                    Files.Add(new File
                    {
                        Name = Name,
                        Offset = Offset + DataOffset,
                        Size = DataSize,
                        Crc = Crc
                    });
                }

                Packages.Add(new Package
                {
                    Offset = Offset,
                    Size = Size,
                    Name = ReadAscii(Data, (int)Offset + 0x220, 256),
                    Version = ReadAscii(Data, (int)Offset + 0x020, 256),
                    Manufacturer = ReadAscii(Data, (int)Offset + 0x120, 256),
                    Files = Files.ToArray()
                });
            }

            return new BdlImage(
                ReadAscii(Data, 0x04, 8),
                ReadAscii(Data, 0x20, 256),
                ReadAscii(Data, 0x120, 256),
                ReadAscii(Data, 0x220, 256),
                ReadAscii(Data, 0x329, 256),
                ReadAscii(Data, 0x429, 1280),
                Packages.ToArray());
        }

        private static string ReadAscii(byte[] Data, int Offset, int Length)
        {
            var End = Offset;
            var Limit = Math.Min(Data.Length, Offset + Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset).Trim();
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ulong ReadU64(byte[] Data, int Offset) =>
            (ulong)ReadU32(Data, Offset) | ((ulong)ReadU32(Data, Offset + 4) << 32);
    }
}
