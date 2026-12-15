using NyaFs.ImageFormat;
using System;
using System.IO;
using System.IO.Compression;

namespace NyaFsVxWorks
{
    /// <summary>
    /// Old TP-Link VxWorks firmware update (TL-WR543G and similar): a vendor header
    /// (about 20 KiB) followed by a zlib stream. The decompressed application is a
    /// MIPS VxWorks image with an embedded MemFS web-resource container.
    /// Read-only.
    /// </summary>
    public sealed class VxWorksFirmware
    {
        private const long MaxApplication = 128L * 1024 * 1024;
        private const long ZlibScanLimit = 256 * 1024;

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly uint SizeField;
        public readonly long HeaderSize;
        public readonly long ZlibOffset;
        public readonly byte[] Application;
        public readonly long MemFsOffset;
        public readonly MemFsImage MemFs;

        private VxWorksFirmware(ImageData Raw, uint SizeField, long HeaderSize, long ZlibOffset,
            byte[] Application, long MemFsOffset, MemFsImage MemFs)
        {
            this.Raw = Raw;
            this.SizeField = SizeField;
            this.HeaderSize = HeaderSize;
            this.ZlibOffset = ZlibOffset;
            this.Application = Application;
            this.MemFsOffset = MemFsOffset;
            this.MemFs = MemFs;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static VxWorksFirmware TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 0x10000))
                return null;

            var SizeField = ReadBe32(Data.ReadArray(0, 4), 0);
            if ((SizeField <= 4) || (SizeField > Data.Length))
                return null;
            if (Data.Length - SizeField > 0x1000)
                return null;

            var Limit = Math.Min(Data.Length, ZlibScanLimit);
            var Head = Data.ReadArray(0, Limit);

            for (var I = 4; I + 2 < Head.Length; I++)
            {
                if (Head[I] != 0x78)
                    continue;
                if (!IsZlibHeader(Head[I], Head[I + 1]))
                    continue;

                var Application = TryDecompress(Data, I);
                if ((Application == null) || (Application.Length < 0x10000))
                    continue;

                var MemFs = MemFsImage.TryFind(Application, out var Offset);
                if (MemFs == null)
                    continue;

                return new VxWorksFirmware(Data, SizeField, I, I, Application, Offset, MemFs);
            }

            return null;
        }

        private static bool IsZlibHeader(byte Cmf, byte Flg)
        {
            if ((Cmf & 0x0F) != 8)
                return false;
            if ((Cmf >> 4) > 7)
                return false;
            return (((Cmf << 8) | Flg) % 31) == 0;
        }

        private static byte[] TryDecompress(ImageData Data, long Offset)
        {
            try
            {
                var Compressed = Data.ReadArray(Offset, Data.Length - Offset);
                using var Input = new MemoryStream(Compressed);
                using var Zlib = new ZLibStream(Input, CompressionMode.Decompress);
                using var Output = new MemoryStream();

                var Buffer = new byte[64 * 1024];
                long Total = 0;
                int Read;
                while ((Read = Zlib.Read(Buffer, 0, Buffer.Length)) > 0)
                {
                    Total += Read;
                    if (Total > MaxApplication)
                        return null;
                    Output.Write(Buffer, 0, Read);
                }

                return Output.ToArray();
            }
            catch
            {
                return null;
            }
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
    }
}
