using System;
using System.Text;

namespace NyaFsAnjoy
{
    /// <summary>
    /// Anjvision / Anjoy camera firmware (`ANJOY888`).
    ///
    /// Outer header (little-endian):
    ///   char magic[8] = "ANJOY888"
    ///   u32 checksum   (vendor checksum; algorithm not fully identified)
    ///   u32 total_size (whole file)
    ///
    /// Inner layout (from offset 16):
    ///   u32 version          (3 in every known sample)
    ///   u32 kernel_offset    (absolute, always 0x614: 16 + 0x604 info block)
    ///   u32 kernel_size      (uImage header + data)
    ///   u32 kernel_crc32     (standard reflected CRC32 over the kernel)
    ///   char model[]         ("FH8852V200_LINUX", "MSTAR_I6_LINUX_3..."), NUL padded
    ///   ... zeros up to kernel_offset ...
    ///   kernel  (legacy uImage)
    ///   rootfs  (SquashFS, starts right after the kernel; the file is zero padded)
    ///
    /// Reference: OpenIPC `python-anjoy` `anjoy/firmware.py` (header TBC there);
    /// layout verified on FCA30, MC300E12.5 and MC500L releases.
    /// </summary>
    public sealed class AnjoyImage
    {
        public const int OuterHeaderSize = 16;
        public const int InfoHeaderSize = 16;
        public const ulong Magic = 0x383838594F4A4E41; // "ANJOY888"
        public const long MaxSize = 512L * 1024 * 1024;

        public readonly uint Checksum;
        public readonly uint TotalSize;
        public readonly uint Version;
        public readonly uint KernelOffset;
        public readonly uint KernelSize;
        public readonly uint KernelCrc;
        public readonly string Model;

        public long RootfsOffset => KernelOffset + KernelSize;
        public long RootfsLength => TotalSize - RootfsOffset;

        private AnjoyImage(uint Checksum, uint TotalSize, uint Version, uint KernelOffset,
            uint KernelSize, uint KernelCrc, string Model)
        {
            this.Checksum = Checksum;
            this.TotalSize = TotalSize;
            this.Version = Version;
            this.KernelOffset = KernelOffset;
            this.KernelSize = KernelSize;
            this.KernelCrc = KernelCrc;
            this.Model = Model;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static AnjoyImage TryParse(byte[] Data, long TotalLength = -1)
        {
            if (TotalLength < 0)
                TotalLength = (Data == null) ? 0 : Data.Length;

            if ((Data == null) || (Data.Length < OuterHeaderSize) || (TotalLength < OuterHeaderSize + 32) ||
                (TotalLength > MaxSize))
                return null;

            if (ReadU64(Data, 0) != Magic)
                return null;

            var Checksum = ReadU32(Data, 8);
            var TotalSize = ReadU32(Data, 12);
            if ((TotalSize < OuterHeaderSize + 32) || (TotalSize > TotalLength))
                return null;

            var P = OuterHeaderSize;
            var Version = ReadU32(Data, P);
            var KernelOffset = ReadU32(Data, P + 4);
            var KernelSize = ReadU32(Data, P + 8);
            var KernelCrc = ReadU32(Data, P + 12);

            // The kernel starts after the info block (16-byte prefix + 0x604 bytes
            // of model/zero padding in the known samples), inside the file.
            if ((KernelOffset < OuterHeaderSize + InfoHeaderSize) || (KernelOffset > TotalSize))
                return null;
            if ((KernelSize == 0) || ((long)KernelOffset + KernelSize >= TotalSize))
                return null;

            // Model string starts right after the info header, NUL terminated.
            var Model = ReadString(Data, P + InfoHeaderSize, (int)Math.Min(KernelOffset - (P + InfoHeaderSize), 128));
            if (!IsPrintable(Model))
                return null;

            return new AnjoyImage(Checksum, TotalSize, Version, KernelOffset, KernelSize, KernelCrc, Model);
        }

        /// <summary>Standard reflected CRC32 (poly 0xEDB88320), init/xor 0xFFFFFFFF.</summary>
        public static uint Crc32(byte[] Data, long Offset, long Length)
        {
            var Crc = 0xFFFFFFFFu;
            var End = Math.Min(Data.Length, Offset + Length);

            for (var I = (int)Offset; I < End; I++)
                Crc = Table[(Crc ^ Data[I]) & 0xFF] ^ (Crc >> 8);

            return Crc ^ 0xFFFFFFFFu;
        }

        private static uint[] Table;

        private static uint[] BuildTable()
        {
            var Result = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                var C = I;
                for (var Bit = 0; Bit < 8; Bit++)
                    C = ((C & 1) != 0) ? (0xEDB88320u ^ (C >> 1)) : (C >> 1);
                Result[I] = C;
            }
            return Result;
        }

        private static string ReadString(byte[] Data, int Offset, int Length)
        {
            var End = Offset;
            var Limit = Math.Min(Data.Length, Offset + Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static bool IsPrintable(string Value)
        {
            if (Value.Length == 0)
                return false;
            foreach (var Symbol in Value)
                if ((Symbol < 0x20) || (Symbol > 0x7E))
                    return false;
            return true;
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ulong ReadU64(byte[] Data, int Offset) =>
            (ulong)ReadU32(Data, Offset) | ((ulong)ReadU32(Data, Offset + 4) << 32);

        static AnjoyImage()
        {
            Table = BuildTable();
        }
    }
}
