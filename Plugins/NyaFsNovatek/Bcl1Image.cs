using NyaFs.ImageFormat;
using System;

namespace NyaFsNovatek
{
    /// <summary>
    /// Novatek BCL1 camera firmware (`BCL1` magic). The payload is compressed with
    /// the "Mona LZ" algorithm; the decompressed stream contains firmware code
    /// plus embedded JPEG/AVI assets.
    ///
    /// Header (big-endian): `u16 checksum`, `u16 algorithm`, `u32 uncompressed`,
    /// `u32 compressed`; payload starts at 0x10. Based on keowu/sjcam's
    /// `novatek_bcl1` parser and `LZ_Uncompress`. Read-only.
    /// </summary>
    public sealed class Bcl1Image
    {
        public const int HeaderSize = 0x10;
        public const int MaxUncompressed = 512 * 1024 * 1024;

        private static readonly byte[] Magic = { (byte)'B', (byte)'C', (byte)'L', (byte)'1' };

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly ushort Checksum;
        public readonly ushort Algorithm;
        public readonly uint UncompressedSize;
        public readonly uint CompressedSize;
        public readonly long PayloadOffset = HeaderSize;

        private byte[] Decompressed;
        private bool DecompressedTried;
        private readonly object CacheLock = new object();

        private Bcl1Image(ImageData Raw, ushort Checksum, ushort Algorithm,
            uint UncompressedSize, uint CompressedSize)
        {
            this.Raw = Raw;
            this.Checksum = Checksum;
            this.Algorithm = Algorithm;
            this.UncompressedSize = UncompressedSize;
            this.CompressedSize = CompressedSize;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static Bcl1Image TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + 1))
                return null;

            var Header = Data.ReadArray(0, HeaderSize);
            for (var I = 0; I < Magic.Length; I++)
                if (Header[I] != Magic[I])
                    return null;

            var Checksum = ReadBe16(Header, 4);
            var Algorithm = ReadBe16(Header, 6);
            var Uncompressed = ReadBe32(Header, 8);
            var Compressed = ReadBe32(Header, 12);

            if ((Uncompressed == 0) || (Uncompressed > MaxUncompressed) ||
                (Compressed == 0) || (Compressed > Data.Length - HeaderSize))
                return null;

            return new Bcl1Image(Data, Checksum, Algorithm, Uncompressed, Compressed);
        }

        /// <summary>
        /// Decompresses the payload with the Novatek "Mona LZ" algorithm.
        /// Cached per source image.
        /// </summary>
        public byte[] Decompress()
        {
            lock (CacheLock)
            {
                if (DecompressedTried)
                    return Decompressed;
                DecompressedTried = true;

                var Compressed = Raw.ReadArray(PayloadOffset, CompressedSize);
                var Output = new byte[UncompressedSize];
                if (Compressed.Length == 0)
                    return null;

                var Escape = Compressed[0];
                var Src = 1;
                var Dst = 0;

                while ((Src < Compressed.Length) && (Dst < Output.Length))
                {
                    var B = Compressed[Src++];
                    if (B != Escape)
                    {
                        Output[Dst++] = B;
                        continue;
                    }

                    if ((Src < Compressed.Length) && (Compressed[Src] != 0))
                    {
                        var MatchLength = ReadVarSize(Compressed, ref Src);
                        var MatchDistance = ReadVarSize(Compressed, ref Src);

                        for (var I = 0; (I < MatchLength) && (Dst < Output.Length); I++)
                        {
                            var Source = Dst - MatchDistance;
                            Output[Dst++] = (Source >= 0 && Source < Dst) ? Output[Source] : (byte)0;
                        }
                    }
                    else
                    {
                        Output[Dst++] = Escape;
                        Src++; // skip the zero byte
                    }
                }

                if (Dst != Output.Length)
                    Array.Resize(ref Output, Dst);

                Decompressed = Output;
                return Decompressed;
            }
        }

        private static int ReadVarSize(byte[] Data, ref int Offset)
        {
            var Value = 0;
            while (Offset < Data.Length)
            {
                var B = Data[Offset++];
                Value = (Value << 7) | (B & 0x7F);
                if ((B & 0x80) == 0)
                    break;
            }
            return Value;
        }

        private static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
    }
}
