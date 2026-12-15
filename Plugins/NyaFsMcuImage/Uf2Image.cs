using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;

namespace NyaFsMcuImage
{
    /// <summary>
    /// UF2 (USB Flashing Format) container: a sequence of 512-byte blocks, each
    /// carrying a payload chunk and the target flash address. Used by MCU
    /// bootloaders (RP2040, SAMD, nRF, ...).
    /// </summary>
    public sealed class Uf2Image
    {
        public const int BlockSize = 512;
        public const int MaxPayload = 476;

        public const uint MagicStart0 = 0x0A324655; // "UF2\n"
        public const uint MagicStart1 = 0x9E5D5157;
        public const uint MagicEnd = 0x0AB16F30;

        public const uint FlagNotMainFlash = 0x00000001;
        public const uint FlagFileContainer = 0x00000002;
        public const uint FlagFamilyPresent = 0x00001000;
        public const uint FlagMd5Present = 0x00002000;
        public const uint FlagExtensionTags = 0x00004000;

        /// <summary>Maximum address span assembled into one payload (safety limit).</summary>
        private const long MaxSpan = 64L * 1024 * 1024;

        public readonly int Blocks;
        public readonly uint Base;
        public readonly uint Size;
        public readonly uint Flags;
        public readonly uint Family;
        public readonly bool HasFamily;
        public readonly byte[] Md5;
        public readonly byte[] Data;

        private Uf2Image(int Blocks, uint Base, uint Size, uint Flags, uint Family, bool HasFamily,
            byte[] Md5, byte[] Data)
        {
            this.Blocks = Blocks;
            this.Base = Base;
            this.Size = Size;
            this.Flags = Flags;
            this.Family = Family;
            this.HasFamily = HasFamily;
            this.Md5 = Md5;
            this.Data = Data;
        }

        public static bool Detect(ImageData Image)
        {
            if ((Image == null) || (Image.Length < BlockSize))
                return false;

            if ((Image.ReadUInt32(0) != MagicStart0) || (Image.ReadUInt32(4) != MagicStart1) ||
                (Image.ReadUInt32(BlockSize - 4) != MagicEnd))
                return false;

            var Payload = Image.ReadUInt32(16);
            return Payload <= MaxPayload;
        }

        public static Uf2Image TryParse(ImageData Image)
        {
            if (!Detect(Image))
                return null;

            if (Image.Length > Int32.MaxValue)
                return null;

            var Bytes = Image.ReadArray(0, Image.Length);
            var Count = Bytes.Length / BlockSize;
            var Chunks = new List<(uint Address, byte[] Payload)>();
            var Flags = 0u;
            var Family = 0u;
            var HasFamily = false;
            byte[] Md5 = null;

            for (int I = 0; I < Count; I++)
            {
                var Off = I * BlockSize;
                if ((ReadU32(Bytes, Off) != MagicStart0) ||
                    (ReadU32(Bytes, Off + 4) != MagicStart1) ||
                    (ReadU32(Bytes, Off + BlockSize - 4) != MagicEnd))
                {
                    if (I == 0)
                        return null;

                    break;
                }

                var BlockFlags = ReadU32(Bytes, Off + 8);
                var Target = ReadU32(Bytes, Off + 12);
                var PayloadSize = ReadU32(Bytes, Off + 16);
                var FamilyOrSize = ReadU32(Bytes, Off + 28);

                if (PayloadSize > MaxPayload)
                    return null;

                Flags |= BlockFlags;
                if (!HasFamily && ((BlockFlags & FlagFamilyPresent) != 0))
                {
                    Family = FamilyOrSize;
                    HasFamily = true;
                }

                if (PayloadSize == 0)
                    continue;

                var Payload = new byte[PayloadSize];
                Array.Copy(Bytes, Off + 32, Payload, 0, PayloadSize);

                if ((BlockFlags & FlagMd5Present) != 0)
                    Md5 = Payload;

                Chunks.Add((Target, Payload));
            }

            if (Chunks.Count == 0)
                return null;

            long Min = long.MaxValue;
            long Max = 0;

            foreach (var C in Chunks)
            {
                var End = (long)C.Address + C.Payload.Length;
                Min = Math.Min(Min, C.Address);
                Max = Math.Max(Max, End);
            }

            var Span = Max - Min;
            if ((Span <= 0) || (Span > MaxSpan) || (Min > UInt32.MaxValue) || (Max > UInt32.MaxValue))
                return null;

            var Result = new byte[Span];
            for (int I = 0; I < Result.Length; I++)
                Result[I] = 0xFF;

            foreach (var C in Chunks)
                Array.Copy(C.Payload, 0, Result, (long)C.Address - Min, C.Payload.Length);

            return new Uf2Image(Chunks.Count, (uint)Min, (uint)Span, Flags, Family, HasFamily, Md5, Result);
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
