using System;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// D-Link DWR-921 release image: legacy uImage (kernel, optionally LZMA)
    /// followed by a raw SquashFS rootfs.
    /// </summary>
    public sealed class Dwr921Image
    {
        public const int HeaderSize = 64;
        public const uint Magic = 0x27051956;
        private static readonly byte[] SquashFsMagic = { (byte)'h', (byte)'s', (byte)'q', (byte)'s' };

        public readonly bool Correct;
        public readonly string Name;
        public readonly uint PayloadSize;
        public readonly uint LoadAddress;
        public readonly uint EntryPoint;
        public readonly byte ImageCompression;
        public readonly byte[] KernelImage;
        public readonly byte[] Rootfs;
        public readonly long RootfsOffset;

        private Dwr921Image(string Name, uint PayloadSize, uint LoadAddress, uint EntryPoint,
            byte ImageCompression, byte[] KernelImage, byte[] Rootfs, long RootfsOffset)
        {
            this.Name = Name;
            this.PayloadSize = PayloadSize;
            this.LoadAddress = LoadAddress;
            this.EntryPoint = EntryPoint;
            this.ImageCompression = ImageCompression;
            this.KernelImage = KernelImage;
            this.Rootfs = Rootfs;
            this.RootfsOffset = RootfsOffset;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static Dwr921Image TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + 64))
                return null;
            if (ReadBe32(Data, 0) != Magic)
                return null;

            var Size = ReadBe32(Data, 12);
            var Load = ReadBe32(Data, 16);
            var Entry = ReadBe32(Data, 20);
            var Compression = Data[31];
            var Name = ReadName(Data, 32);
            if (String.IsNullOrEmpty(Name) || !Name.Contains("DWR_921", StringComparison.OrdinalIgnoreCase))
                return null;
            if ((Size == 0) || ((ulong)HeaderSize + Size > (ulong)Data.Length))
                return null;

            var PayloadEnd = (long)HeaderSize + Size;
            var Rootfs = FindSquashFs(Data, (int)Math.Min(PayloadEnd, Data.Length));
            if (Rootfs < 0)
                return null;

            var Kernel = new byte[PayloadEnd];
            Buffer.BlockCopy(Data, 0, Kernel, 0, (int)PayloadEnd);
            var Root = new byte[Data.Length - Rootfs];
            Buffer.BlockCopy(Data, Rootfs, Root, 0, Root.Length);
            return new Dwr921Image(Name, Size, Load, Entry, Compression, Kernel, Root, Rootfs);
        }

        public string CompressionName
        {
            get
            {
                switch (ImageCompression)
                {
                    case 0: return "none";
                    case 1: return "gzip";
                    case 2: return "bzip2";
                    case 3: return "lzma";
                    case 4: return "lzo";
                    case 5: return "lz4";
                    case 6: return "zstd";
                    default: return "0x" + ImageCompression.ToString("x2");
                }
            }
        }

        private static string ReadName(byte[] Data, int Offset)
        {
            var End = Offset;
            while ((End < Offset + 32) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static int FindSquashFs(byte[] Data, int Start)
        {
            for (var I = Start; I + SquashFsMagic.Length + 64 <= Data.Length; I++)
            {
                var Match = true;
                for (var K = 0; K < SquashFsMagic.Length; K++)
                    if (Data[I + K] != SquashFsMagic[K])
                    {
                        Match = false;
                        break;
                    }
                if (Match)
                    return I;
            }
            return -1;
        }

        private static uint ReadBe32(byte[] Data, long Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
