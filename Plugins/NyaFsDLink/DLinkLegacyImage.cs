using NyaFs.ImageFormat;
using System;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link legacy container recognition:
    ///  - Ubicom firmware header (`fa 32 00 80`, DGL-4100/4300, DIR-628/635/855);
    ///  - old `D-Link_W` / `D-Link_D` / `D-Link_T` signed raw-code images;
    ///  - legacy signatures (`bb 59/d9 ef f9`, `DLA50`, `MfbeGmz`, `MTS0`,
    ///    `28 d3 c0 72`, `31 36 e7 78`);
    ///  - old ARJ-wrapped images containing `NML.ARJ` / `NML.MEM`.
    ///
    /// These are flat/opaque images (no filesystem container is exposed by the
    /// formats themselves), so the payload is returned verbatim. Read-only.
    /// </summary>
    public sealed class DLinkLegacyImage
    {
        public const int MaxImageSize = 64 * 1024 * 1024;
        public const int UbicomHeaderSize = 0x80;

        private static readonly byte[] UbicomMagic = { 0xFA, 0x32, 0x00, 0x80 };

        public readonly bool Correct;
        public readonly string Variant;
        public readonly string Signature;
        public readonly uint Checksum;
        public readonly uint ImageSize;
        public readonly int PayloadOffset;
        public readonly int PayloadSize;

        private DLinkLegacyImage(string Variant, string Signature, uint Checksum, uint ImageSize,
            int PayloadOffset, int PayloadSize)
        {
            this.Variant = Variant;
            this.Signature = Signature;
            this.Checksum = Checksum;
            this.ImageSize = ImageSize;
            this.PayloadOffset = PayloadOffset;
            this.PayloadSize = PayloadSize;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static DLinkLegacyImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 16) || (Data.Length > MaxImageSize))
                return null;

            var Head = Data.ReadArray(0, Math.Min(0x1000, Data.Length));

            if (Match(Head, 0, UbicomMagic))
            {
                if (Head.Length < UbicomHeaderSize)
                    return null;
                var Checksum = ReadBe32(Head, 12);
                var ImageSize = ReadBe32(Head, 0x18);
                if ((ImageSize < UbicomHeaderSize) || (ImageSize != Data.Length))
                    return null;
                return new DLinkLegacyImage("fa32", "fa 32 00 80", Checksum, ImageSize,
                    UbicomHeaderSize, (int)Data.Length - UbicomHeaderSize);
            }

            if (MatchText(Head, "D-Link_W"))
                return Whole("dlink-w", "D-Link_W", (int)Data.Length);
            if (MatchText(Head, "D-Link_D"))
                return Whole("dlink-d", "D-Link_D", (int)Data.Length);
            if (MatchText(Head, "D-Link_T"))
                return Whole("dlink-t", "D-Link_T", (int)Data.Length);

            if ((Head[0] == 0xBB) && ((Head[1] == 0x59) || (Head[1] == 0xD9)) &&
                (Head[2] == 0xEF) && (Head[3] == 0xF9))
                return Whole("legacy-bb", "bb " + Head[1].ToString("x2") + " ef f9", (int)Data.Length);

            if (MatchText(Head, "DLA50"))
                return Whole("dla50", "DLA50", (int)Data.Length);
            if (MatchText(Head, "MfbeGmz"))
                return Whole("mfbegmz", "MfbeGmz", (int)Data.Length);
            if (MatchText(Head, "MTS0"))
                return Whole("mts0", "MTS0", (int)Data.Length);
            if (Match(Head, 0, new byte[] { 0x28, 0xD3, 0xC0, 0x72 }))
                return Whole("legacy-28d3c072", "28 d3 c0 72", (int)Data.Length);
            if (Match(Head, 0, new byte[] { 0x31, 0x36, 0xE7, 0x78 }))
                return Whole("legacy-3136e778", "31 36 e7 78", (int)Data.Length);

            if ((Head[0] == 0x60) && (Head[1] == 0xEA) &&
                (Find(Head, Encoding.ASCII.GetBytes("NML.ARJ")) >= 0 ||
                 Find(Head, Encoding.ASCII.GetBytes("NML.MEM")) >= 0))
                return Whole("arj-nml", "60 ea (ARJ + NML)", (int)Data.Length);

            return null;
        }

        private static DLinkLegacyImage Whole(string Variant, string Signature, int Length) =>
            new DLinkLegacyImage(Variant, Signature, 0, 0, 0, Length);

        private static bool MatchText(byte[] Data, string Text)
        {
            var Bytes = Encoding.ASCII.GetBytes(Text);
            return Match(Data, 0, Bytes);
        }

        private static int Find(byte[] Data, byte[] Needle)
        {
            for (var I = 0; I + Needle.Length <= Data.Length; I++)
                if (Match(Data, I, Needle))
                    return I;
            return -1;
        }

        private static bool Match(byte[] Data, int Offset, byte[] Needle)
        {
            if ((Data == null) || (Offset < 0) || (Offset + Needle.Length > Data.Length))
                return false;
            for (var I = 0; I < Needle.Length; I++)
                if (Data[Offset + I] != Needle[I])
                    return false;
            return true;
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
