using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// Alpha Networks / D-Link / Trendnet IP-camera firmware wrapper: a shell
    /// script ending with "=== Firmware Boundary ===", then 0x400 bytes of
    /// padding, then either 32-bit byte-swapped payload (TV-IP572PI,
    /// DCS-942L/DCS-5211L/DCS-5222L A) or a byte-inverted payload
    /// (DCS-5605/5635/3411/3430, containing CramFS).
    /// Public unpackers: dose.0wnz.at/ipcams/unp_fw_TV-IP572PI.sh and
    /// unp_fw_DCS-56x5.sh.
    /// </summary>
    public sealed class AlphaFirmwareImage
    {
        private const string Boundary = "=== Firmware Boundary ===";
        private const int SkipAfterBoundary = 0x400;
        private static readonly byte[] CramFsMagic = { 0x45, 0x3D, 0xCD, 0x28 };
        private static readonly byte[] MgzMagic = { 0x4D, 0x47, 0x5A };
        private static readonly byte[] ZImageMagic = Encoding.ASCII.GetBytes("zImage");

        public readonly bool Correct;
        public readonly string Transform;
        public readonly int PayloadOffset;
        public readonly byte[] Decoded;
        public readonly string Vendor;
        public readonly string HwBoard;
        public readonly string HwVersion;

        private AlphaFirmwareImage(string Transform, int PayloadOffset, byte[] Decoded,
            string Vendor, string HwBoard, string HwVersion)
        {
            this.Transform = Transform;
            this.PayloadOffset = PayloadOffset;
            this.Decoded = Decoded;
            this.Vendor = Vendor;
            this.HwBoard = HwBoard;
            this.HwVersion = HwVersion;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static AlphaFirmwareImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 1024))
                return null;

            var ScanLimit = Math.Min(Data.Length, 1 << 20);
            var MarkerOffset = FindMarker(Data, ScanLimit);
            if (MarkerOffset < 0)
                return null;

            var LineEnd = MarkerOffset + Boundary.Length;
            while ((LineEnd < Data.Length) && (Data[LineEnd] != (byte)'\n'))
                LineEnd++;
            if (LineEnd >= Data.Length)
                return null;

            var PayloadOffset = LineEnd + 1 + SkipAfterBoundary;
            if (PayloadOffset >= Data.Length)
                return null;

            var Length = Data.Length - PayloadOffset;
            var Swapped = new byte[Length];
            for (var I = 0; I + 3 < Length; I += 4)
            {
                Swapped[I] = Data[PayloadOffset + I + 3];
                Swapped[I + 1] = Data[PayloadOffset + I + 2];
                Swapped[I + 2] = Data[PayloadOffset + I + 1];
                Swapped[I + 3] = Data[PayloadOffset + I];
            }
            for (var I = Length - (Length % 4); I < Length; I++)
                Swapped[I] = Data[PayloadOffset + I];

            if (LooksLikeSwapped(Swapped))
                return new AlphaFirmwareImage("byteswap32", PayloadOffset, Swapped,
                    ReadHeaderValue(Data, MarkerOffset, "VENDOR"),
                    ReadHeaderValue(Data, MarkerOffset, "HWBOARD"),
                    ReadHeaderValue(Data, MarkerOffset, "HWVERSION"));

            var Inverted = new byte[Length];
            for (var I = 0; I < Length; I++)
                Inverted[I] = (byte)~Data[PayloadOffset + I];
            if (FindBytes(Inverted, CramFsMagic) >= 0)
                return new AlphaFirmwareImage("invert", PayloadOffset, Inverted,
                    ReadHeaderValue(Data, MarkerOffset, "VENDOR"),
                    ReadHeaderValue(Data, MarkerOffset, "HWBOARD"),
                    ReadHeaderValue(Data, MarkerOffset, "HWVERSION"));

            return null;
        }

        private static int FindMarker(byte[] Data, int Limit)
        {
            var Needle = Encoding.ASCII.GetBytes(Boundary);
            for (var I = 0; I + Needle.Length <= Limit; I++)
            {
                var Match = true;
                for (var J = 0; J < Needle.Length; J++)
                    if (Data[I + J] != Needle[J])
                    {
                        Match = false;
                        break;
                    }
                if (Match)
                    return I;
            }
            return -1;
        }

        private static bool LooksLikeSwapped(byte[] Data)
        {
            if (Data.Length < 4)
                return false;
            if (Data[0] == MgzMagic[0] && Data[1] == MgzMagic[1] && Data[2] == MgzMagic[2])
                return true;
            if (FindBytes(Data, ZImageMagic, 0, Math.Min(Data.Length, 0x100)) >= 0)
                return true;
            return false;
        }

        private static int FindBytes(byte[] Data, byte[] Needle, int Start = 0, int Limit = -1)
        {
            if (Limit < 0)
                Limit = Data.Length;
            Limit = Math.Min(Limit, Data.Length);
            for (var I = Start; I + Needle.Length <= Limit; I++)
            {
                var Match = true;
                for (var J = 0; J < Needle.Length; J++)
                    if (Data[I + J] != Needle[J])
                    {
                        Match = false;
                        break;
                    }
                if (Match)
                    return I;
            }
            return -1;
        }

        private static string ReadHeaderValue(byte[] Data, int Limit, string Key)
        {
            var Text = Encoding.ASCII.GetString(Data, 0, Limit);
            foreach (var Line in Text.Split('\n'))
            {
                var Trim = Line.Trim();
                if (!Trim.StartsWith(Key + "=", StringComparison.Ordinal))
                    continue;
                var Value = Trim.Substring(Key.Length + 1).Trim();
                if ((Value.Length >= 2) && (Value[0] == '"') && (Value[Value.Length - 1] == '"'))
                    Value = Value.Substring(1, Value.Length - 2);
                return Value;
            }
            return null;
        }
    }
}
