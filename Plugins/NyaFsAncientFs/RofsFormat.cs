using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// On-disk structures and helpers for the Symbian OS / EPOC ROFS
    /// read-only filesystem (format version 0x200, plus legacy ROFL entry
    /// layout when the version is below 0x200).
    /// </summary>
    internal static class RofsFormat
    {
        public const int HeaderSize = 0x30;
        public const ushort ModernVersion = 0x200;
        public const int ModernEntryHeaderSize = 30;
        public const int LegacyEntryHeaderSize = 16;
        public const uint HiddenAddress = 0xFFFFFFFFu;
        public const int MaxNameLength = 255;
        public const int MaxDirDepth = 64;

        public const byte AttReadOnly = 0x01;
        public const byte AttHidden = 0x02;
        public const byte AttSystem = 0x04;
        public const byte AttDirectory = 0x10;

        public const uint ModeFile = 0x1A4;       // 0644
        public const uint ModeFileReadOnly = 0x124; // 0444
        public const uint ModeDir = 0x1ED;        // 0755
        public const uint ModeDirReadOnly = 0x16D;  // 0555

        public static ushort ReadU16(byte[] B, long O) =>
            (ushort)(B[O] | (B[O + 1] << 8));

        public static uint ReadU32(byte[] B, long O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        public static long ReadI64(byte[] B, long O)
        {
            ulong Lo = ReadU32(B, O);
            ulong Hi = ReadU32(B, O + 4);
            return (long)(Lo | (Hi << 32));
        }

        public static void WriteU16(byte[] B, long O, ushort V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
        }

        public static void WriteU32(byte[] B, long O, uint V)
        {
            B[O] = (byte)V;
            B[O + 1] = (byte)(V >> 8);
            B[O + 2] = (byte)(V >> 16);
            B[O + 3] = (byte)(V >> 24);
        }

        public static void WriteI64(byte[] B, long O, long V)
        {
            WriteU32(B, O, (uint)V);
            WriteU32(B, O + 4, (uint)((ulong)V >> 32));
        }

        public static int Align4(int V) => (V + 3) & ~3;

        public static bool IsSupportedMagic(string Magic) =>
            Magic == "ROFS" || Magic == "ROFL";

        /// <summary>Symbian filename comparison: ASCII A-Z folds to lowercase, code units compare numerically.</summary>
        public static int CompareFolded(string A, string B)
        {
            if (ReferenceEquals(A, B))
                return 0;
            if (A == null)
                return B == null ? 0 : -1;
            if (B == null)
                return 1;
            int N = Math.Min(A.Length, B.Length);
            for (int I = 0; I < N; I++)
            {
                char CA = A[I];
                char CB = B[I];
                if (CA >= 'A' && CA <= 'Z')
                    CA = (char)(CA + ('a' - 'A'));
                if (CB >= 'A' && CB <= 'Z')
                    CB = (char)(CB + ('a' - 'A'));
                if (CA != CB)
                    return CA - CB;
            }
            return A.Length - B.Length;
        }

        public static int CompareFoldedNames(string A, string B) => CompareFolded(A, B);

        private static bool IsLeapYear(int Year)
        {
            if (Year < 1600)
                return (Year & 3) == 0;
            return (Year & 3) == 0 && (Year % 100 != 0 || Year % 400 == 0);
        }

        private static long LeapYearsBefore(int Year)
        {
            // Number of leap years in [0, Year-1].
            if (Year <= 0)
                return 0;
            if (Year <= 1600)
                return (Year - 1) / 4 + 1; // includes year 0
            long Y = Year - 1;
            return 13 + Y / 4 - Y / 100 + Y / 400;
        }

        private static long DaysBeforeYear(int Year)
        {
            // Days from 0000-01-01 to Year-01-01 (nominal Symbian calendar).
            return (long)Year * 365 + LeapYearsBefore(Year);
        }

        private static int DaysInMonth(int Year, int Month)
        {
            switch (Month)
            {
                case 1: case 3: case 5: case 7: case 8: case 10: case 12: return 31;
                case 4: case 6: case 9: case 11: return 30;
                case 2: return IsLeapYear(Year) ? 29 : 28;
                default: return 0;
            }
        }

        /// <summary>Converts a UTC DateTime to Symbian TTime (microseconds since 0000-01-01).</summary>
        public static long ToSymbianTime(DateTime Time)
        {
            if (Time == DateTime.MinValue)
                return 0;
            DateTime U = Time.Kind == DateTimeKind.Local ? Time.ToUniversalTime() : Time;
            if (U.Year < 1)
                return 0;
            long Days = DaysBeforeYear(U.Year);
            for (int M = 1; M < U.Month; M++)
                Days += DaysInMonth(U.Year, M);
            Days += U.Day - 1;
            long Sec = ((Days * 24 + U.Hour) * 60 + U.Minute) * 60 + U.Second;
            long TicksInSecond = U.Ticks % TimeSpan.TicksPerSecond;
            return Sec * 1000000L + TicksInSecond / 10L;
        }

        /// <summary>Converts Symbian TTime microseconds to DateTime, or MinValue when not representable.</summary>
        public static DateTime FromSymbianTime(long Micros)
        {
            if (Micros <= 0)
                return DateTime.MinValue;
            const long UsPerDay = 86400L * 1000000L;
            long Days = Micros / UsPerDay;
            long Rem = Micros % UsPerDay;
            // Find year in [1, 9999].
            if (Days >= DaysBeforeYear(10000))
                return DateTime.MinValue;
            int Lo = 1, Hi = 9999;
            while (Lo < Hi)
            {
                int Mid = (Lo + Hi + 1) >> 1;
                if (DaysBeforeYear(Mid) <= Days)
                    Lo = Mid;
                else
                    Hi = Mid - 1;
            }
            long YearDays = Days - DaysBeforeYear(Lo);
            if (YearDays < 0)
                return DateTime.MinValue;
            int Month = 1;
            while (Month <= 12)
            {
                int DM = DaysInMonth(Lo, Month);
                if (YearDays < DM)
                    break;
                YearDays -= DM;
                Month++;
            }
            if (Month > 12)
                return DateTime.MinValue;
            int Day = (int)YearDays + 1;
            long SecOfDay = Rem / 1000000L;
            int Hour = (int)(SecOfDay / 3600);
            int Minute = (int)((SecOfDay % 3600) / 60);
            int Second = (int)(SecOfDay % 60);
            int Ms = (int)((Rem % 1000000L) / 1000L);
            try
            {
                return new DateTime(Lo, Month, Day, Hour, Minute, Second, Ms, DateTimeKind.Unspecified);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }
    }

    internal sealed class RofsHeader
    {
        public string Magic;
        public byte HeaderSize;
        public byte Reserved;
        public ushort FormatVersion;
        public uint DirTreeOffset;
        public uint DirTreeSize;
        public uint DirFileEntriesOffset;
        public uint DirFileEntriesSize;
        public long Time;
        public byte VersionMajor;
        public byte VersionMinor;
        public ushort VersionBuild;
        public uint ImageSize;
        public uint Checksum;
        public uint MaxImageSize;

        public bool IsModern => FormatVersion >= RofsFormat.ModernVersion;

        public static RofsHeader Parse(byte[] Data)
        {
            if (Data == null || Data.Length < RofsFormat.HeaderSize)
                throw new InvalidOperationException("ROFS: image is too small");
            var H = new RofsHeader
            {
                Magic = Encoding.ASCII.GetString(Data, 0, 4),
                HeaderSize = Data[4],
                Reserved = Data[5],
                FormatVersion = RofsFormat.ReadU16(Data, 6),
                DirTreeOffset = RofsFormat.ReadU32(Data, 8),
                DirTreeSize = RofsFormat.ReadU32(Data, 12),
                DirFileEntriesOffset = RofsFormat.ReadU32(Data, 16),
                DirFileEntriesSize = RofsFormat.ReadU32(Data, 20),
                Time = RofsFormat.ReadI64(Data, 24),
                VersionMajor = Data[32],
                VersionMinor = Data[33],
                VersionBuild = RofsFormat.ReadU16(Data, 34),
                ImageSize = RofsFormat.ReadU32(Data, 36),
                Checksum = RofsFormat.ReadU32(Data, 40),
                MaxImageSize = RofsFormat.ReadU32(Data, 44)
            };
            if (!RofsFormat.IsSupportedMagic(H.Magic))
                throw new InvalidOperationException("ROFS: bad magic");
            if (H.Magic == "ROFS" && H.FormatVersion != RofsFormat.ModernVersion)
                throw new InvalidOperationException("ROFS: unsupported format version 0x" + H.FormatVersion.ToString("X"));
            if (H.Magic == "ROFL" && H.FormatVersion >= RofsFormat.ModernVersion)
                throw new InvalidOperationException("ROFS: legacy magic with modern version");
            return H;
        }

        public bool ValidateGeometry(int Length, out string Error)
        {
            Error = null;
            if (HeaderSize < RofsFormat.HeaderSize || HeaderSize > Length)
            {
                Error = "ROFS: invalid header size";
                return false;
            }
            if ((long)DirTreeOffset < HeaderSize || (long)DirTreeOffset + DirTreeSize > Length)
            {
                Error = "ROFS: directory tree is out of range";
                return false;
            }
            if (DirTreeSize < 12)
            {
                Error = "ROFS: directory tree is too small";
                return false;
            }
            if ((long)DirFileEntriesOffset < DirTreeOffset ||
                (long)DirFileEntriesOffset + DirFileEntriesSize > Length)
            {
                Error = "ROFS: file entry table is out of range";
                return false;
            }
            if (DirFileEntriesSize > 0 && DirFileEntriesOffset < (long)DirTreeOffset + DirTreeSize)
            {
                Error = "ROFS: file entry table overlaps the directory tree";
                return false;
            }
            return true;
        }
    }

    internal sealed class RofsEntryInfo
    {
        public string Name;
        public ushort StructSize;
        public byte Att;
        public byte AttExtra;
        public uint FileSize;
        public uint FileAddress;
        public int NameLength;
        public long Offset;
    }
}
