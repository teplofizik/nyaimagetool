using System;

namespace NyaFsInstar
{
    /// <summary>
    /// INSTAR BNEG firmware (old uClinux IP cameras, e.g. IN-2905 v2).
    ///
    /// Little-endian, 20-byte header:
    ///   char magic[4] = "BNEG"
    ///   u32 major     (1)
    ///   u32 minor     (1)
    ///   u32 kernel_length
    ///   u32 rootfs_length
    ///
    /// followed directly by `kernel` and `rootfs`. In the IN-2905 v2 sample the
    /// kernel is a ZIP holding `linux.bin` (a bFLT uClinux executable) and the
    /// rootfs is a big-endian Linux ROMFS (`-rom1fs-`).
    ///
    /// Spec: binaryanalysis-ng `instar_bneg.ksy` (MIT), onekey-sec/unblob
    /// `handlers/archive/instar/bneg.py`.
    /// </summary>
    public sealed class BnegImage
    {
        public const int HeaderSize = 20;
        public const uint Magic = 0x47454E42; // "BNEG" little-endian
        public const long MaxSize = 512L * 1024 * 1024;

        public readonly uint Major;
        public readonly uint Minor;
        public readonly uint KernelLength;
        public readonly uint RootfsLength;

        public long KernelOffset => HeaderSize;
        public long RootfsOffset => HeaderSize + KernelLength;

        private BnegImage(uint Major, uint Minor, uint KernelLength, uint RootfsLength)
        {
            this.Major = Major;
            this.Minor = Minor;
            this.KernelLength = KernelLength;
            this.RootfsLength = RootfsLength;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static BnegImage TryParse(byte[] Data, long TotalLength = -1)
        {
            if (TotalLength < 0)
                TotalLength = (Data == null) ? 0 : Data.Length;

            if ((Data == null) || (Data.Length < HeaderSize) || (TotalLength < HeaderSize) || (TotalLength > MaxSize))
                return null;

            if (ReadU32(Data, 0) != Magic)
                return null;

            var Major = ReadU32(Data, 4);
            var Minor = ReadU32(Data, 8);
            var KernelLength = ReadU32(Data, 12);
            var RootfsLength = ReadU32(Data, 16);

            // Both payloads must be present and fit the file. The sample sums
            // exactly to EOF; a small trailer is tolerated.
            if ((KernelLength == 0) || (RootfsLength == 0))
                return null;
            if ((long)HeaderSize + KernelLength + RootfsLength > TotalLength)
                return null;

            // The only known revision is 1.1; do not claim unknown ones.
            if ((Major != 1) || (Minor != 1))
                return null;

            return new BnegImage(Major, Minor, KernelLength, RootfsLength);
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
