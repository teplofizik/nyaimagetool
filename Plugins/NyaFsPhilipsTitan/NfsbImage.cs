using NyaFs.ImageFormat;
using System;
using System.Text;

namespace NyaFsPhilipsTitan
{
    /// <summary>
    /// Novatek NFSB secure-filesystem wrapper: a 0x1000-byte header (SHA-256 salt +
    /// root digest, dm-verity parameters) followed by the data (a SquashFS 4.0 image)
    /// and then the verity hash tree. Header fields are big-endian.
    /// </summary>
    public sealed class NfsbImage
    {
        public const int HeaderSize = 0x1000;
        public const int SectorSize = 512;

        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("NFSB");

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly byte Version;
        public readonly byte VerityVersion;
        public readonly long Start;
        public readonly long DataLength;
        public readonly uint DataBlocks;
        public readonly uint DataBlockSize;
        public readonly uint HashBlockSize;
        public readonly string Algorithm = "";
        public readonly string SaltHex = "";
        public readonly string DigestHex = "";

        private NfsbImage(ImageData Raw, byte Version, byte VerityVersion, long Start, long DataLength,
            uint DataBlocks, uint DataBlockSize, uint HashBlockSize, string Algorithm, string SaltHex, string DigestHex)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.VerityVersion = VerityVersion;
            this.Start = Start;
            this.DataLength = DataLength;
            this.DataBlocks = DataBlocks;
            this.DataBlockSize = DataBlockSize;
            this.HashBlockSize = HashBlockSize;
            this.Algorithm = Algorithm;
            this.SaltHex = SaltHex;
            this.DigestHex = DigestHex;
            Correct = true;
        }

        public static NfsbImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            var Header = Data.ReadArray(0, HeaderSize);
            for (var I = 0; I < Magic.Length; I++)
                if (Header[I] != Magic[I])
                    return null;

            var Version = Header[0x04];
            var VerityVersion = Header[0x05];
            var Start = (long)ReadBe32(Header, 0x06) * SectorSize;
            var DataLength = (long)ReadBe32(Header, 0x0A) * SectorSize;
            var DataBlocks = ReadBe32(Header, 0x12);
            var DataBlockSize = ReadBe32(Header, 0x16);
            var HashBlockSize = ReadBe32(Header, 0x2A);
            var Algorithm = CStr(Header, 0x1A, 16);
            var SaltHex = CStr(Header, 0x2E, 64);
            var DigestHex = CStr(Header, 0x6F, 64);

            if ((Start < HeaderSize) || (Start > Data.Length))
                return null;
            if ((DataLength <= 0) || (DataLength > Data.Length - Start))
                return null;
            if ((DataBlocks == 0) || (DataBlockSize == 0) || (HashBlockSize == 0))
                return null;
            if ((ulong)DataBlocks * DataBlockSize != (ulong)DataLength)
                return null;
            if (Algorithm.Length == 0)
                return null;

            return new NfsbImage(Data, Version, VerityVersion, Start, DataLength,
                DataBlocks, DataBlockSize, HashBlockSize, Algorithm, SaltHex, DigestHex);
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public ImageData DataView => Raw.Window(Start, DataLength);

        private static string CStr(byte[] Data, int Offset, int Size)
        {
            var End = Offset;
            var Limit = Math.Min(Offset + Size, Data.Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset).Trim();
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
    }
}
