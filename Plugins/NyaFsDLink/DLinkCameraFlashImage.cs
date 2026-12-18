using NyaFs.ImageFormat.Compressors;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link DCS-93x / Trendnet TV-IP55x/65x SPI flash firmware image.
    /// The 8 MiB flash dump starts with a uImage named "SPI Flash Image"
    /// (U-Boot payload, uncompressed), followed by a second LZMA-compressed
    /// kernel uImage ("Linux Kernel Image"). Inside the decompressed kernel
    /// data, at an aligned boundary, there is an LZMA-alone compressed newc
    /// CPIO rootfs. Public unpacker: dose.0wnz.at/ipcams/unp_fw_DSC93x.sh.
    /// </summary>
    public sealed class DLinkCameraFlashImage
    {
        public const uint UImageMagic = 0x27051956;
        public const int UImageHeaderSize = 64;
        public const int IImageCompLzma = 3;
        public const int UImageTypeKernel = 2;

        public sealed class Partition
        {
            public int Offset;
            public int Size;
            public int TotalSize;
            public byte Type;
            public byte Compression;
            public string Name;
            public byte[] Content;
        }

        public readonly bool Correct;
        public readonly Partition[] Partitions;
        public readonly Partition Bootloader;
        public readonly Partition Kernel;
        public readonly byte[] Rootfs;

        private DLinkCameraFlashImage(Partition[] Partitions, Partition Bootloader,
            Partition Kernel, byte[] Rootfs)
        {
            this.Partitions = Partitions;
            this.Bootloader = Bootloader;
            this.Kernel = Kernel;
            this.Rootfs = Rootfs;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static DLinkCameraFlashImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < UImageHeaderSize * 2) || (Data.Length > (64 << 20)))
                return null;
            if (ReadBe32(Data, 0) != UImageMagic)
                return null;

            var Parts = new List<Partition>();
            var Position = 0;
            while (Position + UImageHeaderSize <= Data.Length)
            {
                var Found = FindUImage(Data, Position);
                if (Found < 0)
                    break;

                var Size = ReadBe32(Data, Found + 12);
                if ((Size == 0) || ((ulong)Found + UImageHeaderSize + Size > (ulong)Data.Length))
                    break;

                var Name = ReadName(Data, Found + 32, 32);
                if (Name == null)
                    break;

                var Total = UImageHeaderSize + (int)Size;
                var Content = new byte[Total];
                Buffer.BlockCopy(Data, Found, Content, 0, Total);
                Parts.Add(new Partition
                {
                    Offset = Found,
                    Size = (int)Size,
                    TotalSize = Total,
                    Type = Data[Found + 30],
                    Compression = Data[Found + 31],
                    Name = Name,
                    Content = Content
                });
                Position = Found + Total;
            }

            if ((Parts.Count < 2) || (Parts[0].Offset != 0))
                return null;
            if (!Parts[0].Name.StartsWith("SPI Flash Image", StringComparison.Ordinal))
                return null;

            Partition Kernel = null;
            byte[] Rootfs = null;
            foreach (var Part in Parts)
            {
                if ((Part.Type != UImageTypeKernel) || (Part.Compression != IImageCompLzma))
                    continue;
                var KernelData = TryDecompressKernel(Data, Part);
                if (KernelData == null)
                    continue;
                var FoundRootfs = TryExtractRootfs(KernelData);
                if (FoundRootfs == null)
                    continue;
                Kernel = Part;
                Rootfs = FoundRootfs;
                break;
            }

            if ((Kernel == null) || (Rootfs == null))
                return null;

            return new DLinkCameraFlashImage(Parts.ToArray(), Parts[0], Kernel, Rootfs);
        }

        private static int FindUImage(byte[] Data, int Start)
        {
            for (var Pos = Start; Pos + UImageHeaderSize <= Data.Length; Pos += 4)
            {
                if (ReadBe32(Data, Pos) != UImageMagic)
                    continue;
                var Size = ReadBe32(Data, Pos + 12);
                if ((Size == 0) || ((ulong)Pos + UImageHeaderSize + Size > (ulong)Data.Length))
                    continue;
                if (ReadName(Data, Pos + 32, 32) == null)
                    continue;
                return Pos;
            }
            return -1;
        }

        private static byte[] TryDecompressKernel(byte[] Data, Partition Part)
        {
            try
            {
                var Payload = new byte[Part.Size];
                Buffer.BlockCopy(Data, Part.Offset + UImageHeaderSize, Payload, 0, Part.Size);
                return Lzma.Decompress(Payload);
            }
            catch
            {
                return null;
            }
        }

        private static byte[] TryExtractRootfs(byte[] KernelData)
        {
            if (KernelData.Length < 19)
                return null;

            for (var Pos = 0; Pos + 15 <= KernelData.Length; Pos += 4)
            {
                if (KernelData[Pos] > 224)
                    continue;
                var Dictionary = (uint)(KernelData[Pos + 1] | (KernelData[Pos + 2] << 8) |
                    (KernelData[Pos + 3] << 16) | (KernelData[Pos + 4] << 24));
                if ((Dictionary < 4096) || (Dictionary > 0x04000000))
                    continue;
                var OutSize = ReadLe64(KernelData, Pos + 5);
                if ((OutSize == 0) || (OutSize == UInt64.MaxValue) || (OutSize > (64 << 20)))
                    continue;

                var Stream = new byte[KernelData.Length - Pos];
                Buffer.BlockCopy(KernelData, Pos, Stream, 0, Stream.Length);
                try
                {
                    var Decoded = Lzma.Decompress(Stream);
                    if ((Decoded != null) && StartsWithCpioNewc(Decoded))
                        return Decoded;
                }
                catch
                {
                }
            }
            return null;
        }

        private static bool StartsWithCpioNewc(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 6))
                return false;
            return Data[0] == (byte)'0' && Data[1] == (byte)'7' && Data[2] == (byte)'0' &&
                Data[3] == (byte)'7' && Data[4] == (byte)'0' && Data[5] == (byte)'1';
        }

        private static string ReadName(byte[] Data, int Offset, int Length)
        {
            var Builder = new StringBuilder();
            for (var I = 0; I < Length; I++)
            {
                var C = Data[Offset + I];
                if (C == 0)
                    break;
                if ((C < 0x20) || (C > 0x7E))
                    return null;
                Builder.Append((char)C);
            }
            return Builder.ToString();
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];

        private static ulong ReadLe64(byte[] Data, int Offset)
        {
            ulong Value = 0;
            for (var I = 0; I < 8; I++)
                Value |= (ulong)Data[Offset + I] << (8 * I);
            return Value;
        }
    }
}
