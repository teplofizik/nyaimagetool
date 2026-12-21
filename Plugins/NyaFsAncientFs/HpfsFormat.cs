using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>Shared on-disk constants and helpers for OS/2 HPFS.</summary>
    internal static class HpfsFormat
    {
        public const int SectorSize = 512;
        public const uint SuperMagic0 = 0xF995E849;
        public const uint SuperMagic1 = 0xFA53E9C5;
        public const uint SpareMagic0 = 0xF9911849;
        public const uint SpareMagic1 = 0xFA5229C5;
        public const uint FnodeMagic = 0xF7E40AAE;
        public const uint AnodeMagic = 0x37E40AAE;
        public const uint DnodeMagic = 0x77E40AAE;
        public const uint CpInfoMagic = 0x494521F7;
        public const uint CpDataMagic = 0x894521F7;

        public const byte FlagFirst = 0x01;
        public const byte FlagAcl = 0x02;
        public const byte FlagDown = 0x04;
        public const byte FlagLast = 0x08;
        public const byte FlagEa = 0x10;
        public const byte FlagXtdPerm = 0x20;
        public const byte FlagExplicitAcl = 0x40;
        public const byte FlagNeedEa = 0x80;

        public const byte AttrReadOnly = 0x01;
        public const byte AttrHidden = 0x02;
        public const byte AttrSystem = 0x04;
        public const byte AttrDirectory = 0x10;
        public const byte AttrArchive = 0x20;
        public const byte AttrLongName = 0x40;

        public const ushort FnodeFlagEaAnode = 0x0002;
        public const ushort FnodeFlagDirectory = 0x0100;
        public const byte BtreeFlagInternal = 0x80;
        public const byte BtreeFlagFnodeParent = 0x20;

        public const byte EaFlagIndirect = 0x01;
        public const byte EaFlagAnode = 0x02;

        public const int DirentHeaderSize = 31;
        public const int DnodeHeaderSize = 20;
        public const int DnodeSize = 2048;

        public const ushort TypeFifo = 0x1000;
        public const ushort TypeChar = 0x2000;
        public const ushort TypeDirectory = 0x4000;
        public const ushort TypeBlock = 0x6000;
        public const ushort TypeRegular = 0x8000;
        public const ushort TypeSymLink = 0xA000;
        public const ushort TypeSocket = 0xC000;

        public const string Cp437High =
            "\u00C7\u00FC\u00E9\u00E2\u00E4\u00E0\u00E5\u00E7" +
            "\u00EA\u00EB\u00E8\u00EF\u00EE\u00EC\u00C4\u00C5" +
            "\u00C9\u00E6\u00C6\u00F4\u00F6\u00F2\u00FB\u00F9" +
            "\u00FF\u00D6\u00DC\u00A2\u00A3\u00A5\u20A7\u0192" +
            "\u00E1\u00ED\u00F3\u00FA\u00F1\u00D1\u00AA\u00BA" +
            "\u00BF\u2310\u00AC\u00BD\u00BC\u00A1\u00AB\u00BB" +
            "\u2591\u2592\u2593\u2502\u2524\u2561\u2562\u2556" +
            "\u2555\u2563\u2551\u2557\u255D\u255C\u255B\u2510" +
            "\u2514\u2534\u252C\u251C\u2500\u253C\u255E\u255F" +
            "\u255A\u2554\u2569\u2566\u2560\u2550\u256C\u2567" +
            "\u2568\u2564\u2565\u2559\u2558\u2552\u2553\u256B" +
            "\u256A\u2518\u250C\u2588\u2584\u258C\u2590\u2580" +
            "\u03B1\u00DF\u0393\u03C0\u03A3\u03C3\u00B5\u03C4" +
            "\u03A6\u0398\u03A9\u03B4\u221E\u03C6\u03B5\u2229" +
            "\u2261\u00B1\u2265\u2264\u2320\u2321\u00F7\u2248" +
            "\u00B0\u2219\u00B7\u221A\u207F\u00B2\u25A0\u00A0";

        private static readonly Dictionary<char, byte> Cp437Reverse = BuildCp437Reverse();

        private static Dictionary<char, byte> BuildCp437Reverse()
        {
            var Result = new Dictionary<char, byte>();
            for (int I = 0; I < Cp437High.Length; I++)
            {
                char C = Cp437High[I];
                if (!Result.ContainsKey(C))
                    Result[C] = (byte)(0x80 + I);
            }
            return Result;
        }

        public static ushort ReadU16(byte[] Data, int Offset)
        {
            return (ushort)(Data[Offset] | (Data[Offset + 1] << 8));
        }

        public static uint ReadU32(byte[] Data, int Offset)
        {
            return (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
        }

        public static void WriteU16(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        public static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        public static byte Upcase(byte Value)
        {
            if ((Value >= (byte)'a') && (Value <= (byte)'z'))
                return (byte)(Value - 0x20);
            return Value;
        }

        public static int CompareNames(byte[] Left, int LeftOffset, int LeftLength,
            byte[] Right, int RightOffset, int RightLength)
        {
            int Count = Math.Min(LeftLength, RightLength);
            for (int I = 0; I < Count; I++)
            {
                byte A = Upcase(Left[LeftOffset + I]);
                byte B = Upcase(Right[RightOffset + I]);
                if (A < B)
                    return -1;
                if (A > B)
                    return 1;
            }
            if (LeftLength < RightLength)
                return -1;
            if (LeftLength > RightLength)
                return 1;
            return 0;
        }

        public static int CompareNames(byte[] Left, byte[] Right)
        {
            return CompareNames(Left, 0, Left.Length, Right, 0, Right.Length);
        }

        public static bool IsValidName(byte[] Name)
        {
            if ((Name == null) || (Name.Length == 0) || (Name.Length > 254))
                return false;
            if ((Name.Length == 1) && (Name[0] == (byte)'.'))
                return false;
            if ((Name.Length == 2) && (Name[0] == (byte)'.') && (Name[1] == (byte)'.'))
                return false;
            foreach (byte B in Name)
            {
                if ((B < 0x20) || (B == (byte)'"') || (B == (byte)'*') ||
                    (B == (byte)'/') || (B == (byte)':') || (B == (byte)'<') ||
                    (B == (byte)'>') || (B == (byte)'?') || (B == (byte)'\\') ||
                    (B == (byte)'|'))
                    return false;
            }
            byte Last = Name[Name.Length - 1];
            if ((Last == (byte)'.') || (Last == (byte)' '))
                return false;
            return true;
        }

        /// <summary>TRUE when HPFS can store the name as a FAT-compatible 8.3 name.</summary>
        public static bool IsFatName(byte[] Name)
        {
            if ((Name.Length > 0) && (Name[0] == (byte)'.'))
                return (Name.Length == 1) ||
                    ((Name.Length == 2) && (Name[1] == (byte)'.'));
            int Dot = Array.IndexOf(Name, (byte)'.');
            int StemLength = (Dot < 0) ? Name.Length : Dot;
            if (StemLength > 8)
                return false;
            if (Dot >= 0)
            {
                if ((Dot > 0) && (Name[Dot - 1] == (byte)' '))
                    return false;
                int ExtLength = Name.Length - (Dot + 1);
                if (ExtLength > 3)
                    return false;
                for (int I = Dot + 1; I < Name.Length; I++)
                    if (Name[I] == (byte)'.')
                        return false;
            }
            foreach (byte B in Name)
            {
                if ((B < 0x20) || (B == (byte)'"') || (B == (byte)'*') ||
                    (B == (byte)'+') || (B == (byte)',') || (B == (byte)'/') ||
                    (B == (byte)';') || (B == (byte)':') || (B == (byte)'<') ||
                    (B == (byte)'=') || (B == (byte)'>') || (B == (byte)'?') ||
                    (B == (byte)'[') || (B == (byte)'\\') || (B == (byte)']') ||
                    (B == (byte)'|'))
                    return false;
            }
            return true;
        }

        private static bool TryStrictUtf8(byte[] Data, out string Text)
        {
            try
            {
                var Strict = new UTF8Encoding(false, true);
                Text = Strict.GetString(Data);
                return true;
            }
            catch
            {
                Text = null;
                return false;
            }
        }

        public static string DecodeName(byte[] Data)
        {
            if (Data == null)
                return "";
            bool Ascii = true;
            foreach (byte B in Data)
                if (B >= 0x80)
                {
                    Ascii = false;
                    break;
                }
            if (Ascii)
                return Encoding.ASCII.GetString(Data);
            if (TryStrictUtf8(Data, out string Utf8))
                return Utf8;
            var Sb = new StringBuilder(Data.Length);
            foreach (byte B in Data)
                Sb.Append(B < 0x80 ? (char)B : Cp437High[B - 0x80]);
            return Sb.ToString();
        }

        public static byte[] EncodeName(string Name, bool AllowInvalid = false)
        {
            if (String.IsNullOrEmpty(Name))
            {
                if (AllowInvalid)
                    return Array.Empty<byte>();
                throw new InvalidOperationException("HPFS: empty filename");
            }
            bool Cp437Ok = true;
            var Bytes = new List<byte>(Name.Length);
            foreach (char C in Name)
            {
                if (C < 0x80)
                    Bytes.Add((byte)C);
                else if (Cp437Reverse.TryGetValue(C, out byte B))
                    Bytes.Add(B);
                else
                {
                    Cp437Ok = false;
                    break;
                }
            }
            if (!Cp437Ok)
                Bytes = new List<byte>(Encoding.UTF8.GetBytes(Name));
            byte[] Result = Bytes.ToArray();
            if (!AllowInvalid && !IsValidName(Result))
                throw new InvalidOperationException("HPFS: invalid filename '" + Name + "'");
            return Result;
        }

        public static uint DeviceToUnix(uint Major, uint Minor)
        {
            return (Minor & 0xFF) | ((Major & 0xFFF) << 8) | ((Minor & 0xFFFFFF00) << 12);
        }

        public static void UnixToDevice(uint Encoded, out uint Major, out uint Minor)
        {
            Major = (Encoded & 0xFFF00) >> 8;
            Minor = (Encoded & 0xFF) | ((Encoded >> 12) & 0xFFF00);
        }

        public static uint Checksum(byte[] Data, int Offset, int Length)
        {
            uint Sum = 0;
            for (int I = 0; I < Length; I++)
            {
                Sum += Data[Offset + I];
                Sum = (Sum << 7) | (Sum >> 25);
            }
            return Sum;
        }
    }
}
