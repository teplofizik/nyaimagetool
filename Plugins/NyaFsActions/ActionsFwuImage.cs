using NyaFs.ImageFormat;
using System;

namespace NyaFsActions
{
    /// <summary>
    /// Actions FWU firmware update container (`fwimage.upg`, Micca N7/N8/N10,
    /// M123A-M and M1503ZM-PF photo frames).
    ///
    ///   0x00  signature 11 22 33 44 55 66 77 88 99 AA BB CC DD EE FF 75
    ///   0x10  u32 firmware size (multiple of block size)
    ///   0x14  u32 block size (512)
    ///   0x18  u8  crypto version (e.g. 0x7e = ATJ227X/ATJ2127 v3)
    ///   0x19  u8  variant (0xe1 for 0x7e, 0xd0 for 0x0d/0x0e)
    ///   0x1A  signature2[16] (version descriptor)
    ///   0x200 encrypted update blocks (plaintext after vendor FWU decode)
    ///
    /// The payload is vendor-encrypted; this reader validates and reports the
    /// container header and exposes the encrypted body only as metadata.
    /// </summary>
    public sealed class ActionsFwuImage
    {
        public static readonly byte[] Signature = new byte[]
        {
            0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88,
            0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x75
        };

        public bool Correct { get; private set; }
        public uint FirmwareSize { get; private set; }
        public uint BlockSize { get; private set; }
        public uint Blocks { get; private set; }
        public byte Version { get; private set; }
        public byte Variant { get; private set; }
        public byte[] Signature2 { get; private set; }
        public long PayloadOffset { get; private set; }
        public long TrailingBytes { get; private set; }
        public string CryptoVariant { get; private set; }

        private ActionsFwuImage()
        {
            Correct = true;
            Signature2 = Array.Empty<byte>();
            CryptoVariant = "unknown";
        }

        public static bool Detect(ImageData Image) => TryParse(Image) != null;

        public static ActionsFwuImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static ActionsFwuImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 0x200)
                return null;

            try
            {
                var Head = Image.ReadArray(0, 0x2A);
                for (int I = 0; I < Signature.Length; I++)
                    if (Head[I] != Signature[I])
                        return null;

                uint FirmwareSize = Le32(Head, 0x10);
                uint BlockSize = Le32(Head, 0x14);
                byte Version = Head[0x18];
                byte Variant = Head[0x19];
                if (BlockSize < 512 || BlockSize > 65536 || (BlockSize & (BlockSize - 1)) != 0)
                    return null;
                if (FirmwareSize == 0 || FirmwareSize % BlockSize != 0)
                    return null;
                if ((long)BlockSize + FirmwareSize > Image.Length)
                    return null;

                var Sig2 = new byte[16];
                Array.Copy(Head, 0x1A, Sig2, 0, 16);

                string Family = Version switch
                {
                    0x7E => "ATJ227X/ATJ2127 v3",
                    0x0D => "ATJ213x v1",
                    0x0E => "ATJ213x v2",
                    _ => $"version 0x{Version:x2}"
                };

                return new ActionsFwuImage
                {
                    FirmwareSize = FirmwareSize,
                    BlockSize = BlockSize,
                    Blocks = FirmwareSize / BlockSize,
                    Version = Version,
                    Variant = Variant,
                    Signature2 = Sig2,
                    PayloadOffset = BlockSize,
                    TrailingBytes = Image.Length - ((long)BlockSize + FirmwareSize),
                    CryptoVariant = Family
                };
            }
            catch
            {
                return null;
            }
        }

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
