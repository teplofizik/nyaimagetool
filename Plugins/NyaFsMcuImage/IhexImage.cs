using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuImage
{
    /// <summary>
    /// Intel HEX (IHEX) text format: ':' + length + 16-bit address + record type +
    /// data + checksum. Used for MCU firmware and bootloader images.
    /// </summary>
    public sealed class IhexImage
    {
        /// <summary>Maximum address span assembled into one payload (safety limit).</summary>
        private const long MaxSpan = 128L * 1024 * 1024;

        public readonly int Records;
        public readonly uint Base;
        public readonly uint Size;
        public readonly uint? Entry;
        public readonly byte[] Data;

        private IhexImage(int Records, uint Base, uint Size, uint? Entry, byte[] Data)
        {
            this.Records = Records;
            this.Base = Base;
            this.Size = Size;
            this.Entry = Entry;
            this.Data = Data;
        }

        public static bool Detect(ImageData Image) => TryParse(Image) != null;

        public static IhexImage TryParse(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 11) || (Image.Length > Int32.MaxValue))
                return null;

            string Text;
            try { Text = Encoding.ASCII.GetString(Image.ReadArray(0, Image.Length)); }
            catch { return null; }

            long CurrentBase = 0;
            var Chunks = new List<(long Address, byte[] Data)>();
            uint? Entry = null;
            var Records = 0;
            var Eof = false;

            foreach (var RawLine in Text.Split('\n'))
            {
                var Line = RawLine.Trim('\r', ' ', '\t');
                if (Line.Length == 0)
                    continue;

                if (Line[0] != ':')
                    return null;

                if (!TryParseRecord(Line, out var Count, out var Address, out var Type, out var Payload))
                    return null;

                Records++;

                switch (Type)
                {
                    case 0x00:
                        if (Count > 0)
                            Chunks.Add((CurrentBase + Address, Payload));
                        break;

                    case 0x01:
                        Eof = true;
                        break;

                    case 0x02:
                        if (Payload.Length < 2)
                            return null;
                        CurrentBase = (long)((Payload[0] << 8) | Payload[1]) << 4;
                        break;

                    case 0x04:
                        if (Payload.Length < 2)
                            return null;
                        CurrentBase = (long)((Payload[0] << 8) | Payload[1]) << 16;
                        break;

                    case 0x03:
                    case 0x05:
                        if (Payload.Length >= 4)
                            Entry = ((uint)Payload[0] << 24) | ((uint)Payload[1] << 16) |
                                ((uint)Payload[2] << 8) | Payload[3];
                        break;

                    default:
                        // Unknown record types are skipped (the checksum is still verified).
                        break;
                }

                if (Eof)
                    break;
            }

            if (!Eof || (Chunks.Count == 0))
                return null;

            long Min = long.MaxValue;
            long Max = 0;

            foreach (var C in Chunks)
            {
                var End = C.Address + C.Data.Length;
                Min = Math.Min(Min, C.Address);
                Max = Math.Max(Max, End);
            }

            var Span = Max - Min;
            if ((Span <= 0) || (Span > MaxSpan) || (Min < 0) || (Max > UInt32.MaxValue))
                return null;

            var Result = new byte[Span];
            for (int I = 0; I < Result.Length; I++)
                Result[I] = 0xFF;

            foreach (var C in Chunks)
                Array.Copy(C.Data, 0, Result, C.Address - Min, C.Data.Length);

            return new IhexImage(Records, (uint)Min, (uint)Span, Entry, Result);
        }

        private static bool TryParseRecord(string Line, out int Count, out ushort Address,
            out byte Type, out byte[] Payload)
        {
            Count = 0;
            Address = 0;
            Type = 0;
            Payload = null;

            if ((Line.Length < 11) || ((Line.Length & 1) == 0))
                return false;

            // ":" + count(2) + address(4) + type(2) + data(count*2) + checksum(2)
            if (!TryHexByte(Line, 1, out var Length))
                return false;

            if (Line.Length != 1 + 2 + 4 + 2 + Length * 2 + 2)
                return false;

            Count = Length;

            if (!TryHexByte(Line, 3, out var Ah) || !TryHexByte(Line, 5, out var Al))
                return false;
            Address = (ushort)((Ah << 8) | Al);

            if (!TryHexByte(Line, 7, out Type))
                return false;

            Payload = new byte[Length];
            var Sum = Length + Ah + Al + Type;

            for (int I = 0; I < Length; I++)
            {
                if (!TryHexByte(Line, 9 + I * 2, out var Value))
                    return false;

                Payload[I] = Value;
                Sum += Value;
            }

            if (!TryHexByte(Line, 9 + Length * 2, out var Checksum))
                return false;

            Sum += Checksum;
            return (Sum & 0xFF) == 0;
        }

        private static bool TryHexByte(string Text, int Offset, out byte Value)
        {
            Value = 0;
            if (Offset + 2 > Text.Length)
                return false;

            var Hi = HexDigit(Text[Offset]);
            var Lo = HexDigit(Text[Offset + 1]);
            if ((Hi < 0) || (Lo < 0))
                return false;

            Value = (byte)((Hi << 4) | Lo);
            return true;
        }

        private static int HexDigit(char C)
        {
            if ((C >= '0') && (C <= '9')) return C - '0';
            if ((C >= 'a') && (C <= 'f')) return C - 'a' + 10;
            if ((C >= 'A') && (C <= 'F')) return C - 'A' + 10;
            return -1;
        }
    }
}
