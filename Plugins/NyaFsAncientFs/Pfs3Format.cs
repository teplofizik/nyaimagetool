using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>On-disk constants and helpers shared by the PFS3/PFS2 reader and writer.</summary>
    internal static class Pfs3Format
    {
        public const int SectorSize = 512;
        public const long AmigaEpochOffset = 2922L * 86400L;

        public const uint IdPfsDisk = 0x50465301;   // PFS\1
        public const uint IdPfs2Disk = 0x50465302;  // PFS\2
        public const uint IdPfs3 = 0x50465303;      // RDB DOS type
        public const uint IdAfsDisk = 0x41465301;   // AFS\1
        public const uint IdMuafDisk = 0x6D754146;  // muAF
        public const uint IdMupfsDisk = 0x6D755046; // muPF
        public const uint IdBusy = 0x42555359;      // BUSY

        public const ushort DblkId = 0x4442; // DB
        public const ushort AblkId = 0x4142; // AB
        public const ushort IblkId = 0x4942; // IB
        public const ushort BmblkId = 0x424D; // BM
        public const ushort BmibId = 0x4D49; // MI
        public const ushort DeldirId = 0x4444; // DD
        public const ushort ExtensionId = 0x4558; // EX
        public const ushort SblkId = 0x5342; // SB

        public const uint ModeHarddisk = 0x0001;
        public const uint ModeSplittedAnodes = 0x0002;
        public const uint ModeDirExtension = 0x0004;
        public const uint ModeDeldir = 0x0008;
        public const uint ModeSizefield = 0x0010;
        public const uint ModeExtension = 0x0020;
        public const uint ModeDatestamp = 0x0040;
        public const uint ModeSuperindex = 0x0080;
        public const uint ModeSuperdeldir = 0x0100;
        public const uint ModeExtroving = 0x0200;
        public const uint ModeLongfn = 0x0400;
        public const uint ModeLargefile = 0x0800;
        public const uint ModeStoredGeom = 0x1000;

        public const sbyte StFile = -3;
        public const sbyte StLinkFile = -4;
        public const sbyte StRoot = 1;
        public const sbyte StUserDir = 2;
        public const sbyte StSoftLink = 3;
        public const sbyte StLinkDir = 4;
        public const sbyte StRolloverFile = -16;

        public const uint AnodeEof = 0;
        public const uint AnodeRootDir = 5;
        public const uint AnodeUserFirst = 6;

        public const int MaxSmallBitmapIndex = 4;
        public const int MaxBitmapIndex = 103;
        public const int MaxSmallIndexNr = 98;
        public const int MaxSuper = 15;
        public const int MaxLongName = 107;

        public const int DirBlockHeaderSize = 0x14;
        public const int DirEntryFixedSize = 18;
        public const int AnodeBlockHeaderSize = 16;
        public const int AnodeSize = 12;
        public const int IndexBlockHeaderSize = 12;

        public static bool IsPfsDiskType(uint Type)
        {
            return (Type == IdPfsDisk) || (Type == IdPfs2Disk) ||
                (Type == IdAfsDisk) || (Type == IdMuafDisk) ||
                (Type == IdMupfsDisk);
        }

        public static uint ReadBe32(byte[] Data, int Offset)
        {
            return ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
                   ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
        }

        public static ushort ReadBe16(byte[] Data, int Offset)
        {
            return (ushort)((Data[Offset] << 8) | Data[Offset + 1]);
        }

        public static void WriteBe16(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 8);
            Data[Offset + 1] = (byte)Value;
        }

        public static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        public static string DecodeLatin1(byte[] Data, int Offset, int Length)
        {
            var Sb = new StringBuilder(Length);
            for (int I = 0; I < Length; I++)
                Sb.Append((char)Data[Offset + I]);
            return Sb.ToString();
        }

        public static string DecodeLatin1(byte[] Data)
        {
            return DecodeLatin1(Data, 0, Data.Length);
        }

        public static byte[] EncodeLatin1(string Text, bool AllowNonLatin1 = false)
        {
            if (Text == null)
                return Array.Empty<byte>();
            var Result = new byte[Text.Length];
            for (int I = 0; I < Text.Length; I++)
            {
                char C = Text[I];
                if (C <= 0xFF)
                    Result[I] = (byte)C;
                else if (AllowNonLatin1)
                {
                    string Fallback = Text.Substring(I);
                    byte[] Utf8 = Encoding.UTF8.GetBytes(Fallback);
                    byte[] Combined = new byte[I + Utf8.Length];
                    Array.Copy(Result, Combined, I);
                    Array.Copy(Utf8, 0, Combined, I, Utf8.Length);
                    return Combined;
                }
                else
                    throw new InvalidOperationException("PFS3: name/target contains a character outside Latin-1");
            }
            return Result;
        }

        public static bool IsValidName(byte[] Name, bool AllowLongNames)
        {
            if ((Name == null) || (Name.Length == 0))
                return false;
            if (Name.Length > (AllowLongNames ? MaxLongName : 31))
                return false;
            if ((Name.Length == 1) && (Name[0] == (byte)'.'))
                return false;
            if ((Name.Length == 2) && (Name[0] == (byte)'.') && (Name[1] == (byte)'.'))
                return false;
            foreach (byte B in Name)
            {
                if ((B < 0x20) || (B == (byte)'/') || (B == (byte)':') ||
                    (B == (byte)'*') || (B == (byte)'?'))
                    return false;
            }
            return true;
        }

        public static bool NameEqualsCi(byte[] Left, byte[] Right)
        {
            if ((Left == null) || (Right == null) || (Left.Length != Right.Length))
                return false;
            for (int I = 0; I < Left.Length; I++)
            {
                byte A = Left[I];
                byte B = Right[I];
                if ((A >= (byte)'a') && (A <= (byte)'z'))
                    A = (byte)(A - 0x20);
                if ((B >= (byte)'a') && (B <= (byte)'z'))
                    B = (byte)(B - 0x20);
                if (A != B)
                    return false;
            }
            return true;
        }

        public static DateTime AmigaDateToDateTime(ushort Day, ushort Minute, ushort Tick)
        {
            long Seconds = AmigaEpochOffset + (long)Day * 86400L +
                (long)Minute * 60L + (Tick / 50);
            long Ticks = (Tick % 50) * 20L;
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(Seconds)
                    .UtcDateTime.AddMilliseconds(Ticks);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        public static void DateTimeToAmigaDate(DateTime Time, out ushort Day,
            out ushort Minute, out ushort Tick)
        {
            Day = 0;
            Minute = 0;
            Tick = 0;
            if (Time == DateTime.MinValue)
                return;
            DateTime Utc;
            if (Time.Kind == DateTimeKind.Utc)
                Utc = Time;
            else if (Time.Kind == DateTimeKind.Local)
                Utc = Time.ToUniversalTime();
            else
                Utc = DateTime.SpecifyKind(Time, DateTimeKind.Utc);
            long Seconds = new DateTimeOffset(Utc).ToUnixTimeSeconds();
            if (Seconds <= AmigaEpochOffset)
                return;
            long AmigaSeconds = Seconds - AmigaEpochOffset;
            long Days = AmigaSeconds / 86400L;
            if (Days > UInt16.MaxValue)
                Days = UInt16.MaxValue;
            Day = (ushort)Days;
            long Remainder = AmigaSeconds - Days * 86400L;
            Minute = (ushort)(Remainder / 60L);
            Tick = (ushort)((Remainder % 60L) * 50L + Utc.Millisecond / 20);
        }

        public static uint ProtectionToPerm(byte Protection, bool IsDirectory)
        {
            uint Perm = 0;
            if ((Protection & 0x08) == 0)
                Perm |= 0x124u; // 0444
            if ((Protection & 0x04) == 0)
                Perm |= 0x092u; // 0222
            if ((Protection & 0x02) == 0)
                Perm |= 0x049u; // 0111
            if (IsDirectory)
                Perm |= 0x000u;
            return Perm;
        }

        public static byte PermToProtection(uint Perm)
        {
            byte Protection = 0x0F;
            if ((Perm & 0x124u) != 0)
                Protection &= unchecked((byte)~0x08);
            if ((Perm & 0x092u) != 0)
            {
                Protection &= unchecked((byte)~0x04);
                Protection &= unchecked((byte)~0x01);
            }
            if ((Perm & 0x049u) != 0)
                Protection &= unchecked((byte)~0x02);
            return Protection;
        }

        public static bool TryFindVolume(byte[] Data, out long Offset, out long Length)
        {
            Offset = 0;
            Length = 0;
            if ((Data == null) || (Data.Length < 1536))
                return false;

            // Raw PFS3/PFS2 partition: boot block and/or root block at offset 2*512.
            uint BootType = ReadBe32(Data, 0);
            uint RootType = ReadBe32(Data, 2 * 512);
            if ((IsPfsDiskType(RootType) || IsPfsDiskType(BootType)) && IsValidRootBlock(Data, 0))
            {
                Offset = 0;
                Length = Data.Length;
                return true;
            }

            // HDF/RDB container: find the first partition with a PFS root block.
            if (AmigaRdb.TryParse(Data, out var Parts))
            {
                foreach (var Part in Parts)
                {
                    if ((Part.Offset < 0) || (Part.Offset + 1536 > Data.Length))
                        continue;
                    int POff = checked((int)Part.Offset);
                    uint PType = ReadBe32(Data, POff);
                    uint PRoot = ReadBe32(Data, POff + 2 * 512);
                    if ((AmigaRdb.IsPfsDosType(Part.DosType) || IsPfsDiskType(PType) ||
                         IsPfsDiskType(PRoot)) && IsValidRootBlock(Data, POff))
                    {
                        Offset = Part.Offset;
                        Length = Math.Min(Part.Length, (long)Data.Length - Part.Offset);
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsValidRootBlock(byte[] Data, int BaseOffset)
        {
            if ((BaseOffset < 0) || (BaseOffset + 3 * 512 > Data.Length))
                return false;
            uint RootType = ReadBe32(Data, BaseOffset + 2 * 512);
            if (!IsPfsDiskType(RootType))
                return false;
            int Rb = BaseOffset + 2 * 512;
            uint ReservedSize = ReadBe16(Data, Rb + 0x40);
            if ((ReservedSize != 1024) && (ReservedSize != 2048) && (ReservedSize != 4096))
                return false;
            uint FirstReserved = ReadBe32(Data, Rb + 0x38);
            uint LastReserved = ReadBe32(Data, Rb + 0x34);
            uint DiskSize = ReadBe32(Data, Rb + 0x54);
            if ((FirstReserved < 2) || (LastReserved <= FirstReserved))
                return false;
            if ((DiskSize != 0) && (DiskSize <= LastReserved + 1))
                return false;
            return true;
        }
    }
}
