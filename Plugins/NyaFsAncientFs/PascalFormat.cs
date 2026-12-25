using System;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Shared Apple Pascal (UCSD p-System) volume layout helpers: 512-byte
    /// blocks stored either in ProDOS order or in Apple DOS 3.3 sector order.
    /// </summary>
    internal static class PascalFormat
    {
        public const int BlockSize = 512;
        public const int SectorSize = 256;
        public const int SectorsPerTrack = 16;
        public const int BlocksPerTrack = 8;
        public const int DirectoryStartBlock = 2;
        public const int DirectoryBlockCount = 4;
        public const int DirectoryOffset = DirectoryStartBlock * BlockSize;
        public const int DirectoryBytes = DirectoryBlockCount * BlockSize;
        public const int EntrySize = 26;
        public const int MaxFiles = 77;
        public const int FirstDataBlock = 6;
        public const int MaxNameLength = 15;
        public const int MaxVolumeNameLength = 7;
        public const int MaxBlocks = 65535;

        public const int TypeBad = 1;
        public const int TypeCode = 2;
        public const int TypeText = 3;
        public const int TypeInfo = 4;
        public const int TypeData = 5;
        public const int TypeGraf = 6;
        public const int TypeFoto = 7;
        public const int TypeSecureDir = 8;

        // ProDOS logical sector index within a track -> DOS 3.3 logical sector.
        private static readonly int[] ProDosToDos =
        {
            0, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 15
        };

        public static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        public static void WriteU16(byte[] Data, int Offset, int Value)
        {
            Data[Offset] = (byte)(Value & 0xFF);
            Data[Offset + 1] = (byte)((Value >> 8) & 0xFF);
        }

        public static bool IsPrintable(byte[] Data, int Offset, int Length)
        {
            if ((Data == null) || (Offset < 0) || (Length <= 0) ||
                (Offset + Length > Data.Length))
                return false;
            for (int I = 0; I < Length; I++)
            {
                byte B = Data[Offset + I];
                if ((B < 0x20) || (B > 0x7E))
                    return false;
            }
            return true;
        }

        /// <summary>Reads one 512-byte logical block from an image in the given sector order.</summary>
        public static byte[] ReadBlock(byte[] Data, bool ProDosOrder, int Block)
        {
            if ((Data == null) || (Block < 0) ||
                (((long)Block + 1) * BlockSize > Data.Length))
                return null;

            var Result = new byte[BlockSize];
            if (ProDosOrder)
            {
                Array.Copy(Data, Block * BlockSize, Result, 0, BlockSize);
                return Result;
            }

            int Track = Block / BlocksPerTrack;
            int Slot = Block % BlocksPerTrack;
            int Sector0 = Slot * 2;

            long Offset0 = ((long)(Track * SectorsPerTrack + ProDosToDos[Sector0])) * SectorSize;
            long Offset1 = ((long)(Track * SectorsPerTrack + ProDosToDos[Sector0 + 1])) * SectorSize;
            if ((Offset0 + SectorSize > Data.Length) || (Offset1 + SectorSize > Data.Length))
                return null;

            Array.Copy(Data, (int)Offset0, Result, 0, SectorSize);
            Array.Copy(Data, (int)Offset1, Result, SectorSize, SectorSize);
            return Result;
        }

        /// <summary>Writes one 512-byte logical block into an image in the given sector order.</summary>
        public static void WriteBlock(byte[] Image, bool ProDosOrder, int Block, byte[] Source)
        {
            if ((Image == null) || (Source == null) || (Source.Length < BlockSize) || (Block < 0))
                throw new ArgumentException("Invalid Apple Pascal block write");

            if (ProDosOrder)
            {
                long Offset = (long)Block * BlockSize;
                if (Offset + BlockSize > Image.Length)
                    throw new ArgumentException("Apple Pascal block is outside the image");
                Array.Copy(Source, 0, Image, (int)Offset, BlockSize);
                return;
            }

            int Track = Block / BlocksPerTrack;
            int Slot = Block % BlocksPerTrack;
            int Sector0 = Slot * 2;

            long Offset0 = ((long)(Track * SectorsPerTrack + ProDosToDos[Sector0])) * SectorSize;
            long Offset1 = ((long)(Track * SectorsPerTrack + ProDosToDos[Sector0 + 1])) * SectorSize;
            if ((Offset0 + SectorSize > Image.Length) || (Offset1 + SectorSize > Image.Length))
                throw new ArgumentException("Apple Pascal block is outside the image");

            Array.Copy(Source, 0, Image, (int)Offset0, SectorSize);
            Array.Copy(Source, SectorSize, Image, (int)Offset1, SectorSize);
        }

        /// <summary>
        /// Decodes a packed Apple Pascal date (year 7 bits, day 5 bits, month 4 bits).
        /// Years 0-39 map to 2000-2039, 40-99 to 1940-1999 and 100-127 to 2000-2027.
        /// A zero month or an invalid day yields DateTime.MinValue.
        /// </summary>
        public static DateTime DecodeTimestamp(ushort Raw)
        {
            int Month = Raw & 0x0F;
            if ((Month < 1) || (Month > 12))
                return DateTime.MinValue;

            int Day = (Raw >> 4) & 0x1F;
            int Year = (Raw >> 9) & 0x7F;
            int FullYear = (Year < 40) ? (2000 + Year) : (1900 + Year);
            if ((Day < 1) || (Day > DateTime.DaysInMonth(FullYear, Month)))
                return DateTime.MinValue;

            return new DateTime(FullYear, Month, Day);
        }

        /// <summary>
        /// Encodes a date as Apple Pascal's 16-bit year/day/month value.
        /// Dates outside 1940-2039 cannot be represented and become zero.
        /// </summary>
        public static ushort EncodeTimestamp(DateTime Value)
        {
            if (Value == DateTime.MinValue)
                return 0;

            int YearField;
            if ((Value.Year >= 2000) && (Value.Year <= 2039))
                YearField = Value.Year - 2000;
            else if ((Value.Year >= 1940) && (Value.Year <= 1999))
                YearField = Value.Year - 1900;
            else
                return 0;

            if ((Value.Month < 1) || (Value.Month > 12) ||
                (Value.Day < 1) || (Value.Day > 31))
                return 0;

            return (ushort)(((YearField & 0x7F) << 9) |
                            ((Value.Day & 0x1F) << 4) |
                            (Value.Month & 0x0F));
        }

        public static bool IsValidName(string Name, int MaxLength)
        {
            if (String.IsNullOrEmpty(Name) || (Name.Length > MaxLength))
                return false;
            foreach (char C in Name)
            {
                if ((C < 0x20) || (C > 0x7E) || (C == '/') || (C == '\\'))
                    return false;
            }
            return true;
        }
    }
}
