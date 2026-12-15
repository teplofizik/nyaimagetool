using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;

namespace NyaFsTpLinkEn75xx
{
    /// <summary>
    /// TP-Link / EcoNet EN75xx (TrendChip) DSL/GPON firmware. The container starts
    /// with the magic <c>03 00 00 03</c> and stores two LZMA streams (a small boot
    /// stage and the kernel) followed by a SquashFS 4.0 root filesystem.
    /// Payloads are plaintext; only the header is vendor-specific.
    /// Read-only.
    /// </summary>
    public sealed class TpLinkEn75xxImage
    {
        public const uint Magic = 0x03000003;
        private const long MinSize = 4L * 1024 * 1024;
        private const long MaxKernel = 64L * 1024 * 1024;

        public sealed class Partition
        {
            public readonly string Name;
            public readonly long Offset;
            public readonly long Size;
            public readonly string Type;
            public readonly ImageKind Kind;

            public Partition(string Name, long Offset, long Size, string Type, ImageKind Kind)
            {
                this.Name = Name;
                this.Offset = Offset;
                this.Size = Size;
                this.Type = Type;
                this.Kind = Kind;
            }
        }

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly Partition[] Partitions;

        private TpLinkEn75xxImage(ImageData Raw, Partition[] Partitions)
        {
            this.Raw = Raw;
            this.Partitions = Partitions;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static TpLinkEn75xxImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < MinSize))
                return null;
            if (Data.ReadUInt32(0) != Magic)
                return null;

            byte[] Bytes;
            try { Bytes = Data.ReadArray(0, Data.Length); }
            catch { return null; }

            var Rootfs = FindSquashFs(Bytes, 0x10000, out var RootfsSize);
            if (Rootfs < 0)
                return null;

            var Kernels = FindLzma(Bytes, 0x100, Rootfs);
            if (Kernels.Count == 0)
                return null;

            var Parts = new List<Partition>();
            if (Kernels.Count >= 2)
            {
                Parts.Add(new Partition("boot", Kernels[0], Kernels[1] - Kernels[0], "lzma", ImageKind.Unknown));
                Parts.Add(new Partition("kernel", Kernels[1], Rootfs - Kernels[1], "kernel", ImageKind.Kernel));
            }
            else
            {
                Parts.Add(new Partition("kernel", Kernels[0], Rootfs - Kernels[0], "kernel", ImageKind.Kernel));
            }

            Parts.Add(new Partition("rootfs", Rootfs, RootfsSize, "filesystem", ImageKind.Unknown));
            return new TpLinkEn75xxImage(Data, Parts.ToArray());
        }

        private static List<long> FindLzma(byte[] Data, long Start, long End)
        {
            var Result = new List<long>();
            var Limit = Math.Min(End, Data.Length);

            for (var I = (int)Start; I + 13 <= Limit; I++)
            {
                if ((Data[I] != 0x5D) || (Data[I + 1] != 0x00) || (Data[I + 2] != 0x00))
                    continue;

                var Dictionary = (uint)(Data[I + 1] | (Data[I + 2] << 8) | (Data[I + 3] << 16) | (Data[I + 4] << 24));
                if ((Dictionary < 0x1000) || (Dictionary > 0x10000000))
                    continue;

                long Size = 0;
                for (var K = 0; K < 8; K++)
                    Size |= (long)Data[I + 5 + K] << (8 * K);

                if ((Size != -1) && ((Size <= 0) || (Size > MaxKernel)))
                    continue;

                // LZMA-alone range coder always starts with a zero byte.
                if (Data[I + 13] != 0x00)
                    continue;

                Result.Add(I);
                if (Result.Count >= 2)
                    break;
            }

            return Result;
        }

        private static long FindSquashFs(byte[] Data, long Start, out long Size)
        {
            Size = 0;

            for (var I = (int)Start; I + 0x60 <= Data.Length; I++)
            {
                if ((Data[I] != 0x68) || (Data[I + 1] != 0x73) ||
                    (Data[I + 2] != 0x71) || (Data[I + 3] != 0x73))
                    continue;

                var BlockLog = (ushort)(Data[I + 0x16] | (Data[I + 0x17] << 8));
                var Major = (ushort)(Data[I + 0x1C] | (Data[I + 0x1D] << 8));
                if ((Major != 4) || (BlockLog < 12) || (BlockLog > 20))
                    continue;

                ulong Used = 0;
                for (var K = 0; K < 8; K++)
                    Used |= (ulong)Data[I + 0x28 + K] << (8 * K);

                var Remaining = Data.Length - I;
                if ((Used == 0) || (Used > (ulong)Remaining))
                    continue;

                Size = (long)Used;
                return I;
            }

            return -1;
        }
    }
}
