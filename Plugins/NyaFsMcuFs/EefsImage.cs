using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// NASA EEFS (EEPROM File System), also maintained by feilipu/avr_eefs.
    /// Flat filesystem, max 32 files:
    ///
    ///   0x000  FAT header (24 B): CRC, magic 0xEEF51234, version,
    ///          free offset, free size, file count
    ///   0x018  FAT entries (32 * 8 B): file header offset, slot size
    ///   0x118  file headers (64 B): CRC, in-use, attributes, size,
    ///          modified/created date, name[40]
    ///          followed by file data and spare bytes
    ///
    /// CRC is CRC-16/ARC, stored in a uint32. The image CRC covers bytes 4..end;
    /// a file CRC covers its header (with CRC zeroed) plus the data bytes.
    /// Read-only/read-write support both little- and big-endian images.
    /// </summary>
    public sealed class EefsImage
    {
        public const uint Magic = 0xEEF51234;
        public const int FatSize = 280;
        public const int FileHeaderSize = 64;
        public const int MaxFiles = 32;
        public const int MaxNameLength = 40;
        public const long MaxSize = 16L * 1024 * 1024;

        public sealed class FileEntry
        {
            public string Name;
            public byte[] Content;
            public uint Attributes;
            public uint FileSize;
            public int Modified;
            public int Created;
            public uint Crc;
            public bool CrcOk;
            public int HeaderOffset;
            public uint MaxSize;
        }

        public readonly byte[] Data;
        public readonly bool BigEndian;
        public readonly uint Version;
        public readonly uint FreeOffset;
        public readonly uint FreeSize;
        public readonly uint Count;
        public readonly uint ImageCrc;
        public readonly bool ImageCrcOk;
        public readonly FileEntry[] Files;
        public readonly bool Complete;

        private EefsImage(byte[] Data, bool BigEndian, uint Version, uint FreeOffset, uint FreeSize,
            uint Count, uint ImageCrc, bool ImageCrcOk, FileEntry[] Files, bool Complete)
        {
            this.Data = Data;
            this.BigEndian = BigEndian;
            this.Version = Version;
            this.FreeOffset = FreeOffset;
            this.FreeSize = FreeSize;
            this.Count = Count;
            this.ImageCrc = ImageCrc;
            this.ImageCrcOk = ImageCrcOk;
            this.Files = Files;
            this.Complete = Complete;
        }

        public long TotalSize => Data.Length;

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static EefsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < FatSize + FileHeaderSize) || (Data.Length > MaxSize))
                return null;

            bool BigEndian;
            if (ReadU32(Data, 4, false) == Magic)
                BigEndian = false;
            else if (ReadU32(Data, 4, true) == Magic)
                BigEndian = true;
            else
                return null;

            var Version = ReadU32(Data, 8, BigEndian);
            if (Version != 1)
                return null;

            var FreeOffset = ReadU32(Data, 12, BigEndian);
            var FreeSize = ReadU32(Data, 16, BigEndian);
            var Count = ReadU32(Data, 20, BigEndian);
            if ((Count > MaxFiles) || (FreeOffset > Data.Length) || (FreeSize > Data.Length))
                return null;
            if ((FreeOffset + FreeSize) > Data.Length)
                return null;

            var ImageCrc = ReadU32(Data, 0, BigEndian);
            var ImageCrcOk = Crc16Arc(Data, 4, Data.Length - 4) == (ushort)ImageCrc;

            var Files = new List<FileEntry>();
            var Complete = ImageCrcOk;

            for (var I = 0; I < Count; I++)
            {
                var EntryOffset = 24 + (I * 8);
                var HeaderOffset = ReadU32(Data, EntryOffset, BigEndian);
                var MaxSize = ReadU32(Data, EntryOffset + 4, BigEndian);

                if ((HeaderOffset < FatSize) || (HeaderOffset + FileHeaderSize > Data.Length))
                {
                    Complete = false;
                    continue;
                }
                if (MaxSize > (Data.Length - HeaderOffset - FileHeaderSize))
                {
                    Complete = false;
                    MaxSize = (uint)(Data.Length - HeaderOffset - FileHeaderSize);
                }

                var Crc = ReadU32(Data, (int)HeaderOffset, BigEndian);
                var InUse = ReadU32(Data, (int)HeaderOffset + 4, BigEndian);
                var Attributes = ReadU32(Data, (int)HeaderOffset + 8, BigEndian);
                var FileSize = ReadU32(Data, (int)HeaderOffset + 12, BigEndian);
                var Modified = (int)ReadU32(Data, (int)HeaderOffset + 16, BigEndian);
                var Created = (int)ReadU32(Data, (int)HeaderOffset + 20, BigEndian);
                var Name = ReadName(Data, (int)HeaderOffset + 24, MaxNameLength);

                if ((InUse == 0) || (Name == null))
                    continue;
                if (FileSize > MaxSize)
                {
                    Complete = false;
                    continue;
                }

                var Content = new byte[FileSize];
                Buffer.BlockCopy(Data, (int)HeaderOffset + FileHeaderSize, Content, 0, (int)FileSize);

                bool CrcOk;
                if (Crc == 0)
                {
                    // geneepromfs intentionally leaves file CRCs zero.
                    CrcOk = true;
                }
                else
                {
                    var Header = new byte[FileHeaderSize];
                    Buffer.BlockCopy(Data, (int)HeaderOffset, Header, 0, FileHeaderSize);
                    for (var J = 0; J < 4; J++)
                        Header[J] = 0;
                    var Calc = Crc16Arc(Header, 0, Header.Length);
                    Calc = Crc16Arc(Content, 0, Content.Length, Calc);
                    CrcOk = Calc == (ushort)Crc;
                }

                Files.Add(new FileEntry
                {
                    Name = Name,
                    Content = Content,
                    Attributes = Attributes,
                    FileSize = FileSize,
                    Modified = Modified,
                    Created = Created,
                    Crc = Crc,
                    CrcOk = CrcOk,
                    HeaderOffset = (int)HeaderOffset,
                    MaxSize = MaxSize
                });
            }

            return new EefsImage(Data, BigEndian, Version, FreeOffset, FreeSize, Count, ImageCrc,
                ImageCrcOk, Files.ToArray(), Complete);
        }

        public static ushort Crc16Arc(byte[] Data, int Offset, int Length, ushort Crc = 0)
        {
            for (var I = 0; I < Length; I++)
            {
                Crc ^= Data[Offset + I];
                for (var Bit = 0; Bit < 8; Bit++)
                    Crc = ((Crc & 1) != 0) ? (ushort)((Crc >> 1) ^ 0xA001) : (ushort)(Crc >> 1);
            }
            return Crc;
        }

        private static string ReadName(byte[] Data, int Offset, int MaxLength)
        {
            var End = Offset;
            var Limit = Math.Min(Data.Length, Offset + MaxLength);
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

        public static uint ReadU32(byte[] Data, int Offset, bool BigEndian)
        {
            if (BigEndian)
                return ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
                    ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];

            return (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
        }

        public static void WriteU32(byte[] Data, int Offset, uint Value, bool BigEndian)
        {
            if (BigEndian)
            {
                Data[Offset] = (byte)(Value >> 24);
                Data[Offset + 1] = (byte)(Value >> 16);
                Data[Offset + 2] = (byte)(Value >> 8);
                Data[Offset + 3] = (byte)Value;
            }
            else
            {
                Data[Offset] = (byte)Value;
                Data[Offset + 1] = (byte)(Value >> 8);
                Data[Offset + 2] = (byte)(Value >> 16);
                Data[Offset + 3] = (byte)(Value >> 24);
            }
        }
    }
}
