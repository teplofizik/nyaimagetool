using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// Qualcomm/LG bootloader imgdata partition (`IMGDATA!`). Used by Nexus 5
    /// and some LG devices for bootloader splash screens and UI graphics.
    /// Header: magic[8], u32 LE version/unknown, file count, two padding words,
    /// then file_count entries of 40 bytes: name[16], width, height, x, y,
    /// offset, size. Image data is a byte RLE stream of (count, r, g, b) runs.
    /// </summary>
    public sealed class AndroidImgdataImage
    {
        public const int HeaderSize = 24;
        public const int EntrySize = 40;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("IMGDATA!");

        public sealed class Entry
        {
            public string Name;
            public uint Width;
            public uint Height;
            public uint X;
            public uint Y;
            public uint Offset;
            public uint Size;
        }

        public readonly bool Correct;
        public readonly uint Version;
        public readonly uint NumFiles;
        public readonly uint PaddingA;
        public readonly uint PaddingB;
        public readonly Entry[] Entries;

        private readonly byte[] Data;

        private AndroidImgdataImage(byte[] Data, uint Version, uint NumFiles, uint PaddingA, uint PaddingB, Entry[] Entries)
        {
            this.Data = Data;
            this.Version = Version;
            this.NumFiles = NumFiles;
            this.PaddingA = PaddingA;
            this.PaddingB = PaddingB;
            this.Entries = Entries;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static AndroidImgdataImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            for (var I = 0; I < Magic.Length; I++)
                if (Data[I] != Magic[I])
                    return null;

            var Version = ReadU32(Data, 8);
            var NumFiles = ReadU32(Data, 12);
            var PaddingA = ReadU32(Data, 16);
            var PaddingB = ReadU32(Data, 20);
            if ((Version == 0) || (Version > 16) || (NumFiles == 0) || (NumFiles > 1024))
                return null;

            var TableEnd = AndroidImgdataImage.HeaderSize + (long)NumFiles * EntrySize;
            if (TableEnd > Data.Length)
                return null;

            var Entries = new List<Entry>();
            for (var I = 0; I < NumFiles; I++)
            {
                var Base = AndroidImgdataImage.HeaderSize + I * EntrySize;
                var Name = ReadName(Data, Base);
                if (String.IsNullOrEmpty(Name))
                    return null;

                var Entry = new Entry
                {
                    Name = Name,
                    Width = ReadU32(Data, Base + 16),
                    Height = ReadU32(Data, Base + 20),
                    X = ReadU32(Data, Base + 24),
                    Y = ReadU32(Data, Base + 28),
                    Offset = ReadU32(Data, Base + 32),
                    Size = ReadU32(Data, Base + 36)
                };

                if ((Entry.Width > 65535) || (Entry.Height > 65535))
                    return null;
                if ((Entry.Offset < TableEnd) || (Entry.Size % 4 != 0) ||
                    ((ulong)Entry.Offset + Entry.Size > (ulong)Data.Length))
                    return null;

                var Pixels = (ulong)Entry.Width * Entry.Height;
                if (Pixels > 0)
                {
                    if (Entry.Size == 0)
                        return null;

                    ulong Total = 0;
                    var End = (long)Entry.Offset + Entry.Size;
                    for (var Position = Entry.Offset; Position < End; Position += 4)
                    {
                        var Count = Data[Position];
                        if (Count == 0)
                            return null;
                        Total += Count;
                    }
                    if (Total != Pixels)
                        return null;
                }

                Entries.Add(Entry);
            }

            return new AndroidImgdataImage(Data, Version, NumFiles, PaddingA, PaddingB, Entries.ToArray());
        }

        public byte[] GetRle(Entry Entry)
        {
            if ((Entry == null) || (Entry.Offset + (long)Entry.Size > Data.Length))
                return null;

            var Result = new byte[Entry.Size];
            Buffer.BlockCopy(Data, (int)Entry.Offset, Result, 0, (int)Entry.Size);
            return Result;
        }

        /// <summary>Decode the RLE stream into an 8-bit RGB PNG.</summary>
        public byte[] ToPng(Entry Entry, out string Error)
        {
            Error = null;
            if ((Entry == null) || (Entry.Width == 0) || (Entry.Height == 0))
            {
                Error = "image has no dimensions";
                return null;
            }

            var Rle = GetRle(Entry);
            if (Rle == null)
            {
                Error = "image data is outside the container";
                return null;
            }

            var Width = (int)Entry.Width;
            var Height = (int)Entry.Height;
            var PixelCount = (long)Width * Height;
            var RowBytes = 1 + (long)Width * 3;
            if (RowBytes * Height > Int32.MaxValue)
            {
                Error = "image is too large to encode";
                return null;
            }

            var Raw = new byte[Height * (1 + Width * 3)];
            long Pixel = 0;

            for (var Position = 0; Position + 4 <= Rle.Length; Position += 4)
            {
                var Count = Rle[Position];
                var R = Rle[Position + 1];
                var G = Rle[Position + 2];
                var B = Rle[Position + 3];
                for (var K = 0; K < Count; K++)
                {
                    if (Pixel >= PixelCount)
                    {
                        Error = "RLE stream is longer than the image";
                        return null;
                    }

                    var Row = (int)(Pixel / Width);
                    var Column = (int)(Pixel % Width);
                    var Offset = Row * (1 + Width * 3) + 1 + Column * 3;
                    Raw[Offset] = R;
                    Raw[Offset + 1] = G;
                    Raw[Offset + 2] = B;
                    Pixel++;
                }
            }

            if (Pixel != PixelCount)
            {
                Error = "RLE stream is shorter than the image";
                return null;
            }

            return EncodePng(Width, Height, Raw);
        }

        private static byte[] EncodePng(int Width, int Height, byte[] Raw)
        {
            using var Output = new MemoryStream();
            Output.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);

            var Ihdr = new byte[13];
            WriteBe32(Ihdr, 0, (uint)Width);
            WriteBe32(Ihdr, 4, (uint)Height);
            Ihdr[8] = 8;
            Ihdr[9] = 2;
            WriteChunk(Output, "IHDR", Ihdr);

            byte[] Compressed;
            using (var Buffer = new MemoryStream())
            {
                using (var Zlib = new ZLibStream(Buffer, CompressionLevel.Optimal, true))
                    Zlib.Write(Raw, 0, Raw.Length);
                Compressed = Buffer.ToArray();
            }
            WriteChunk(Output, "IDAT", Compressed);
            WriteChunk(Output, "IEND", Array.Empty<byte>());
            return Output.ToArray();
        }

        private static void WriteChunk(Stream Output, string Type, byte[] Data)
        {
            var Header = new byte[8];
            WriteBe32(Header, 0, (uint)Data.Length);
            Encoding.ASCII.GetBytes(Type).CopyTo(Header, 4);
            Output.Write(Header, 0, 8);
            Output.Write(Data, 0, Data.Length);

            var Crc = 0xFFFFFFFFu;
            Crc = UpdateCrc(Header, 4, 4, Crc);
            Crc = UpdateCrc(Data, 0, Data.Length, Crc);
            var Tail = new byte[4];
            WriteBe32(Tail, 0, ~Crc);
            Output.Write(Tail, 0, 4);
        }

        private static uint UpdateCrc(byte[] Data, int Offset, int Length, uint Crc)
        {
            for (var I = 0; I < Length; I++)
            {
                Crc ^= Data[Offset + I];
                for (var K = 0; K < 8; K++)
                    Crc = (Crc & 1) != 0 ? (Crc >> 1) ^ 0xEDB88320u : Crc >> 1;
            }
            return Crc;
        }

        private static string ReadName(byte[] Data, int Offset)
        {
            var End = Offset;
            while ((End < Offset + 16) && (Data[End] != 0))
                End++;

            for (var I = Offset; I < End; I++)
                if ((Data[I] < 0x20) || (Data[I] > 0x7E))
                    return null;

            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static uint ReadU32(byte[] Data, long Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }
    }
}
