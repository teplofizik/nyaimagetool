using System;
using System.Buffers.Binary;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Xbox FATX on-disk structures: 4 KiB superblock, FAT16/FAT32 table,
    /// 64-byte directory entries with UTF-8 names up to 42 bytes and FATX
    /// date/time fields (epoch 2000, 2-second resolution).
    /// </summary>
    public static class FatxFormat
    {
        public const int SuperblockSize = 4096;
        public const int FatOffset = 4096;
        public const int DirEntrySize = 64;
        public const int MaxNameBytes = 42;
        public const uint Signature = 0x58544146; // "FATX" LE
        public const byte AttrReadOnly = 0x01;
        public const byte AttrSystem = 0x02;
        public const byte AttrHidden = 0x04;
        public const byte AttrVolume = 0x08;
        public const byte AttrDirectory = 0x10;
        public const byte DeletedMarker = 0xE5;
        public const byte EndMarker = 0xFF;
        public const byte EndMarker2 = 0x00;
        public const int ClusterEpoch = 2000;
        public const int MaxDepth = 64;
        public const uint DefaultVolumeId = 0x12345678;

        private static readonly Encoding StrictUtf8 =
            new UTF8Encoding(false, true);
        private static readonly Encoding Latin1 = Encoding.Latin1;

        public static ushort ReadU16(byte[] D, int O) =>
            BinaryPrimitives.ReadUInt16LittleEndian(D.AsSpan(O, 2));
        public static uint ReadU32(byte[] D, int O) =>
            BinaryPrimitives.ReadUInt32LittleEndian(D.AsSpan(O, 4));
        public static void WriteU16(byte[] D, int O, ushort V) =>
            BinaryPrimitives.WriteUInt16LittleEndian(D.AsSpan(O, 2), V);
        public static void WriteU32(byte[] D, int O, uint V) =>
            BinaryPrimitives.WriteUInt32LittleEndian(D.AsSpan(O, 4), V);

        public static bool IsAllowedSectorsPerCluster(long Spc) =>
            (Spc == 1) || (Spc == 2) || (Spc == 4) || (Spc == 8) ||
            (Spc == 16) || (Spc == 32) || (Spc == 64) || (Spc == 128) ||
            (Spc == 256) || (Spc == 512) || (Spc == 1024);

        public static bool TryDecodeName(byte[] Bytes, int Length, out string Name)
        {
            Name = null;
            if ((Bytes == null) || (Length <= 0) || (Length > MaxNameBytes) ||
                (Bytes.Length < Length))
                return false;
            try
            {
                Name = StrictUtf8.GetString(Bytes, 0, Length);
            }
            catch
            {
                Name = Latin1.GetString(Bytes, 0, Length);
            }
            if (String.IsNullOrEmpty(Name) || (Name.IndexOf('\0') >= 0) ||
                (Name.IndexOf('/') >= 0) || (Name == ".") || (Name == ".."))
                return false;
            return true;
        }

        public static byte[] EncodeName(string Name)
        {
            if (String.IsNullOrEmpty(Name) || (Name == ".") || (Name == ".."))
                return null;
            foreach (char C in Name)
            {
                if (C < 0x20)
                    return null;
                if ((C == '/') || (C == '\\') || (C == ':') || (C == '*') ||
                    (C == '?') || (C == '"') || (C == '<') || (C == '>') ||
                    (C == '|') || (C == '\0'))
                    return null;
            }
            byte[] Bytes = Encoding.UTF8.GetBytes(Name);
            if ((Bytes.Length < 1) || (Bytes.Length > MaxNameBytes))
                return null;
            return Bytes;
        }

        public static ushort PackDate(DateTime Time)
        {
            DateTime Utc = (Time.Kind == DateTimeKind.Utc) ? Time :
                (Time.Kind == DateTimeKind.Local ? Time.ToUniversalTime() : Time);
            int Year = Math.Min(2127, Math.Max(ClusterEpoch, Utc.Year));
            int Month = (Utc.Month < 1) ? 1 : Math.Min(12, Utc.Month);
            int Day = (Utc.Day < 1) ? 1 : Math.Min(31, Utc.Day);
            return (ushort)(((Year - ClusterEpoch) << 9) | (Month << 5) | Day);
        }

        public static ushort PackTime(DateTime Time)
        {
            DateTime Utc = (Time.Kind == DateTimeKind.Utc) ? Time :
                (Time.Kind == DateTimeKind.Local ? Time.ToUniversalTime() : Time);
            int Hour = Math.Min(23, Math.Max(0, Utc.Hour));
            int Minute = Math.Min(59, Math.Max(0, Utc.Minute));
            int Second = Math.Min(59, Math.Max(0, Utc.Second));
            return (ushort)((Hour << 11) | (Minute << 5) | ((Second / 2) & 0x1F));
        }

        public static DateTime UnpackDateTime(ushort Date, ushort Time)
        {
            int Year = ClusterEpoch + ((Date >> 9) & 0x7F);
            int Month = (Date >> 5) & 0x0F;
            int Day = Date & 0x1F;
            int Hour = (Time >> 11) & 0x1F;
            int Minute = (Time >> 5) & 0x3F;
            int Second = (Time & 0x1F) * 2;
            if ((Month < 1) || (Month > 12) || (Day < 1) || (Day > 31) ||
                (Hour > 23) || (Minute > 59) || (Second > 59))
                return DateTime.MinValue;
            try
            {
                return new DateTime(Year, Month, Day, Hour, Minute, Second,
                    DateTimeKind.Utc);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }
    }

    public sealed class FatxSuperblock
    {
        public uint VolumeId;
        public uint SectorsPerCluster;
        public uint RootCluster;
        public ushort Unknown1;

        public static bool TryParse(byte[] Data, out FatxSuperblock S)
        {
            S = null;
            if ((Data == null) || (Data.Length < FatxFormat.SuperblockSize))
                return false;
            if (FatxFormat.ReadU32(Data, 0) != FatxFormat.Signature)
                return false;
            uint Spc = FatxFormat.ReadU32(Data, 8);
            uint Root = FatxFormat.ReadU32(Data, 12);
            if (!FatxFormat.IsAllowedSectorsPerCluster(Spc) ||
                (Root == 0) || (Root > 0x7FFFFFFF))
                return false;
            S = new FatxSuperblock
            {
                VolumeId = FatxFormat.ReadU32(Data, 4),
                SectorsPerCluster = Spc,
                RootCluster = Root,
                Unknown1 = FatxFormat.ReadU16(Data, 16)
            };
            return true;
        }

        public byte[] Build()
        {
            byte[] B = new byte[FatxFormat.SuperblockSize];
            Array.Fill(B, (byte)0xFF);
            FatxFormat.WriteU32(B, 0, FatxFormat.Signature);
            FatxFormat.WriteU32(B, 4, VolumeId);
            FatxFormat.WriteU32(B, 8, SectorsPerCluster);
            FatxFormat.WriteU32(B, 12, RootCluster);
            FatxFormat.WriteU16(B, 16, 0);
            return B;
        }
    }

    public sealed class FatxLayout
    {
        public int SectorSize;
        public int SectorsPerCluster;
        public int ClusterBytes;
        public long PartitionBytes;
        public long FatEntries;
        public long FatSize;
        public long ClusterOffset;
        public long MaxCluster;
        public bool IsFat16;
        public int FatEntrySize => IsFat16 ? 2 : 4;
        public uint EndMarker => IsFat16 ? 0xFFFFu : 0xFFFFFFFFu;
        public uint MediaMarker => IsFat16 ? 0xFFF8u : 0xFFFFFFF8u;
        public long MaxDataValue => IsFat16 ? 0xFFF0u : 0xFFFFFFF0u;

        public static long Align4K(long V) => (V + 4095L) & ~4095L;

        public static bool TryCompute(long PartitionBytes, int SectorSize,
            int SectorsPerCluster, out FatxLayout L)
        {
            L = null;
            if (((SectorSize != 512) && (SectorSize != 4096)) ||
                !FatxFormat.IsAllowedSectorsPerCluster(SectorsPerCluster))
                return false;
            if ((PartitionBytes < 8192) || ((PartitionBytes % SectorSize) != 0))
                return false;
            long ClusterBytes = (long)SectorSize * SectorsPerCluster;
            if (ClusterBytes > 4L * 1024 * 1024)
                return false;
            long FatEntries = PartitionBytes / ClusterBytes + 1;
            bool Fat16 = FatEntries < 0xFFF0;
            int EntrySize = Fat16 ? 2 : 4;
            long FatSize = Align4K(FatEntries * EntrySize);
            if ((FatxFormat.FatOffset + FatSize) >= PartitionBytes)
                return false;
            long ClusterOffset = FatxFormat.FatOffset + FatSize;
            long MaxDataClusters = (PartitionBytes - ClusterOffset) / ClusterBytes;
            if (MaxDataClusters < 1)
                return false;
            if (FatEntries <= MaxDataClusters)
                return false;
            L = new FatxLayout
            {
                SectorSize = SectorSize,
                SectorsPerCluster = SectorsPerCluster,
                ClusterBytes = (int)ClusterBytes,
                PartitionBytes = PartitionBytes,
                FatEntries = FatEntries,
                FatSize = FatSize,
                ClusterOffset = ClusterOffset,
                MaxCluster = MaxDataClusters,
                IsFat16 = Fat16
            };
            return true;
        }

        public long OffsetOfCluster(long Cluster) =>
            ClusterOffset + (Cluster - 1) * (long)ClusterBytes;

        public uint ReadFat(byte[] Data, long Cluster)
        {
            if ((Cluster < 0) || (Cluster >= FatEntries))
                return 0xFFFFFFFFu;
            long Off = FatxFormat.FatOffset + Cluster * FatEntrySize;
            if ((Off < 0) || (Off + FatEntrySize > Data.Length) ||
                (Off + FatEntrySize > FatxFormat.FatOffset + FatSize))
                return 0xFFFFFFFFu;
            if (IsFat16)
                return FatxFormat.ReadU16(Data, (int)Off);
            return FatxFormat.ReadU32(Data, (int)Off);
        }

        public void WriteFat(byte[] Data, long Cluster, uint Value)
        {
            long Off = FatxFormat.FatOffset + Cluster * FatEntrySize;
            if (IsFat16)
                FatxFormat.WriteU16(Data, (int)Off, (ushort)Value);
            else
                FatxFormat.WriteU32(Data, (int)Off, Value);
        }

        public bool IsDataEntry(uint Entry) =>
            (Entry > 0) && (Entry < MaxDataValue);
        public bool IsEndEntry(uint Entry) => Entry == EndMarker;
    }

    public sealed class FatxDirEntry
    {
        public byte NameLength;
        public byte Attributes;
        public byte[] NameBytes = new byte[FatxFormat.MaxNameBytes];
        public uint FirstCluster;
        public uint FileSize;
        public ushort ModifiedTime;
        public ushort ModifiedDate;
        public ushort CreatedTime;
        public ushort CreatedDate;
        public ushort AccessedTime;
        public ushort AccessedDate;

        public bool IsDeleted => NameLength == FatxFormat.DeletedMarker;
        public bool IsEnd => (NameLength == FatxFormat.EndMarker) ||
            (NameLength == FatxFormat.EndMarker2);
        public bool IsDirectory =>
            (Attributes & FatxFormat.AttrDirectory) != 0;
        public bool IsVolume =>
            (Attributes & FatxFormat.AttrVolume) != 0;
        public bool IsReadOnly =>
            (Attributes & FatxFormat.AttrReadOnly) != 0;

        public static bool TryParse(byte[] Data, int Offset,
            out FatxDirEntry Entry)
        {
            Entry = null;
            if ((Data == null) || (Offset < 0) ||
                (Offset + FatxFormat.DirEntrySize > Data.Length))
                return false;
            var E = new FatxDirEntry
            {
                NameLength = Data[Offset],
                Attributes = Data[Offset + 1],
                FirstCluster = FatxFormat.ReadU32(Data, Offset + 44),
                FileSize = FatxFormat.ReadU32(Data, Offset + 48),
                ModifiedTime = FatxFormat.ReadU16(Data, Offset + 52),
                ModifiedDate = FatxFormat.ReadU16(Data, Offset + 54),
                CreatedTime = FatxFormat.ReadU16(Data, Offset + 56),
                CreatedDate = FatxFormat.ReadU16(Data, Offset + 58),
                AccessedTime = FatxFormat.ReadU16(Data, Offset + 60),
                AccessedDate = FatxFormat.ReadU16(Data, Offset + 62)
            };
            Array.Copy(Data, Offset + 2, E.NameBytes, 0,
                FatxFormat.MaxNameBytes);
            Entry = E;
            return true;
        }

        public byte[] Build()
        {
            byte[] B = new byte[FatxFormat.DirEntrySize];
            B[0] = NameLength;
            B[1] = Attributes;
            Array.Copy(NameBytes, 0, B, 2,
                Math.Min(NameBytes.Length, FatxFormat.MaxNameBytes));
            FatxFormat.WriteU32(B, 44, FirstCluster);
            FatxFormat.WriteU32(B, 48, FileSize);
            FatxFormat.WriteU16(B, 52, ModifiedTime);
            FatxFormat.WriteU16(B, 54, ModifiedDate);
            FatxFormat.WriteU16(B, 56, CreatedTime);
            FatxFormat.WriteU16(B, 58, CreatedDate);
            FatxFormat.WriteU16(B, 60, AccessedTime);
            FatxFormat.WriteU16(B, 62, AccessedDate);
            return B;
        }
    }
}
