using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// Spreadtrum/Unisoc "PAC" firmware package (Android download mode).
    ///
    /// Little-endian header, 0x84C bytes:
    ///   0x000  UCS2[24]  packer version ("BP_R1.0.0")
    ///   0x030  u32       total file size
    ///   0x034  UCS2[256] product name
    ///   0x234  UCS2[256] firmware version
    ///   0x434  u32       entry count
    ///   0x438  u32       entry table offset (0x84C)
    ///   0x844  u32       0xFFFAFFFA signature (bytes FA FF FA FF)
    ///   0x848  u16,u16   CRC16 pair
    ///
    /// Entry header (0xA14 bytes):
    ///   0x000  u32       entry header size
    ///   0x004  UCS2[256] file id ("FDL", "BootImg", ...)
    ///   0x204  UCS2[256] file name ("boot.img")
    ///   0x404  UCS2[256] file version
    ///   0x604  u32       data size
    ///   0x608  u32       flags
    ///   0x60C  u32       check flag
    ///   0x610  u32       data offset (absolute in the PAC)
    ///   0x614  u32       can-omit flag
    ///   0x618  u32       address count
    ///   0x61C  u32[5]    load addresses
    /// </summary>
    public sealed class PacImage
    {
        public const int HeaderSize = 0x84C;
        public const int MagicOffset = 0x844;
        public const uint Magic = 0xFFFAFFFA; // bytes FA FF FA FF
        public const int EntrySize = 0xA14;

        public sealed class Entry
        {
            public string Id;
            public string Name;
            public string Version;
            public uint Size;
            public uint Flags;
            public uint CheckFlag;
            public uint Offset;
            public uint CanOmit;
            public uint AddressCount;
            public uint[] Addresses = Array.Empty<uint>();

            public bool HasData(long RawLength) =>
                (Size > 0) && ((long)Offset + Size <= RawLength);
        }

        public readonly bool Correct;
        public readonly string PackerVersion;
        public readonly string Product;
        public readonly string FirmwareVersion;
        public readonly long DeclaredSize;
        public readonly uint FileCount;
        public readonly int TableOffset;
        public readonly bool Truncated;
        public readonly Entry[] Files;

        private PacImage(string PackerVersion, string Product, string FirmwareVersion,
            long DeclaredSize, uint FileCount, int TableOffset, bool Truncated, Entry[] Files)
        {
            this.PackerVersion = PackerVersion;
            this.Product = Product;
            this.FirmwareVersion = FirmwareVersion;
            this.DeclaredSize = DeclaredSize;
            this.FileCount = FileCount;
            this.TableOffset = TableOffset;
            this.Truncated = Truncated;
            this.Files = Files;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static PacImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + 4))
                return null;
            if (ReadU32(Data, MagicOffset) != Magic)
                return null;

            var DeclaredSize = ReadU32(Data, 0x30);
            var FileCount = ReadU32(Data, 0x434);
            var TableOffset = ReadU32(Data, 0x438);

            if ((FileCount == 0) || (FileCount > 256))
                return null;
            if ((TableOffset < HeaderSize) || (TableOffset >= Data.Length))
                return null;

            var Files = new List<Entry>();
            long Position = TableOffset;

            for (var I = 0; I < FileCount; I++)
            {
                if ((Position + 0x620 > Data.Length))
                    return null;

                var EntryHeaderSize = ReadU32(Data, (int)Position);
                if ((EntryHeaderSize < 0x620) || (EntryHeaderSize > 0x4000))
                    return null;
                if ((Position + EntryHeaderSize > Data.Length))
                    return null;

                var Base = (int)Position;
                var Entry = new Entry
                {
                    Id = ReadUcs2(Data, Base + 4, 256),
                    Name = ReadUcs2(Data, Base + 0x204, 256),
                    Version = ReadUcs2(Data, Base + 0x404, 256),
                    Size = ReadU32(Data, Base + 0x604),
                    Flags = ReadU32(Data, Base + 0x608),
                    CheckFlag = ReadU32(Data, Base + 0x60C),
                    Offset = ReadU32(Data, Base + 0x610),
                    CanOmit = ReadU32(Data, Base + 0x614),
                    AddressCount = ReadU32(Data, Base + 0x618)
                };

                if (Entry.AddressCount > 5)
                    Entry.AddressCount = 5;

                var Addresses = new uint[Entry.AddressCount];
                for (var K = 0; K < Entry.AddressCount; K++)
                    Addresses[K] = ReadU32(Data, Base + 0x61C + K * 4);
                Entry.Addresses = Addresses;

                Files.Add(Entry);
                Position += EntryHeaderSize;
            }

            if (Files.Count == 0)
                return null;

            // At least one entry must carry a printable id or name.
            var Named = false;
            foreach (var Entry in Files)
            {
                if (IsPrintable(Entry.Id) || IsPrintable(Entry.Name))
                {
                    Named = true;
                    break;
                }
            }
            if (!Named)
                return null;

            return new PacImage(
                ReadUcs2(Data, 0, 24),
                ReadUcs2(Data, 0x34, 256),
                ReadUcs2(Data, 0x234, 256),
                DeclaredSize, FileCount, (int)TableOffset,
                DeclaredSize > Data.Length, Files.ToArray());
        }

        private static string ReadUcs2(byte[] Data, int Offset, int MaxChars)
        {
            var Builder = new StringBuilder(MaxChars);
            for (var I = 0; I < MaxChars; I++)
            {
                var Position = Offset + I * 2;
                if (Position + 1 >= Data.Length)
                    break;
                var Value = (char)(Data[Position] | (Data[Position + 1] << 8));
                if (Value == 0)
                    break;
                Builder.Append(Value);
            }
            return Builder.ToString();
        }

        private static bool IsPrintable(string Value)
        {
            if (String.IsNullOrEmpty(Value))
                return false;
            foreach (var Symbol in Value)
                if ((Symbol < 0x20) || (Symbol > 0x7E))
                    return false;
            return true;
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
