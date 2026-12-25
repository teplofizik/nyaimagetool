using System;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Shared Apple SOS / ProDOS filesystem helpers: 512-byte blocks in either
    /// ProDOS/SOS block order or Apple DOS 3.3 sector order, plus SOS/ProDOS
    /// directory entry constants and date/time encoding.
    /// </summary>
    internal static class SosFormat
    {
        public const int BlockSize = 512;
        public const int SectorSize = 256;
        public const int SectorsPerTrack = 16;
        public const int BlocksPerTrack = 8;
        public const int EntryLength = 39;
        public const int MaxNameLength = 15;
        public const int MaxBlocks = 65535;
        public const int MaxFileSize = 0xFFFFFF;
        public const int DirectoryHeaderEntry = 39;

        public const int VolumeDirectoryBlock = 2;
        public const int BitmapBlock = 6;

        public const int StorageDeleted = 0x00;
        public const int StorageSeedling = 0x01;
        public const int StorageSapling = 0x02;
        public const int StorageTree = 0x03;
        public const int StoragePascalArea = 0x04;
        public const int StorageExtended = 0x05;
        public const int StorageDirectory = 0x0D;
        public const int StorageDirectoryHeader = 0x0E;
        public const int StorageVolumeHeader = 0x0F;

        public const int FileTypeDirectory = 0x0F;

        // ProDOS logical sector index within a track -> DOS 3.3 logical sector.
        private static readonly int[] ProDosToDos =
        {
            0, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 15
        };

        public static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        public static uint ReadU24(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16));

        public static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                   (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        public static void WriteU16(byte[] Data, int Offset, int Value)
        {
            Data[Offset] = (byte)(Value & 0xFF);
            Data[Offset + 1] = (byte)((Value >> 8) & 0xFF);
        }

        public static void WriteU24(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value & 0xFF);
            Data[Offset + 1] = (byte)((Value >> 8) & 0xFF);
            Data[Offset + 2] = (byte)((Value >> 16) & 0xFF);
        }

        public static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value & 0xFF);
            Data[Offset + 1] = (byte)((Value >> 8) & 0xFF);
            Data[Offset + 2] = (byte)((Value >> 16) & 0xFF);
            Data[Offset + 3] = (byte)((Value >> 24) & 0xFF);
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

        public static byte[] ReadBlock(byte[] Data, bool ProDosOrder, int Block)
        {
            var Result = new byte[BlockSize];
            return CopyBlock(Data, ProDosOrder, Block, Result, 0, BlockSize) ? Result : null;
        }

        public static bool CopyBlock(byte[] Data, bool ProDosOrder, int Block,
            byte[] Destination, int DestinationOffset, int Count)
        {
            if ((Data == null) || (Destination == null) || (Block < 0) ||
                (Count <= 0) || (Count > BlockSize) ||
                (DestinationOffset < 0) ||
                (DestinationOffset + Count > Destination.Length))
                return false;

            if (ProDosOrder)
            {
                long Offset = (long)Block * BlockSize;
                if (Offset + Count > Data.Length)
                    return false;
                Array.Copy(Data, (int)Offset, Destination, DestinationOffset, Count);
                return true;
            }

            if ((Data.Length % (SectorsPerTrack * SectorSize)) != 0)
                return false;

            int Track = Block / BlocksPerTrack;
            int Slot = Block % BlocksPerTrack;
            int Sector0 = Slot * 2;

            long Offset0 = ((long)(Track * SectorsPerTrack + ProDosToDos[Sector0])) * SectorSize;
            long Offset1 = ((long)(Track * SectorsPerTrack + ProDosToDos[Sector0 + 1])) * SectorSize;
            if ((Offset0 + SectorSize > Data.Length) || (Offset1 + SectorSize > Data.Length))
                return false;

            int First = Math.Min(Count, SectorSize);
            Array.Copy(Data, (int)Offset0, Destination, DestinationOffset, First);
            if (Count > SectorSize)
                Array.Copy(Data, (int)Offset1, Destination, DestinationOffset + SectorSize,
                    Count - SectorSize);
            return true;
        }

        public static void WriteBlock(byte[] Image, bool ProDosOrder, int Block, byte[] Source)
        {
            if ((Image == null) || (Source == null) || (Source.Length < BlockSize) || (Block < 0))
                throw new ArgumentException("Invalid SOS/ProDOS block write");

            if (ProDosOrder)
            {
                long Offset = (long)Block * BlockSize;
                if (Offset + BlockSize > Image.Length)
                    throw new ArgumentException("SOS/ProDOS block is outside the image");
                Array.Copy(Source, 0, Image, (int)Offset, BlockSize);
                return;
            }

            int Track = Block / BlocksPerTrack;
            int Slot = Block % BlocksPerTrack;
            int Sector0 = Slot * 2;
            long Offset0 = ((long)(Track * SectorsPerTrack + ProDosToDos[Sector0])) * SectorSize;
            long Offset1 = ((long)(Track * SectorsPerTrack + ProDosToDos[Sector0 + 1])) * SectorSize;
            if ((Offset0 + SectorSize > Image.Length) || (Offset1 + SectorSize > Image.Length))
                throw new ArgumentException("SOS/ProDOS block is outside the image");

            Array.Copy(Source, 0, Image, (int)Offset0, SectorSize);
            Array.Copy(Source, SectorSize, Image, (int)Offset1, SectorSize);
        }

        /// <summary>
        /// Decodes a ProDOS/SOS date/time (low 16 bits: YYYYYYY MMMM DDDDD,
        /// high 16 bits: hour<<8 | minute). Year fields 0-39 are 2000-2039,
        /// 40-99 are 1940-1999 and 100-127 are 2000-2027. Zero or invalid dates
        /// return DateTime.MinValue.
        /// </summary>
        public static DateTime DecodeTimestamp(uint Raw)
        {
            if (Raw == 0)
                return DateTime.MinValue;

            ushort Ymd = (ushort)(Raw & 0xFFFF);
            ushort Hm = (ushort)(Raw >> 16);
            int YearField = (Ymd >> 9) & 0x7F;
            int Month = (Ymd >> 5) & 0x0F;
            int Day = Ymd & 0x1F;
            int Hour = (Hm >> 8) & 0xFF;
            int Minute = Hm & 0xFF;

            if ((Month < 1) || (Month > 12) || (Day < 1) || (Hour > 23) || (Minute > 59))
                return DateTime.MinValue;

            int FullYear = (YearField < 40) ? (2000 + YearField) : (1900 + YearField);
            if (Day > DateTime.DaysInMonth(FullYear, Month))
                return DateTime.MinValue;

            return new DateTime(FullYear, Month, Day, Hour, Minute, 0, DateTimeKind.Unspecified);
        }

        /// <summary>
        /// Encodes a date/time into SOS/ProDOS format. Years outside 1940-2039
        /// (or DateTime.MinValue) become zero. Seconds are not stored.
        /// </summary>
        public static uint EncodeTimestamp(DateTime Value)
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
                (Value.Day < 1) || (Value.Day > 31) ||
                (Value.Hour < 0) || (Value.Hour > 23) ||
                (Value.Minute < 0) || (Value.Minute > 59))
                return 0;

            uint Ymd = (uint)(((YearField & 0x7F) << 9) |
                              ((Value.Month & 0x0F) << 5) |
                              (Value.Day & 0x1F));
            uint Hm = (uint)(((Value.Hour & 0xFF) << 8) | (Value.Minute & 0xFF));
            return (Hm << 16) | Ymd;
        }

        /// <summary>Valid SOS/ProDOS filename: 1..15 of A-Z, 0-9 and '.', starting with a letter.</summary>
        public static bool IsValidName(string Name)
        {
            if (String.IsNullOrEmpty(Name) || (Name.Length > MaxNameLength))
                return false;
            if ((Name[0] < 'A') || (Name[0] > 'Z'))
                return false;
            foreach (char C in Name)
            {
                bool Ok = ((C >= 'A') && (C <= 'Z')) ||
                          ((C >= '0') && (C <= '9')) ||
                          (C == '.');
                if (!Ok)
                    return false;
            }
            return true;
        }

        public static string NormalizeName(string Name)
        {
            if (Name == null)
                return null;
            Name = Name.Trim().ToUpperInvariant();
            return IsValidName(Name) ? Name : null;
        }
    }
}
