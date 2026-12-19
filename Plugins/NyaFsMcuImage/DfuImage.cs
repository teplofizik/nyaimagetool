using NyaFs.ImageFormat;
using System;

namespace NyaFsMcuImage
{
    /// <summary>
    /// DFU firmware container: standard 16-byte DFU 1.1 suffix (`UFD`, USB
    /// VID/PID/bcdDevice/bcdDFU + CRC32 without final XOR) and the 16-byte
    /// LPC43xx DFU prefix used by HackRF / Airspy tools:
    ///
    ///   1A 3F &lt;u16 blocks&gt; 00 00 00 00 00 00 00 00 FF FF FF FF
    ///   (or DA FF &lt;u16 blocks&gt; followed by twelve FF bytes)
    ///
    /// blocks = floor(payload size / 512) + 1. Examples: HackRF `.dfu`
    /// (LPC prefix + raw Cortex-M firmware + DFU suffix), PlutoSDR `.dfu`
    /// (FIT image + suffix), Airspy `.hdr` (LPC prefix + ARM firmware).
    /// </summary>
    public sealed class DfuImage
    {
        public sealed class Suffix
        {
            public ushort BcdDevice;
            public ushort IdProduct;
            public ushort IdVendor;
            public ushort BcdDfu;
            public uint StoredCrc;
            public uint CalculatedCrc;
        }

        public bool Correct { get; private set; }
        public bool HasSuffix { get; private set; }
        public bool HasLpcPrefix { get; private set; }
        public string LpcPrefixVariant { get; private set; }
        public ushort LpcBlocks { get; private set; }
        public Suffix SuffixInfo { get; private set; }
        public long PayloadOffset { get; private set; }
        public long PayloadSize { get; private set; }

        public string Layout
        {
            get
            {
                if (HasLpcPrefix && HasSuffix) return "lpc-dfu+suffix";
                if (HasLpcPrefix) return "lpc-dfu";
                return "dfu-suffix";
            }
        }

        private DfuImage()
        {
            Correct = true;
            LpcPrefixVariant = "";
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static DfuImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static DfuImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 16)
                return null;

            try
            {
                long Length = Image.Length;
                bool HasSuffix = false;
                Suffix Suffix = null;
                long End = Length;

                if (Length >= 16)
                {
                    var Tail = Image.ReadArray(Length - 16, 16);
                    int Sig = (Tail[8] == (byte)'U' && Tail[9] == (byte)'F' && Tail[10] == (byte)'D') ? 1 : 0;
                    if (Sig == 1)
                    {
                        if (Tail[11] != 16)
                            return null;

                        uint Stored = Le32(Tail, 12);
                        uint Calculated = Crc32Raw(Image, 0, Length - 4);
                        if (Stored != Calculated)
                            return null;

                        HasSuffix = true;
                        End = Length - 16;
                        Suffix = new Suffix
                        {
                            BcdDevice = (ushort)(Tail[0] | (Tail[1] << 8)),
                            IdProduct = (ushort)(Tail[2] | (Tail[3] << 8)),
                            IdVendor = (ushort)(Tail[4] | (Tail[5] << 8)),
                            BcdDfu = (ushort)(Tail[6] | (Tail[7] << 8)),
                            StoredCrc = Stored,
                            CalculatedCrc = Calculated
                        };
                    }
                }

                bool HasPrefix = false;
                string PrefixVariant = "";
                ushort Blocks = 0;
                long PayloadOffset = 0;
                long PayloadSize = End;

                if (End >= 16)
                {
                    var Head = Image.ReadArray(0, 16);
                    bool VariantA = Head[0] == 0x1A && Head[1] == 0x3F;
                    bool VariantB = Head[0] == 0xDA && Head[1] == 0xFF;
                    bool PatternOk = false;
                    if (VariantA)
                    {
                        PatternOk = true;
                        for (int I = 4; I < 12; I++)
                            if (Head[I] != 0) PatternOk = false;
                        for (int I = 12; I < 16; I++)
                            if (Head[I] != 0xFF) PatternOk = false;
                    }
                    else if (VariantB)
                    {
                        PatternOk = true;
                        for (int I = 4; I < 16; I++)
                            if (Head[I] != 0xFF) PatternOk = false;
                    }

                    if (PatternOk && End > 16)
                    {
                        uint Count = (uint)(Head[2] | (Head[3] << 8));
                        long Body = End - 16;
                        uint Expected = (uint)(Body / 512 + 1);
                        if (Count == Expected && Body > 0)
                        {
                            HasPrefix = true;
                            PrefixVariant = VariantA ? "1a3f" : "daff";
                            Blocks = (ushort)Count;
                            PayloadOffset = 16;
                            PayloadSize = Body;
                        }
                    }
                }

                if ((!HasSuffix && !HasPrefix) || PayloadSize <= 0)
                    return null;

                return new DfuImage
                {
                    HasSuffix = HasSuffix,
                    HasLpcPrefix = HasPrefix,
                    LpcPrefixVariant = PrefixVariant,
                    LpcBlocks = Blocks,
                    SuffixInfo = Suffix,
                    PayloadOffset = PayloadOffset,
                    PayloadSize = PayloadSize
                };
            }
            catch
            {
                return null;
            }
        }

        public static uint Crc32Raw(ImageData Image, long Offset, long Length)
        {
            uint Crc = 0xFFFFFFFFu;
            long Pos = Offset;
            long Remaining = Length;
            var Buffer = new byte[65536];

            while (Remaining > 0)
            {
                int Chunk = (int)Math.Min(Buffer.Length, Remaining);
                var Data = Image.ReadArray(Pos, Chunk);
                for (int I = 0; I < Chunk; I++)
                    Crc = Crc32Table[(Crc ^ Data[I]) & 0xFF] ^ (Crc >> 8);
                Pos += Chunk;
                Remaining -= Chunk;
            }

            return Crc;
        }

        private static readonly uint[] Crc32Table = BuildTable();

        private static uint[] BuildTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int J = 0; J < 8; J++)
                    C = (C & 1) != 0 ? (0xEDB88320u ^ (C >> 1)) : (C >> 1);
                Table[I] = C;
            }
            return Table;
        }

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
