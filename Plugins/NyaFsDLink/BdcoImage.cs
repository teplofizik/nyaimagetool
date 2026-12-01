using System;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link/BDCOM "BDCO" firmware container used by the DI-1750, DI-2630 and
    /// DI-3660 routers (BD3700/BD5000 boards).
    ///
    /// Layout (all fields big-endian):
    ///   0x00  "BDCO"
    ///   0x04  u32 version (1)
    ///   0x08  u32 0x6004      // compressed block size + 4
    ///   0x0C  u32 0x6000      // block size
    ///   0x10  u32 payload size
    ///   0x14  u32 header size (0x840), payload starts here
    ///   0x18  16 bytes        // digest of the unpacked image
    ///   0x28  8 bytes zero
    ///   0x30  2064-byte block
    ///   header size .. EOF    // vendor-compressed payload
    ///
    /// The payload is not a standard container: no gzip/xz/LZMA/LZO/FastLZ/LZ4/
    /// LZSS/LZJB/LZNT1 stream matches, yet readable strings survive, so it is an
    /// LZ-style codec that keeps literals raw. The payload is exposed verbatim.
    /// </summary>
    public sealed class BdcoImage
    {
        public const int HeaderMinSize = 0x30;
        public const int DigestSize = 16;

        private static readonly byte[] Magic = { (byte)'B', (byte)'D', (byte)'C', (byte)'O' };

        public readonly bool Correct;
        public readonly byte[] Raw;
        public readonly uint Version;
        public readonly uint BlockSize;
        public readonly uint BlockSizeWithHeader;
        public readonly int HeaderSize;
        public readonly int PayloadOffset;
        public readonly int PayloadSize;
        public readonly string VersionTag;
        public readonly string Firmware;

        private BdcoImage(byte[] Raw, uint Version, uint BlockSize, uint BlockSizeWithHeader,
            int HeaderSize, int PayloadSize, string VersionTag, string Firmware)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.BlockSize = BlockSize;
            this.BlockSizeWithHeader = BlockSizeWithHeader;
            this.HeaderSize = HeaderSize;
            this.PayloadOffset = HeaderSize;
            this.PayloadSize = PayloadSize;
            this.VersionTag = VersionTag;
            this.Firmware = Firmware;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static BdcoImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderMinSize + 0x100))
                return null;
            if (!MatchAt(Data, 0, Magic))
                return null;

            var Version = ReadBe32(Data, 4);
            var BlockSizeWithHeader = ReadBe32(Data, 8);
            var BlockSize = ReadBe32(Data, 12);
            var PayloadSize = ReadBe32(Data, 0x10);
            var HeaderSize = ReadBe32(Data, 0x14);

            if ((Version == 0) || (Version > 0x100))
                return null;
            if ((BlockSize < 0x1000) || (BlockSize > 0x100000))
                return null;
            if ((HeaderSize < HeaderMinSize) || (HeaderSize > 0x10000))
                return null;
            if (PayloadSize == 0)
                return null;

            var Declared = (long)HeaderSize + PayloadSize;
            if (Declared > Data.Length)
                return null;
            if (Declared < Data.Length)
            {
                // Allow trailing zero padding only.
                for (var I = Declared; I < Data.Length; I++)
                    if (Data[I] != 0)
                        return null;
            }

            var Builder = new StringBuilder(DigestSize * 2);
            for (var I = 0; I < DigestSize; I++)
                Builder.Append(Data[0x18 + I].ToString("x2"));

            // 0x18..0x28 is a firmware version tag, not a digest:
            //   F1 <minor> <patch> <release letter> <build...>
            // e.g. F1 03 01 53 = "1.3.1S", F1 03 01 4C = "1.3.1L".
            string Firmware = null;
            if ((Data[0x18] == 0xF1) && (Data[0x19] <= 99) && (Data[0x1A] <= 99) &&
                (Data[0x1B] >= 0x20) && (Data[0x1B] <= 0x7E))
                Firmware = $"1.{Data[0x19]}.{Data[0x1A]}{(char)Data[0x1B]}";

            return new BdcoImage(Data, Version, BlockSize, BlockSizeWithHeader,
                (int)HeaderSize, (int)PayloadSize, Builder.ToString(), Firmware);
        }

        private static bool MatchAt(byte[] Data, int Offset, byte[] Value)
        {
            if ((Data == null) || (Offset < 0) || ((long)Offset + Value.Length > Data.Length))
                return false;
            for (var I = 0; I < Value.Length; I++)
                if (Data[Offset + I] != Value[I])
                    return false;
            return true;
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) | ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
