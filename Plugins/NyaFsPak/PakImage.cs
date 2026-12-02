using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsPak
{
    /// <summary>
    /// Reolink / Swann `.pak` firmware container.
    ///
    /// Little-endian; two header revisions (32- and 64-bit offsets):
    ///   32-bit: u32 magic 0x32725913, u32 crc32, u32 type
    ///   64-bit: u64 magic 0x32725913, u64 crc32, u64 type
    /// then section_count records:
    ///   32-bit: char name[32], char version[24], u32 start, u32 len   (64 bytes)
    ///   64-bit: char name[32], char version[24], u64 start, u64 len   (72 bytes)
    /// then section_count MTD parts:
    ///   char name[32], u32 a, char mtd[32], u32 start, u32 len        (76 bytes)
    ///
    /// The firmware data starts immediately after the header, so
    /// `header_size = header_header + count * (section_size + 76)` and the first
    /// section's `start` equals that header size. This gives the section count
    /// without guessing: `count = (start0 - header_header) / (section_size + 76)`.
    ///
    /// CRC32 (reflected, poly 0xEDB88320): the stored value is
    /// `crc32(crc32(crc32(0xFFFFFFFF, data[header..end]), "\2\0\0\0"), sections) ^ 0xFFFFFFFF`.
    ///
    /// Unused sections/parts carry `0xFFFFFFFF` in the MTD offsets and a zero
    /// length. Reference: `pakler` 0.2.0 (MIT), `reolinkfw` 2.0.0.
    /// </summary>
    public sealed class PakImage
    {
        public const uint Magic = 0x32725913;
        public const int HeaderHeader32 = 12;
        public const int HeaderHeader64 = 24;
        public const int SectionSize32 = 64;
        public const int SectionSize64 = 72;
        public const int MtdPartSize = 76;
        public const int MaxSections = 64;
        public const long MaxSize = 4L * 1024 * 1024 * 1024;
        public const uint EmptyOffset = 0xFFFFFFFF;

        public sealed class Section
        {
            public string Name;
            public string Version;
            public long Offset;
            public long Length;
        }

        public sealed class MtdPart
        {
            public string Name;
            public string Device;
            public uint A;
            public long Offset;
            public long Length;
        }

        public readonly bool Is64;
        public readonly uint Type;
        public readonly uint Crc;
        public readonly long HeaderSize;
        public readonly long Length;
        public readonly Section[] Sections;
        public readonly MtdPart[] Parts;
        public readonly bool CrcChecked;
        public readonly bool CrcValid;

        private PakImage(bool Is64, uint Type, uint Crc, long HeaderSize, long Length,
            Section[] Sections, MtdPart[] Parts, bool CrcChecked, bool CrcValid)
        {
            this.Is64 = Is64;
            this.Type = Type;
            this.Crc = Crc;
            this.HeaderSize = HeaderSize;
            this.Length = Length;
            this.Sections = Sections;
            this.Parts = Parts;
            this.CrcChecked = CrcChecked;
            this.CrcValid = CrcValid;
        }

        public int SectionSize => Is64 ? SectionSize64 : SectionSize32;

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        /// <summary>
        /// Parse the header. <paramref name="Data"/> may be just the header prefix;
        /// <paramref name="TotalLength"/> supplies the real file length (otherwise
        /// Data.Length). The CRC is only verified when the whole image is available.
        /// </summary>
        public static PakImage TryParse(byte[] Data, long TotalLength = -1)
        {
            if (TotalLength < 0)
                TotalLength = (Data == null) ? 0 : Data.Length;

            if ((Data == null) || (TotalLength < HeaderHeader32 + SectionSize32) || (TotalLength > MaxSize))
                return null;
            if (Data.Length < HeaderHeader32)
                return null;

            if (ReadU32(Data, 0) != Magic)
                return null;

            // 64-bit images store each of magic/crc/type as an u64, so the upper
            // halves (bytes 4-7, 12-15, 20-23) are zero. The 32-bit magic has a
            // non-zero CRC right at offset 4.
            var Is64 = (Data.Length >= HeaderHeader64) &&
                (ReadU32(Data, 4) == 0) && (ReadU32(Data, 12) == 0) && (ReadU32(Data, 20) == 0);
            var HeaderHeader = Is64 ? HeaderHeader64 : HeaderHeader32;
            var SectionSize = Is64 ? SectionSize64 : SectionSize32;

            if (Data.Length < HeaderHeader + SectionSize)
                return null;

            var Type = Is64 ? ReadU32(Data, 16) : ReadU32(Data, 8);
            var Crc = Is64 ? ReadU32(Data, 8) : ReadU32(Data, 4);

            var (FirstName, _, FirstStart, _) = ReadSection(Data, HeaderHeader, Is64);
            if (FirstStart < HeaderHeader + SectionSize)
                return null;

            var Stride = SectionSize + MtdPartSize;
            var Delta = FirstStart - HeaderHeader;
            if ((Delta % Stride) != 0)
                return null;

            var Count = (int)(Delta / Stride);
            if ((Count <= 0) || (Count > MaxSections))
                return null;

            var HeaderSize = HeaderHeader + Count * Stride;
            if (HeaderSize > Data.Length)
                return null;

            if (!IsPrintable(FirstName) || (FirstName.Length == 0))
                return null;

            var Sections = new List<Section>();
            long PreviousEnd = HeaderSize;

            for (var I = 0; I < Count; I++)
            {
                var (Name, Version, Offset, SectionLength) = ReadSection(Data, HeaderHeader + I * SectionSize, Is64);

                if (!IsPrintable(Name) || !IsPrintable(Version))
                    return null;
                if ((Offset < HeaderSize) || (SectionLength < 0) || (Offset + SectionLength > TotalLength))
                    return null;
                if ((SectionLength > 0) && (Offset < PreviousEnd))
                    return null;
                if (SectionLength > 0)
                    PreviousEnd = Offset + SectionLength;

                Sections.Add(new Section { Name = Name, Version = Version, Offset = Offset, Length = SectionLength });
            }

            var Parts = new List<MtdPart>();
            var PartBase = HeaderHeader + Count * SectionSize;

            for (var I = 0; I < Count; I++)
            {
                var Base = PartBase + I * MtdPartSize;
                var Name = ReadString(Data, Base, 32);
                var A = ReadU32(Data, Base + 32);
                var Device = ReadString(Data, Base + 36, 32);
                var Offset = ReadU32(Data, Base + 68);
                var PartLength = ReadU32(Data, Base + 72);

                if (!IsPrintable(Name) || !IsPrintable(Device))
                    return null;

                Parts.Add(new MtdPart { Name = Name, Device = Device, A = A, Offset = Offset, Length = PartLength });
            }

            var CrcChecked = (TotalLength <= Data.Length) && (Data.Length == TotalLength);
            var CrcValid = CrcChecked && (ComputeCrc(Data, HeaderSize, HeaderHeader, Count * SectionSize) == Crc);

            return new PakImage(Is64, Type, Crc, HeaderSize, TotalLength,
                Sections.ToArray(), Parts.ToArray(), CrcChecked, CrcValid);
        }

        /// <summary>CRC over the payload, then the 4-byte type marker, then the section table.</summary>
        public static uint ComputeCrc(byte[] Data, long HeaderSize, int SectionBase, int SectionBytes)
        {
            var Crc = 0xFFFFFFFFu;
            for (var I = (int)HeaderSize; I < Data.Length; I++)
                Crc = Crc32(Crc, Data[I]);

            Crc = Crc32(Crc, 0x02);
            Crc = Crc32(Crc, 0x00);
            Crc = Crc32(Crc, 0x00);
            Crc = Crc32(Crc, 0x00);

            for (var I = SectionBase; I < SectionBase + SectionBytes; I++)
                Crc = Crc32(Crc, Data[I]);

            return Crc ^ 0xFFFFFFFFu;
        }

        private static uint[] CrcTable;

        private static uint Crc32(uint Crc, byte Value)
        {
            if (CrcTable == null)
            {
                var Table = new uint[256];
                for (uint I = 0; I < 256; I++)
                {
                    var C = I;
                    for (var Bit = 0; Bit < 8; Bit++)
                        C = ((C & 1) != 0) ? (0xEDB88320u ^ (C >> 1)) : (C >> 1);
                    Table[I] = C;
                }
                CrcTable = Table;
            }

            return CrcTable[(Crc ^ Value) & 0xFF] ^ (Crc >> 8);
        }

        private static (string Name, string Version, long Offset, long Length) ReadSection(byte[] Data, int Base, bool Is64)
        {
            var Name = ReadString(Data, Base, 32);
            var Version = ReadString(Data, Base + 32, 24);

            long Offset, Length;
            if (Is64)
            {
                Offset = (long)ReadU64(Data, Base + 56);
                Length = (long)ReadU64(Data, Base + 64);
            }
            else
            {
                Offset = ReadU32(Data, Base + 56);
                Length = ReadU32(Data, Base + 60);
            }

            return (Name, Version, Offset, Length);
        }

        private static string ReadString(byte[] Data, int Offset, int Length)
        {
            var End = Offset;
            var Limit = Math.Min(Data.Length, Offset + Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static bool IsPrintable(string Value)
        {
            foreach (var Symbol in Value)
                if ((Symbol < 0x20) || (Symbol > 0x7E))
                    return false;
            return true;
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ulong ReadU64(byte[] Data, int Offset) =>
            (ulong)ReadU32(Data, Offset) | ((ulong)ReadU32(Data, Offset + 4) << 32);
    }
}
