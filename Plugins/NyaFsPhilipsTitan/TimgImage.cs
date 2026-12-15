using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsPhilipsTitan
{
    public sealed class TimgComponent
    {
        public readonly int Index;
        public readonly string Name;
        public readonly string Target;
        public readonly string Compression;
        public readonly string Flags;
        public readonly long HeaderOffset;
        public readonly long PayloadOffset;
        public readonly long Length;
        public readonly byte[] Md5;
        public readonly bool Encrypted;

        public TimgComponent(int Index, string Name, string Target, string Compression, string Flags,
            long HeaderOffset, long PayloadOffset, long Length, byte[] Md5, bool Encrypted)
        {
            this.Index = Index;
            this.Name = Name;
            this.Target = Target;
            this.Compression = Compression;
            this.Flags = Flags;
            this.HeaderOffset = HeaderOffset;
            this.PayloadOffset = PayloadOffset;
            this.Length = Length;
            this.Md5 = Md5;
            this.Encrypted = Encrypted;
        }
    }

    /// <summary>
    /// Philips Titan OS / Novatek firmware container.
    ///
    /// Classic `TIMG`: 0x120 header, u64 payload length @0x08, MD5 @0x10, then
    /// back-to-back PIMG components with 0x488 headers (`enc=none`/`enc=gzip`).
    ///
    /// `TIMGPKGVER40`: 0x120 header, a PPCH/vertbl region, then PIMG components
    /// with 0x460 headers (`u32` length @0x04) up to EOF. Every component payload
    /// is vendor-encrypted; the parser exposes it as-is (no decryption).
    /// </summary>
    public sealed class TimgImage
    {
        public const int HeaderSize = 0x120;
        public const int PimgHeaderSize = 0x488;
        public const int Ver40PimgHeaderSize = 0x460;

        private static readonly byte[] TimgMagic = Encoding.ASCII.GetBytes("TIMG");
        private static readonly byte[] Ver40Magic = Encoding.ASCII.GetBytes("TIMGPKGVER40");
        private static readonly byte[] PimgMagic = Encoding.ASCII.GetBytes("PIMG");

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly string Format;
        public readonly long PayloadLength;
        public readonly byte[] PayloadMd5;
        public readonly long ComponentsOffset;
        public readonly TimgComponent[] Components = Array.Empty<TimgComponent>();

        private TimgImage(ImageData Raw, string Format, long PayloadLength, byte[] PayloadMd5,
            long ComponentsOffset, TimgComponent[] Components)
        {
            this.Raw = Raw;
            this.Format = Format;
            this.PayloadLength = PayloadLength;
            this.PayloadMd5 = PayloadMd5;
            this.ComponentsOffset = ComponentsOffset;
            this.Components = Components;
            Correct = true;
        }

        public static TimgImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            var Header = Data.ReadArray(0, HeaderSize);
            if (!StartsWith(Header, 0, TimgMagic))
                return null;

            if (StartsWith(Header, 0, Ver40Magic))
                return ParseVer40(Data);

            return ParseClassic(Data, Header);
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        private static TimgImage ParseClassic(ImageData Data, byte[] Header)
        {
            var PayloadLength = (long)ReadLe64(Header, 0x08);
            var PayloadMd5 = Slice(Header, 0x10, 16);
            var Total = (long)HeaderSize + PayloadLength;
            if ((PayloadLength < 0) || (Total > Data.Length))
                return null;

            var Components = new List<TimgComponent>();
            long Offset = HeaderSize;
            while (Offset < Total)
            {
                if (Offset + PimgHeaderSize > Total)
                    return null;

                var Pimg = Data.ReadArray(Offset, PimgHeaderSize);
                if (!StartsWith(Pimg, 0, PimgMagic))
                    return null;

                var Length = (long)ReadLe64(Pimg, 0x08);
                var Md5 = Slice(Pimg, 0x10, 16);
                var Name = CStr(Pimg, 0x20, 32);
                var Target = CStr(Pimg, 0x30, 64);
                var Compression = CStr(Pimg, 0x70, 16);
                var Flags = CStr(Pimg, 0x84, 32);
                var PayloadOffset = Offset + PimgHeaderSize;
                if ((Length <= 0) || (PayloadOffset + Length > Total))
                    return null;

                Components.Add(new TimgComponent(Components.Count, Name, Target, Compression, Flags,
                    Offset, PayloadOffset, Length, Md5, false));

                Offset = PayloadOffset + Length;
            }

            if (Offset != Total)
                return null;

            return new TimgImage(Data, "classic", PayloadLength, PayloadMd5, HeaderSize, Components.ToArray());
        }

        private static TimgImage ParseVer40(ImageData Data)
        {
            var Components = FindPimg(Data, HeaderSize, Math.Min(Data.Length, 0x100000L));
            if (Components == null)
                Components = FindPimg(Data, 0x100000L, Data.Length);
            if (Components == null)
                return null;

            return new TimgImage(Data, "VER40", 0, null, Components[0].HeaderOffset, Components);
        }

        private static TimgComponent[] FindPimg(ImageData Data, long From, long To)
        {
            const int ChunkSize = 1 << 20;
            long Position = From;
            while (Position < To)
            {
                var Count = (int)Math.Min(ChunkSize, To - Position);
                if (Count < 4)
                    break;

                var Chunk = Data.ReadArray(Position, Count);
                for (var I = 0; I + 4 <= Count; I++)
                {
                    if ((Chunk[I] != 'P') || (Chunk[I + 1] != 'I') ||
                        (Chunk[I + 2] != 'M') || (Chunk[I + 3] != 'G'))
                        continue;

                    var Candidate = Position + I;
                    var Components = WalkVer40(Data, Candidate);
                    if (Components != null)
                        return Components;
                }

                Position += Count - 3;
            }

            return null;
        }

        private static TimgComponent[] WalkVer40(ImageData Data, long Start)
        {
            var Components = new List<TimgComponent>();
            long Offset = Start;

            while (Offset < Data.Length)
            {
                if (Offset + Ver40PimgHeaderSize > Data.Length)
                    return null;

                var Pimg = Data.ReadArray(Offset, Ver40PimgHeaderSize);
                if (!StartsWith(Pimg, 0, PimgMagic))
                    return null;

                var Length = (long)ReadLe32(Pimg, 0x04);
                var Md5 = Slice(Pimg, 0x08, 16);
                var Name = CStr(Pimg, 0x18, 16);
                var Target = CStr(Pimg, 0x28, 32);
                var Compression = CStr(Pimg, 0x48, 16);
                var PayloadOffset = Offset + Ver40PimgHeaderSize;
                if ((Length <= 0) || (Length > Data.Length - PayloadOffset))
                    return null;

                Components.Add(new TimgComponent(Components.Count, Name, Target, Compression, "",
                    Offset, PayloadOffset, Length, Md5, true));

                Offset = PayloadOffset + Length;
            }

            return (Components.Count > 0) && (Offset == Data.Length) ? Components.ToArray() : null;
        }

        private static string CStr(byte[] Data, int Offset, int Size)
        {
            var End = Offset;
            var Limit = Math.Min(Offset + Size, Data.Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.UTF8.GetString(Data, Offset, End - Offset).Trim();
        }

        private static byte[] Slice(byte[] Data, int Offset, int Size)
        {
            var Result = new byte[Size];
            Buffer.BlockCopy(Data, Offset, Result, 0, Size);
            return Result;
        }

        private static bool StartsWith(byte[] Data, int Offset, byte[] Needle)
        {
            if (Offset + Needle.Length > Data.Length)
                return false;
            for (var I = 0; I < Needle.Length; I++)
                if (Data[Offset + I] != Needle[I])
                    return false;
            return true;
        }

        private static ulong ReadLe64(byte[] Data, int Offset) =>
            (ulong)ReadLe32(Data, Offset) | ((ulong)ReadLe32(Data, Offset + 4) << 32);

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
