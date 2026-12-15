using NyaFs.ImageFormat.Compressors;
using System;

namespace NyaFsAndroid
{
    /// <summary>
    /// D-Link DWR-956 release image: an LZMA-alone kernel payload followed by a
    /// raw SquashFS rootfs. Used by the files published on support.d-link.ru.
    /// </summary>
    public sealed class Dwr956Image
    {
        private static readonly byte[] LzmaMagic = { 0x5D, 0x00, 0x00, 0x80, 0x00 };
        private static readonly byte[][] SquashFsMagics =
        {
            new byte[] { (byte)'h', (byte)'s', (byte)'q', (byte)'s' },
            new byte[] { (byte)'s', (byte)'q', (byte)'s', (byte)'h' }
        };

        public readonly bool Correct;
        public readonly byte[] Kernel;
        public readonly byte[] Rootfs;
        public readonly long RootfsOffset;

        private Dwr956Image(byte[] Kernel, byte[] Rootfs, long RootfsOffset)
        {
            this.Kernel = Kernel;
            this.Rootfs = Rootfs;
            this.RootfsOffset = RootfsOffset;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static Dwr956Image TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 0x1000))
                return null;
            for (var I = 0; I < LzmaMagic.Length; I++)
                if (Data[I] != LzmaMagic[I])
                    return null;

            var Rootfs = FindSquashFs(Data, 0x10000);
            if (Rootfs < 0)
                return null;

            byte[] Kernel;
            try
            {
                Kernel = Lzma.Decompress(Data);
            }
            catch
            {
                return null;
            }
            if ((Kernel == null) || (Kernel.Length == 0))
                return null;

            var Root = new byte[Data.Length - Rootfs];
            Buffer.BlockCopy(Data, Rootfs, Root, 0, Root.Length);
            return new Dwr956Image(Kernel, Root, Rootfs);
        }

        private static int FindSquashFs(byte[] Data, int Start)
        {
            for (var I = Start; I + 68 <= Data.Length; I++)
            {
                foreach (var Magic in SquashFsMagics)
                {
                    var Match = true;
                    for (var K = 0; K < Magic.Length; K++)
                        if (Data[I + K] != Magic[K])
                        {
                            Match = false;
                            break;
                        }
                    if (Match)
                        return I;
                }
            }
            return -1;
        }
    }
}
